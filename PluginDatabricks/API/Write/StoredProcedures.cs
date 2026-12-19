using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Discover;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;
using PluginDatabricks.Helper;

namespace PluginDatabricks.API.Write
{
    /// <summary>
    /// The versions current_version() reports. A SQL warehouse reports only a Databricks SQL version;
    /// a cluster reports a Databricks Runtime version.
    /// </summary>
    public class PlatformVersion
    {
        /// <summary>
        /// The first Databricks Runtime version with CREATE PROCEDURE and CALL
        /// </summary>
        public const int MinimumRuntimeMajorVersion = 17;

        public string DbrVersion { get; set; }
        public string DbsqlVersion { get; set; }

        /// <summary>
        /// The Databricks Runtime major version, or null when none is reported (SQL warehouses)
        /// </summary>
        public int? DbrMajorVersion
        {
            get
            {
                var digits = new string((DbrVersion ?? "").TakeWhile(char.IsDigit).ToArray());
                return int.TryParse(digits, out var major) ? major : (int?) null;
            }
        }

        /// <summary>
        /// False only when a Databricks Runtime older than 17.0 is reported. Every Databricks SQL
        /// version in service supports procedures, so a SQL warehouse is assumed to.
        /// </summary>
        public bool SupportsProcedures => DbrMajorVersion == null || DbrMajorVersion >= MinimumRuntimeMajorVersion;

        public static PlatformVersion Parse(string currentVersionJson)
        {
            try
            {
                var json = JObject.Parse(currentVersionJson ?? "");
                return new PlatformVersion
                {
                    DbrVersion = (string) json["dbr_version"],
                    DbsqlVersion = (string) json["dbsql_version"]
                };
            }
            catch (JsonException)
            {
                return new PlatformVersion();
            }
        }

        public override string ToString()
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(DbsqlVersion))
            {
                parts.Add($"Databricks SQL {DbsqlVersion}");
            }

            if (!string.IsNullOrEmpty(DbrVersion))
            {
                parts.Add($"Databricks Runtime {DbrVersion}");
            }

