using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using PluginDatabricks.API.Factory;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Replication
{
    public static partial class Replication
    {
        /// <summary>
        /// Creates the schema and table if they do not exist, adds any columns the table is missing,
        /// and returns the table with each column's actual type (an existing column keeps its type).
        /// CREATE SCHEMA IF NOT EXISTS needs no CREATE SCHEMA privilege when the schema exists.
        /// </summary>
        public static async Task<ReplicationTable> EnsureTableAsync(IApiClient client, ReplicationTable table,
            CancellationToken cancellationToken = default)
        {
            await client.ExecuteStatementAsync($"CREATE SCHEMA IF NOT EXISTS {table.GetSafeSchemaName()}", null,
                null, cancellationToken);

            var createSql = GetCreateTableStatement(table);
            Logger.Debug($"Ensuring table: {createSql}");
            await client.ExecuteStatementAsync(createSql, null, null, cancellationToken);

            // the result manifest always lists the columns; information_schema can lag behind
            var existing = await client.ExecuteStatementAsync($"SELECT * FROM {table.GetSafeName()} LIMIT 0", null,
                null, cancellationToken);
            var existingTypes = existing.Columns
                .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (g.First().TypeText ?? g.First().TypeName ?? "string").ToLowerInvariant(),
                    StringComparer.OrdinalIgnoreCase);

            var missing = table.Columns.Where(c => !existingTypes.ContainsKey(c.ColumnName)).ToList();
            if (missing.Count > 0)
            {
                var columns = string.Join(", ",
                    missing.Select(c => $"{Utility.Utility.GetSafeName(c.ColumnName)} {c.DataType}"));
                Logger.Info($"Adding columns to {table.GetSafeName()}: {columns}");
                await client.ExecuteStatementAsync($"ALTER TABLE {table.GetSafeName()} ADD COLUMNS ({columns})", null,
                    null, cancellationToken);
            }

            return new ReplicationTable
            {
                CatalogName = table.CatalogName,
                SchemaName = table.SchemaName,
                TableName = table.TableName,
                Columns = table.Columns.Select(c => new ReplicationColumn
                {
                    ColumnName = c.ColumnName,
                    DataType = existingTypes.TryGetValue(c.ColumnName, out var type) ? type : c.DataType,
                    PrimaryKey = c.PrimaryKey,
                    Serialize = c.Serialize,
                    PropertyId = c.PropertyId
                }).ToList()
            };
        }

        /// <summary>
        /// CREATE TABLE IF NOT EXISTS with column mapping, so column names may contain spaces and
        /// punctuation, and an informational primary key on the key column
        /// </summary>
        public static string GetCreateTableStatement(ReplicationTable table)
        {
            var sb = new StringBuilder($"CREATE TABLE IF NOT EXISTS {table.GetSafeName()} (");
            sb.Append(string.Join(", ", table.Columns.Select(c =>
                $"{Utility.Utility.GetSafeName(c.ColumnName)} {c.DataType}{(c.PrimaryKey ? " NOT NULL" : "")}")));

            var key = table.Columns.FirstOrDefault(c => c.PrimaryKey);
            if (key != null)
            {
                sb.Append(
                    $", CONSTRAINT {Utility.Utility.GetSafeName($"{table.TableName}_pk")} PRIMARY KEY ({Utility.Utility.GetSafeName(key.ColumnName)})");
            }

            sb.Append(") TBLPROPERTIES ('delta.columnMapping.mode' = 'name')");
            return sb.ToString();
        }

        public static async Task DropTableAsync(IApiClient client, ReplicationTable table,
            CancellationToken cancellationToken = default)
        {
            Logger.Info($"Dropping table {table.GetSafeName()}");
            await client.ExecuteStatementAsync($"DROP TABLE IF EXISTS {table.GetSafeName()}", null, null,
                cancellationToken);
        }
    }
}
