using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Replication
{
    /// <summary>
    /// A statement and its named parameters
    /// </summary>
    public class ParameterizedStatement
    {
        public string Sql { get; set; }
        public List<StatementParameter> Parameters { get; set; } = new List<StatementParameter>();
    }

    /// <summary>
    /// Builds replication statements. Every value is a named parameter, and statements are split
    /// so none has more than Constants.MaxStatementParameters parameters.
    /// </summary>
    public static class StatementBuilder
    {
        private static readonly HashSet<string> IntegralTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) {"bigint", "int", "smallint", "tinyint"};

        /// <summary>
        /// MERGE statements that upsert rows (keyed by the table's key column). Columns are listed
        /// explicitly, so extra columns in an existing table are left alone.
        /// </summary>
        /// <param name="table"></param>
        /// <param name="rows">Values by column name; a missing column is NULL</param>
        /// <param name="maxParameters"></param>
        public static List<ParameterizedStatement> BuildMerge(ReplicationTable table,
            IReadOnlyList<Dictionary<string, object>> rows, int maxParameters = Constants.MaxStatementParameters)
        {
            var statements = new List<ParameterizedStatement>();
            if (rows.Count == 0)
            {
                return statements;
            }

            var columns = table.Columns;
            var key = table.GetKeyColumn();
            var rowsPerStatement = Math.Max(1, maxParameters / columns.Count);

            var columnList = string.Join(", ", columns.Select(c => Utility.Utility.GetSafeName(c.ColumnName)));
            var updates = string.Join(", ", columns.Where(c => !c.PrimaryKey).Select(c =>
            {
                var name = Utility.Utility.GetSafeName(c.ColumnName);
                return $"t.{name} = s.{name}";
            }));
            var inserts = string.Join(", ", columns.Select(c => $"s.{Utility.Utility.GetSafeName(c.ColumnName)}"));
            var keyName = Utility.Utility.GetSafeName(key.ColumnName);

            for (var start = 0; start < rows.Count; start += rowsPerStatement)
            {
                var statement = new ParameterizedStatement();
                var values = new List<string>();

                foreach (var row in rows.Skip(start).Take(rowsPerStatement))
                {
                    var expressions = columns.Select(column =>
                    {
                        row.TryGetValue(column.ColumnName, out var value);
                        return AddParameter(statement, FormatParameterValue(value, column), column.DataType);
                    });
                    values.Add($"({string.Join(", ", expressions)})");
                }

                var sql = new StringBuilder();
                sql.Append($"MERGE INTO {table.GetSafeName()} AS t USING (SELECT * FROM VALUES ");
                sql.Append(string.Join(", ", values));
                sql.Append($" AS s({columnList})) AS s ON t.{keyName} = s.{keyName}");
                if (updates.Length > 0)
                {
                    sql.Append($" WHEN MATCHED THEN UPDATE SET {updates}");
                }

                sql.Append($" WHEN NOT MATCHED THEN INSERT ({columnList}) VALUES ({inserts})");

                statement.Sql = sql.ToString();
                statements.Add(statement);
            }

            return statements;
        }

        /// <summary>
        /// DELETE statements for rows whose column value is in the list
        /// </summary>
        public static List<ParameterizedStatement> BuildDeleteIn(ReplicationTable table, string columnName,
            IReadOnlyList<string> values, int maxParameters = Constants.MaxStatementParameters)
        {
            var statements = new List<ParameterizedStatement>();
            var column = Utility.Utility.GetSafeName(columnName);

            for (var start = 0; start < values.Count; start += maxParameters)
            {
                var statement = new ParameterizedStatement();
                var names = values.Skip(start).Take(maxParameters).Select(v => AddParameter(statement, v, "string"));
                statement.Sql = $"DELETE FROM {table.GetSafeName()} WHERE {column} IN ({string.Join(", ", names)})";
                statements.Add(statement);
            }

            return statements;
        }

        /// <summary>
        /// DELETE statements that remove the version rows of the given golden records, except the
        /// versions those records still have. A record's ID and its version IDs always go in the
        /// same statement.
        /// </summary>
        /// <param name="versionTable"></param>
        /// <param name="versionsByRecord">Record ID to the version IDs it keeps (may be empty)</param>
        /// <param name="maxParameters"></param>
        public static List<ParameterizedStatement> BuildVersionCleanup(ReplicationTable versionTable,
            IReadOnlyList<KeyValuePair<string, List<string>>> versionsByRecord,
            int maxParameters = Constants.MaxStatementParameters)
        {
            var statements = new List<ParameterizedStatement>();
            var recordColumn = Utility.Utility.GetSafeName(Constants.ReplicationRecordId);
            var versionColumn = Utility.Utility.GetSafeName(Constants.ReplicationVersionRecordId);

            var group = new List<KeyValuePair<string, List<string>>>();
            var groupSize = 0;

            void Emit()
            {
                if (group.Count == 0)
                {
                    return;
                }

                var statement = new ParameterizedStatement();
                var records = group.Select(g => AddParameter(statement, g.Key, "string")).ToList();
                var keep = group.SelectMany(g => g.Value).Select(v => AddParameter(statement, v, "string")).ToList();

                statement.Sql = $"DELETE FROM {versionTable.GetSafeName()} WHERE {recordColumn} IN ({string.Join(", ", records)})" +
                                (keep.Count > 0 ? $" AND {versionColumn} NOT IN ({string.Join(", ", keep)})" : "");
                statements.Add(statement);
                group.Clear();
                groupSize = 0;
            }

            foreach (var entry in versionsByRecord)
            {
                var size = 1 + entry.Value.Count;
                if (groupSize + size > maxParameters)
                {
                    Emit();
                }

                group.Add(entry);
                groupSize += size;
            }

            Emit();
            return statements;
        }

        /// <summary>
        /// The text sent for a value. Numbers use the invariant culture; whole numbers bound for an
        /// integer column drop any ".0" (Databricks will not cast "1.0" to BIGINT); JSON objects and
        /// arrays, and columns marked Serialize, are sent as JSON text.
        /// </summary>
        public static string FormatParameterValue(object value, ReplicationColumn column)
        {
            if (column.Serialize)
            {
                return value == null ? null : JsonConvert.SerializeObject(value);
            }

            if (value is JValue jValue)
            {
                value = jValue.Value;
            }

            switch (value)
            {
                case null:
                    return null;
                case string s:
                    return IntegralTypes.Contains(column.DataType) && TryGetWholeNumber(s, out var whole) ? whole : s;
                case bool b:
                    return b ? "true" : "false";
                case JToken token:
                    return token.ToString(Formatting.None);
                case decimal m:
                    return IntegralTypes.Contains(column.DataType) && m == decimal.Truncate(m)
                        ? decimal.Truncate(m).ToString(CultureInfo.InvariantCulture)
                        : m.ToString(CultureInfo.InvariantCulture);
                case double d:
                    return IntegralTypes.Contains(column.DataType) && Math.Abs(d % 1) == 0 && Math.Abs(d) < 9.2e18
                        ? ((long) d).ToString(CultureInfo.InvariantCulture)
                        : d.ToString("R", CultureInfo.InvariantCulture);
                case float f:
                    return f.ToString("R", CultureInfo.InvariantCulture);
                case IFormattable formattable:
                    return formattable.ToString(null, CultureInfo.InvariantCulture);
                default:
                    return value.ToString();
            }
        }

        private static bool TryGetWholeNumber(string text, out string whole)
        {
            whole = null;
            if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                number == decimal.Truncate(number) && text.Contains("."))
            {
                whole = decimal.Truncate(number).ToString(CultureInfo.InvariantCulture);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Adds a parameter and returns the SQL expression for it: :pN, cast to the column type
        /// unless the column is a string
        /// </summary>
        private static string AddParameter(ParameterizedStatement statement, string value, string dataType)
        {
            var name = $"p{statement.Parameters.Count}";
            statement.Parameters.Add(new StatementParameter(name, value));
            return string.Equals(dataType, "string", StringComparison.OrdinalIgnoreCase)
                ? $":{name}"
                : $"CAST(:{name} AS {dataType})";
        }
    }
}
