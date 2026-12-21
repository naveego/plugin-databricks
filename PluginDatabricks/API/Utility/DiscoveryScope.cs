using System;
using System.Collections.Generic;

namespace PluginDatabricks.API.Utility
{
    /// <summary>
    /// One entry of the DiscoveryScope setting: a whole catalog, or one schema in a catalog
    /// </summary>
    public class DiscoveryScopeEntry
    {
        public string Catalog { get; set; }

        /// <summary>
        /// Null when the entry covers the whole catalog
        /// </summary>
        public string Schema { get; set; }
    }

    public static class DiscoveryScope
    {
        /// <summary>
        /// Parses DiscoveryScope setting entries. Each entry is catalog or catalog.schema.
        /// Blank entries are ignored. An empty result means discover everything.
        /// </summary>
        /// <param name="entries"></param>
        /// <returns>The parsed entries</returns>
        /// <exception cref="FormatException">An entry is not catalog or catalog.schema</exception>
        public static List<DiscoveryScopeEntry> Parse(IEnumerable<string> entries)
        {
            var result = new List<DiscoveryScopeEntry>();

            if (entries == null)
            {
                return result;
            }

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    continue;
                }

                List<string> parts;
                try
                {
                    parts = Utility.SplitIdentifier(entry);
                }
                catch (FormatException e)
                {
                    throw new FormatException($"Discovery Scope entry '{entry}' is not valid: {e.Message}");
                }

                if (parts.Count > 2)
                {
                    throw new FormatException(
                        $"Discovery Scope entry '{entry}' must be a catalog or catalog.schema, not a table.");
                }

                result.Add(new DiscoveryScopeEntry
                {
                    Catalog = parts[0],
                    Schema = parts.Count == 2 ? parts[1] : null
                });
            }

            return result;
        }
    }
}
