using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Newtonsoft.Json;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Read
{
    public static partial class Read
    {
        /// <summary>
        /// Results up to this many rows are fetched INLINE; larger or unlimited reads use EXTERNAL_LINKS
        /// </summary>
        public const long MaxInlineRows = 10000;

        /// <summary>
        /// Publishes the records of a schema: the user's query, or every row of the table
        /// </summary>
        /// <param name="client"></param>
        /// <param name="schema"></param>
        /// <param name="limit">Maximum records; 0 or less means no limit</param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public static async IAsyncEnumerable<Record> ReadRecords(IApiClient client, Schema schema, long limit,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var result = await client.ExecuteStatementAsync(GetReadQuery(schema, limit), null, new StatementOptions
            {
                Disposition = limit > 0 && limit <= MaxInlineRows ? Disposition.Inline : Disposition.ExternalLinks,
                RowLimit = limit > 0 ? limit : (long?) null
            }, cancellationToken);

            var mapping = MapProperties(schema, result.Columns);

            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                yield return ToRecord(row, mapping);
            }
        }

        /// <summary>
        /// The statement that reads a schema. A table name is parsed and re-quoted, so a schema ID
        /// can only ever name a table.
        /// </summary>
        public static string GetReadQuery(Schema schema, long limit = 0)
        {
            if (!string.IsNullOrWhiteSpace(schema.Query))
            {
                // the row limit is applied through the API, so the user's query is sent unchanged
                return Utility.Utility.CleanQuery(schema.Query);
            }

            var table = Utility.Utility.ParseTableName(schema.Id).GetSafeName();
            return limit > 0 ? $"SELECT * FROM {table} LIMIT {limit}" : $"SELECT * FROM {table}";
        }

        /// <summary>
        /// Pairs each property with the index of its result column (-1 when the result has no such column)
        /// </summary>
        public static List<(Property Property, int Index)> MapProperties(Schema schema,
            IReadOnlyList<ColumnInfo> columns)
        {
            var names = Utility.Utility.GetUniqueColumnNames(columns.Select(c => c.Name));
            var mapping = new List<(Property, int)>();

            foreach (var property in schema.Properties)
            {
                var index = FindColumn(property, names);
                if (index < 0)
                {
                    Logger.Info(
                        $"Schema {schema.Name}: no result column for property {property.Id}, it will be published as null");
                }

                mapping.Add((property, index));
            }

            return mapping;
        }

        /// <summary>
        /// Converts a result row to a record keyed by property ID
        /// </summary>
        public static Record ToRecord(object[] row, List<(Property Property, int Index)> mapping)
        {
            var recordMap = new Dictionary<string, object>();

            foreach (var (property, index) in mapping)
            {
                recordMap[property.Id] = index >= 0 && index < row.Length
                    ? TypeConversion.FormatForProperty(row[index], property.Type)
                    : null;
            }

            return new Record
            {
                Action = Record.Types.Action.Upsert,
                DataJson = JsonConvert.SerializeObject(recordMap)
            };
        }

        private static int FindColumn(Property property, IReadOnlyList<string> names)
        {
            // discovered properties have IDs like `name`
            for (var i = 0; i < names.Count; i++)
            {
                if (Utility.Utility.GetSafeName(names[i]) == property.Id)
                {
                    return i;
                }
            }

            // properties built elsewhere may use the bare name
            foreach (var comparison in new[] {StringComparison.Ordinal, StringComparison.OrdinalIgnoreCase})
            {
                for (var i = 0; i < names.Count; i++)
                {
                    if (string.Equals(names[i], property.Id, comparison) ||
                        string.Equals(names[i], property.Name, comparison) ||
                        string.Equals(Utility.Utility.GetSafeName(names[i]), property.Id, comparison))
                    {
                        return i;
                    }
                }
            }

            return -1;
        }
    }
}
