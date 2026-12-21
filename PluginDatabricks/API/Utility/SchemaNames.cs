using System;
using System.Collections.Generic;

namespace PluginDatabricks.API.Utility
{
    /// <summary>
    /// The three parts of a Unity Catalog table name
    /// </summary>
    public class TableName
    {
        public string Catalog { get; set; }
        public string Schema { get; set; }
        public string Table { get; set; }

        /// <summary>
        /// The quoted name used as a schema ID and in SQL: `catalog`.`schema`.`table`
        /// </summary>
        public string GetSafeName()
        {
            return $"{Utility.GetSafeName(Catalog)}.{Utility.GetSafeName(Schema)}.{Utility.GetSafeName(Table)}";
        }

        /// <summary>
        /// The display name: catalog.schema.table
        /// </summary>
        public string GetDisplayName()
        {
            return $"{Catalog}.{Schema}.{Table}";
        }
    }

    public static partial class Utility
    {
        /// <summary>
        /// Parses a table schema ID such as `catalog`.`schema`.`table`
        /// </summary>
        /// <exception cref="FormatException">The ID is not a three-part name</exception>
        public static TableName ParseTableName(string schemaId)
        {
            var parts = SplitIdentifier(schemaId);
            if (parts.Count != 3)
            {
                throw new FormatException(
                    $"'{schemaId}' is not a table name in the form catalog.schema.table.");
            }

            return new TableName {Catalog = parts[0], Schema = parts[1], Table = parts[2]};
        }

        /// <summary>
        /// Makes result column names unique, as properties need unique IDs: a repeated name gets
        /// _1, _2, ... appended, skipping names already taken. Blank names become UNKNOWN_0, UNKNOWN_1, ...
        /// </summary>
        public static List<string> GetUniqueColumnNames(IEnumerable<string> names)
        {
            var result = new List<string>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var unknown = 0;

            foreach (var raw in names)
            {
                var name = string.IsNullOrWhiteSpace(raw) ? $"UNKNOWN_{unknown++}" : raw;

                if (taken.Contains(name))
                {
                    var suffix = 1;
                    while (taken.Contains($"{name}_{suffix}"))
                    {
                        suffix++;
                    }

                    name = $"{name}_{suffix}";
                }

                taken.Add(name);
                result.Add(name);
            }

            return result;
        }

        /// <summary>
        /// Removes trailing semicolons and whitespace, so a user query can be wrapped in a subquery
        /// </summary>
        public static string CleanQuery(string query)
        {
            return (query ?? "").Trim().TrimEnd(';', ' ', '\t', '\r', '\n');
        }
    }
}
