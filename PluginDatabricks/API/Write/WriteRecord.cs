using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Replication;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Write
{
    public static partial class Write
    {
        /// <summary>
        /// Types that can be written as CAST(:v AS type): a name of letters, digits, underscores and
        /// spaces (e.g. interval day to second), optionally with a length or precision and scale
        /// </summary>
        private static readonly Regex CastableTypeRegex = new Regex(
            @"^[a-z_][a-z0-9_ ]*(\(\s*\d+\s*(,\s*\d+\s*)?\))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly JsonSerializerSettings ReadSettings = new JsonSerializerSettings
        {
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Decimal
        };

        /// <summary>
        /// Reads the procedure named by the write schema and checks it can be written to
        /// </summary>
        /// <exception cref="Exception">The procedure was not found or cannot be written to</exception>
        public static async Task<PreparedStoredProcedure> PrepareStoredProcedureWriteAsync(IApiClient client,
            Schema schema, CancellationToken cancellationToken = default)
        {
            var id = string.IsNullOrWhiteSpace(schema?.Query) ? schema?.Id : schema.Query;
            var name = ParseStoredProcedureId(id);

            var procedure = await GetStoredProcedureAsync(client, name, cancellationToken) ??
                            throw new Exception(
                                $"The stored procedure {name.GetDisplayName()} was not found. Check that it exists and that the credentials have USE CATALOG, USE SCHEMA and EXECUTE on it.");

            var parameters = await GetStoredProcedureParametersAsync(client, procedure, cancellationToken);
            var errors = GetParameterErrors(procedure, parameters);
            if (errors.Count > 0)
            {
                throw new Exception(string.Join(" ", errors));
            }

            // properties that no longer match a parameter are ignored; parameters added since the
            // write was configured fail each record unless they have a default
            var names = new HashSet<string>(parameters.Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var property in schema.Properties.Where(p => !names.Contains(p.Id)))
            {
                Logger.Info(
                    $"Property {property.Id} is not a parameter of {procedure.GetDisplayName()} and will not be passed.");
            }

            Logger.Info($"Prepared stored procedure {procedure.GetDisplayName()} with {parameters.Count} parameters");
            return new PreparedStoredProcedure {Procedure = procedure, Parameters = parameters};
        }

        /// <summary>
        /// Builds the CALL for one record. Arguments are positional, in signature order, each one a
        /// named parameter converted to the parameter's type.
        /// Named arguments (p => value) are not used: Databricks fails a CALL whose named argument is a
        /// time-zone-aware expression such as CAST(:v AS timestamp) with an internal error.
        /// A parameter the record does not have gets its default expression, or fails the record
        /// when it has no default.
        /// </summary>
        /// <exception cref="Exception">A parameter without a default is not in the record</exception>
        public static ParameterizedStatement BuildCallStatement(PreparedStoredProcedure prepared, string dataJson)
        {
            var json = string.IsNullOrWhiteSpace(dataJson)
                ? new JObject()
                : JsonConvert.DeserializeObject<JObject>(dataJson, ReadSettings) ?? new JObject();

            var statement = new ParameterizedStatement();
            var arguments = new List<string>();
            var missing = new List<string>();

            foreach (var parameter in prepared.Parameters.OrderBy(p => p.Position))
            {
                var token = json.GetValue(parameter.Name, StringComparison.Ordinal) ??
                            json.GetValue(parameter.Name, StringComparison.OrdinalIgnoreCase);

                if (token == null)
                {
                    if (parameter.HasDefault)
                    {
                        // the default expression comes from the procedure's definition in Unity Catalog
                        arguments.Add($"({parameter.Default})");
                    }
                    else
                    {
                        missing.Add(parameter.Name);
                    }

                    continue;
                }

                var name = $"v{statement.Parameters.Count}";
                statement.Parameters.Add(new StatementParameter(name, FormatArgumentValue(token, parameter)));
                arguments.Add(GetArgumentExpression(parameter, $":{name}"));
            }

            if (missing.Count > 0)
            {
                throw new Exception(
                    $"The stored procedure {prepared.Procedure.GetDisplayName()} requires {string.Join(", ", missing)}, which {(missing.Count == 1 ? "is" : "are")} not mapped on the job.");
            }

            statement.Sql = $"CALL {prepared.Procedure.GetId()}({string.Join(", ", arguments)})";
            return statement;
        }

        /// <summary>
        /// The SQL that converts a string parameter to the procedure parameter's type:
        /// complex types are parsed from JSON (failing on malformed JSON), VARIANT with parse_json,
        /// BINARY from base64, and everything else with CAST
        /// </summary>
        /// <exception cref="NotSupportedException">The type cannot be passed</exception>
        public static string GetArgumentExpression(StoredProcedureParameter parameter, string marker)
        {
            var type = (parameter.FullDataType ?? parameter.DataType ?? "").Trim();

            switch (GetBaseType(type))
            {
                case "string":
                    return marker;
                case "array":
                case "map":
                case "struct":
                    return $"from_json({marker}, {ToSqlString(type)}, map('mode', 'FAILFAST'))";
                case "variant":
                    return $"parse_json({marker})";
                case "binary":
                    return $"to_binary({marker}, 'base64')";
                default:
                    if (!CastableTypeRegex.IsMatch(type))
                    {
                        throw new NotSupportedException(
                            $"Parameter {parameter.Name} has type '{type}', which the plugin cannot pass a value to.");
                    }

                    return $"CAST({marker} AS {type})";
            }
        }

        /// <summary>
        /// The string sent for a record value. Empty values become NULL except for string parameters.
        /// </summary>
        public static string FormatArgumentValue(JToken token, StoredProcedureParameter parameter)
        {
            var value = token is JValue jValue ? jValue.Value : token;
            var baseType = GetBaseType(parameter.FullDataType ?? parameter.DataType);
            var isString = baseType == "string" || baseType == "char" || baseType == "varchar";

            // an integral parameter takes 1 rather than 1.0, which ANSI casts reject
            var formatted = StatementBuilder.FormatParameterValue(value,
                new ReplicationColumn {DataType = isString ? "string" : baseType});

            return !isString && string.IsNullOrWhiteSpace(formatted) ? null : formatted;
        }

        /// <summary>
        /// Calls the procedure for one record
        /// </summary>
        /// <returns>An empty string on success, otherwise the error for the record's ack</returns>
        public static async Task<string> WriteRecordAsync(IApiClient client, PreparedStoredProcedure prepared,
            Record record, CancellationToken cancellationToken = default)
        {
            try
            {
                var statement = BuildCallStatement(prepared, record.DataJson);
                Logger.Debug($"Calling {statement.Sql}");

                // a CALL is never retried on a write conflict, as the procedure may not be idempotent
                await client.ExecuteStatementAsync(statement.Sql, statement.Parameters, new StatementOptions(),
                    cancellationToken);
                return "";
            }
            catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                Logger.Error(e, $"Error writing record {record.RecordId}: {e.Message}");
                return e.Message;
            }
        }

        /// <summary>
        /// The lowercase type name without its length, precision or element types, e.g. decimal for
        /// decimal(18,2) and array for array&lt;int&gt;
        /// </summary>
        private static string GetBaseType(string type)
        {
            var text = (type ?? "").Trim().ToLowerInvariant();
            var end = text.IndexOfAny(new[] {'(', '<', ' '});
            return end < 0 ? text : text.Substring(0, end);
        }

        private static string ToSqlString(string text)
        {
            return $"'{text.Replace("\\", "\\\\").Replace("'", "\\'")}'";
        }
    }
}