            return parts.Count == 0 ? "an unknown version" : string.Join(", ", parts);
        }
    }

    public static partial class Write
    {
        private const string RoutinesQuery = @"SELECT routine_catalog, routine_schema, routine_name, comment
FROM system.information_schema.routines
WHERE routine_type = 'PROCEDURE' AND {0}
ORDER BY routine_catalog, routine_schema, routine_name";

        private const string ParametersQuery = @"SELECT ordinal_position, parameter_name, parameter_mode, data_type, full_data_type, parameter_default, comment
FROM system.information_schema.parameters
WHERE specific_catalog = :catalog AND specific_schema = :schema AND specific_name = :name
ORDER BY ordinal_position";

        /// <summary>
        /// Reads current_version(). A failure is logged and reported as an unknown version.
        /// </summary>
        public static async Task<PlatformVersion> GetPlatformVersionAsync(IApiClient client,
            CancellationToken cancellationToken = default)
        {
            try
            {
                var result = await client.ExecuteStatementAsync("SELECT current_version()", null, null,
                    cancellationToken);
                var row = await result.ReadRowsAsync(cancellationToken).FirstOrDefaultAsync(cancellationToken);
                return PlatformVersion.Parse(row?[0] as string);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                Logger.Error(e, $"Could not read the warehouse version: {e.Message}");
                return new PlatformVersion();
            }
        }

        /// <summary>
        /// Lists the stored procedures the write form offers: every procedure in the Discovery Scope,
        /// or in every catalog but the system ones when no scope is set
        /// </summary>
        /// <exception cref="Exception">
        /// Procedures are not supported, cannot be listed, or none were found. The message is for the form.
        /// </exception>
        public static async Task<List<WriteStoredProcedure>> GetAvailableStoredProceduresAsync(IApiClient client,
            Settings settings, CancellationToken cancellationToken = default)
        {
            var version = await GetPlatformVersionAsync(client, cancellationToken);
            Logger.Info($"Warehouse version: {version}");

            if (!version.SupportsProcedures)
            {
                throw new Exception(
                    $"Writing needs stored procedures, which need Databricks Runtime {PlatformVersion.MinimumRuntimeMajorVersion}.0 or later or Databricks SQL. The warehouse reports {version}.");
            }

            var scopes = Discover.Discover.GroupScope(settings.GetDiscoveryScope());

            List<WriteStoredProcedure> procedures;
            try
            {
                procedures = await GetStoredProceduresAsync(client, scopes, cancellationToken);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                throw new Exception(
                    $"Could not list stored procedures (the warehouse reports {version}): {e.Message}", e);
            }

            if (procedures.Count == 0)
            {
                var where = scopes.Count == 0
                    ? "any catalog the credentials can see"
                    : $"the Discovery Scope ({string.Join(", ", settings.GetDiscoveryScope().Select(s => s.Schema == null ? s.Catalog : $"{s.Catalog}.{s.Schema}"))})";
                throw new Exception(
                    $"No stored procedures were found in {where}. Writing calls a Unity Catalog stored procedure, " +
                    $"which needs Databricks SQL or Databricks Runtime {PlatformVersion.MinimumRuntimeMajorVersion}.0 or later (the warehouse reports {version}). " +
                    "The credentials need USE CATALOG, USE SCHEMA and EXECUTE on the procedure.");
            }

            Logger.Info($"Stored procedures found: {procedures.Count}");
            return procedures;
        }

        /// <summary>
        /// Lists stored procedures in the given catalogs and schemas, or in every catalog but the
        /// system ones when the list is empty
        /// </summary>
        public static async Task<List<WriteStoredProcedure>> GetStoredProceduresAsync(IApiClient client,
            List<CatalogScope> scopes, CancellationToken cancellationToken = default)
        {
            var parameters = new List<StatementParameter>();
            string filter;

            if (scopes == null || scopes.Count == 0)
            {
                filter = $"routine_catalog NOT IN ({string.Join(", ", Discover.Discover.ExcludedCatalogs.Select(c => $"'{c}'"))})";
            }
            else
            {
                var conditions = new List<string>();
                for (var c = 0; c < scopes.Count; c++)
                {
                    parameters.Add(new StatementParameter($"c{c}", scopes[c].Catalog));
                    if (scopes[c].Schemas == null)
                    {
                        conditions.Add($"routine_catalog = :c{c}");
                        continue;
                    }

                    var schemaNames = new List<string>();
                    for (var s = 0; s < scopes[c].Schemas.Count; s++)
                    {
                        parameters.Add(new StatementParameter($"c{c}s{s}", scopes[c].Schemas[s]));
                        schemaNames.Add($":c{c}s{s}");
                    }

                    conditions.Add($"(routine_catalog = :c{c} AND routine_schema IN ({string.Join(", ", schemaNames)}))");
                }

                filter = $"({string.Join(" OR ", conditions)})";
            }

            var result = await client.ExecuteStatementAsync(string.Format(RoutinesQuery, filter), parameters, null,
                cancellationToken);

            var procedures = new List<WriteStoredProcedure>();
            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                procedures.Add(new WriteStoredProcedure
                {
                    Catalog = (string) row[0],
                    Schema = (string) row[1],
                    Name = (string) row[2],
                    Comment = row[3] as string
                });
            }

            return procedures;
        }

        /// <summary>
        /// Finds one stored procedure by name
        /// </summary>
        /// <returns>The procedure, or null when it does not exist or the credentials cannot see it</returns>
        public static async Task<WriteStoredProcedure> GetStoredProcedureAsync(IApiClient client,
            WriteStoredProcedure name, CancellationToken cancellationToken = default)
        {
            // Unity Catalog stores names in lowercase
            var result = await client.ExecuteStatementAsync(
                string.Format(RoutinesQuery,
                    "routine_catalog = :catalog AND routine_schema = :schema AND routine_name = :name"),
                NameParameters(name), null, cancellationToken);

            var row = await result.ReadRowsAsync(cancellationToken).FirstOrDefaultAsync(cancellationToken);
            return row == null
                ? null
                : new WriteStoredProcedure
                {
                    Catalog = (string) row[0],
                    Schema = (string) row[1],
                    Name = (string) row[2],
                    Comment = row[3] as string
                };
        }

        /// <summary>
        /// Reads a procedure's parameters in signature order
        /// </summary>
        public static async Task<List<StoredProcedureParameter>> GetStoredProcedureParametersAsync(IApiClient client,
            WriteStoredProcedure procedure, CancellationToken cancellationToken = default)
        {
            var result = await client.ExecuteStatementAsync(ParametersQuery, NameParameters(procedure), null,
                cancellationToken);

            var parameters = new List<StoredProcedureParameter>();
            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                parameters.Add(new StoredProcedureParameter
                {
                    Position = Convert.ToInt32(row[0]),
                    Name = (string) row[1],
                    Mode = (string) row[2],
                    DataType = (string) row[3],
                    FullDataType = (string) row[4],
                    Default = row[5] as string,
                    Comment = row[6] as string
                });
            }

            return parameters;
        }

        /// <summary>
        /// Parses a write schema ID or query: `catalog`.`schema`.`procedure`
        /// </summary>
        /// <exception cref="FormatException">It is not a three-part name</exception>
        public static WriteStoredProcedure ParseStoredProcedureId(string id)
        {
            List<string> parts;
            try
            {
                parts = Utility.Utility.SplitIdentifier(id ?? "");
            }
            catch (FormatException)
            {
                parts = null;
            }

            if (parts == null || parts.Count != 3)
            {
                throw new FormatException(
                    $"'{id}' is not a stored procedure name in the form catalog.schema.procedure.");
            }

            return new WriteStoredProcedure {Catalog = parts[0], Schema = parts[1], Name = parts[2]};
        }

        /// <summary>
        /// Builds the write schema for a procedure: one property per parameter. Returns errors instead
        /// of a schema when the procedure cannot be written to.
        /// </summary>
        public static (Schema Schema, List<string> Errors) GetSchemaForStoredProcedure(WriteStoredProcedure procedure,
            List<StoredProcedureParameter> parameters)
        {
            var errors = GetParameterErrors(procedure, parameters);
            if (errors.Count > 0)
            {
                return (null, errors);
            }

            var schema = new Schema
            {
                Id = procedure.GetId(),
                Name = procedure.GetDisplayName(),
                Description = procedure.Comment ?? "",
                DataFlowDirection = Schema.Types.DataFlowDirection.Write,
                Query = procedure.GetId()
            };

            foreach (var parameter in parameters)
            {
                var description = parameter.Comment ?? "";
                if (parameter.HasDefault)
                {
                    description = $"{description} Optional; defaults to {parameter.Default}.".Trim();
                }

                schema.Properties.Add(new Property
                {
                    Id = parameter.Name,
                    Name = parameter.Name,
                    Description = description,
                    Type = TypeConversion.GetPropertyType(parameter.DataType, parameter.FullDataType),
                    TypeAtSource = (parameter.FullDataType ?? "").ToLowerInvariant(),
                    IsKey = false,
                    IsNullable = true,
                    PublisherMetaJson = JsonConvert.SerializeObject(new
                    {
                        position = parameter.Position,
                        fullDataType = parameter.FullDataType,
                        hasDefault = parameter.HasDefault
                    })
                });
            }

            return (schema, new List<string>());
        }

        /// <summary>
        /// Reasons a procedure cannot be written to: OUT or INOUT parameters, or a parameter type
        /// the plugin cannot pass a value for
        /// </summary>
        public static List<string> GetParameterErrors(WriteStoredProcedure procedure,
            List<StoredProcedureParameter> parameters)
        {
            var errors = new List<string>();

            foreach (var parameter in parameters)
            {
                var mode = (parameter.Mode ?? "IN").ToUpperInvariant();
                if (mode != "IN")
                {
                    errors.Add(
                        $"Parameter {parameter.Name} of {procedure.GetDisplayName()} is an {mode} parameter. Only procedures with IN parameters can be written to.");
                    continue;
                }

                try
                {
                    GetArgumentExpression(parameter, ":v");
                }
                catch (NotSupportedException e)
                {
                    errors.Add(e.Message);
                }
            }

            return errors;
        }

        /// <summary>
        /// JSON schema of the write form: a choice of stored procedure
        /// </summary>
        public static string GetSchemaJson(List<WriteStoredProcedure> procedures)
        {
            var schemaJsonObj = new Dictionary<string, object>
            {
                {"type", "object"},
                {
                    "properties", new Dictionary<string, object>
                    {
                        {
                            "StoredProcedure", new Dictionary<string, object>
                            {
                                {"type", "string"},
                                {"title", "Stored Procedure"},
                                {"description", "The stored procedure to call once for each record"},
                                {"enum", (procedures ?? new List<WriteStoredProcedure>()).Select(p => p.GetId())}
                            }
                        }
                    }
                },
                {"required", new[] {"StoredProcedure"}}
            };

            return JsonConvert.SerializeObject(schemaJsonObj);
        }

        public static string GetUIJson()
        {
            return JsonConvert.SerializeObject(new Dictionary<string, object>
            {
                {"ui:order", new[] {"StoredProcedure"}}
            });
        }

        private static List<StatementParameter> NameParameters(WriteStoredProcedure procedure)
        {
            return new List<StatementParameter>
            {
                new StatementParameter("catalog", procedure.Catalog.ToLowerInvariant()),
                new StatementParameter("schema", procedure.Schema.ToLowerInvariant()),
                new StatementParameter("name", procedure.Name.ToLowerInvariant())
            };
        }
    }
}
