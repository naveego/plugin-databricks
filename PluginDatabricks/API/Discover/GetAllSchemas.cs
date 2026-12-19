using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;
using PluginDatabricks.Helper;

namespace PluginDatabricks.API.Discover
{
    /// <summary>
    /// A catalog to discover, and optionally the only schemas in it to discover
    /// </summary>
    public class CatalogScope
    {
        public string Catalog { get; set; }

        /// <summary>
        /// Lowercase schema names, or null for every schema in the catalog
        /// </summary>
        public List<string> Schemas { get; set; }
    }

    public static partial class Discover
    {
        /// <summary>
        /// Catalogs never discovered when no Discovery Scope is set
        /// </summary>
        public static readonly string[] ExcludedCatalogs = {"system", "hive_metastore", "__databricks_internal"};

        /// <summary>
        /// Tables whose columns are read with a LIMIT 0 query at the same time
        /// </summary>
        public const int ColumnFallbackConcurrency = 4;

        private const string ListCatalogsQuery = @"SELECT catalog_name
FROM system.information_schema.catalogs
WHERE catalog_name NOT IN ('system', 'hive_metastore', '__databricks_internal')
ORDER BY catalog_name";

        // tables are listed from TABLES and LEFT JOINed to COLUMNS, because COLUMNS can be missing
        // rows for a table (seen in the samples catalog until a table is first queried)
        private const string TablesAndColumnsQuery = @"SELECT
  t.table_catalog,
  t.table_schema,
  t.table_name,
  t.comment AS table_comment,
  c.column_name,
  c.data_type,
  c.full_data_type,
  c.is_nullable,
  c.comment AS column_comment,
  CASE WHEN pk.column_name IS NULL THEN 0 ELSE 1 END AS is_key
FROM {0}.information_schema.tables t
LEFT JOIN {0}.information_schema.columns c
  ON c.table_schema = t.table_schema AND c.table_name = t.table_name
LEFT JOIN (
  SELECT k.table_schema, k.table_name, k.column_name
  FROM {0}.information_schema.table_constraints tc
  JOIN {0}.information_schema.key_column_usage k
    ON k.constraint_schema = tc.constraint_schema AND k.constraint_name = tc.constraint_name
  WHERE tc.constraint_type = 'PRIMARY KEY'
) pk
  ON pk.table_schema = c.table_schema AND pk.table_name = c.table_name AND pk.column_name = c.column_name
WHERE t.table_schema <> 'information_schema'{1}
ORDER BY t.table_schema, t.table_name, c.ordinal_position";

        // column positions in TablesAndColumnsQuery
        private const int ColCatalog = 0;
        private const int ColSchema = 1;
        private const int ColTable = 2;
        private const int ColTableComment = 3;
        private const int ColColumn = 4;
        private const int ColDataType = 5;
        private const int ColFullDataType = 6;
        private const int ColIsNullable = 7;
        private const int ColColumnComment = 8;
        private const int ColIsKey = 9;

        /// <summary>
        /// Resolves the Discovery Scope setting to catalogs. With no scope, every catalog the
        /// credentials can see is used, except the system catalogs.
        /// </summary>
        public static async Task<List<CatalogScope>> GetCatalogsInScopeAsync(IApiClient client, Settings settings,
            CancellationToken cancellationToken = default)
        {
            var entries = settings.GetDiscoveryScope();

            if (entries.Count == 0)
            {
                var catalogs = new List<CatalogScope>();
                var result = await client.ExecuteStatementAsync(ListCatalogsQuery, null, null, cancellationToken);
                await foreach (var row in result.ReadRowsAsync(cancellationToken))
                {
                    catalogs.Add(new CatalogScope {Catalog = (string) row[0]});
                }

                return catalogs;
            }

            return GroupScope(entries);
        }

        /// <summary>
        /// Groups Discovery Scope entries by catalog. A catalog listed on its own covers all its schemas.
        /// Names are lowercased, as Unity Catalog stores them.
        /// </summary>
        public static List<CatalogScope> GroupScope(IEnumerable<DiscoveryScopeEntry> entries)
        {
            var scopes = new List<CatalogScope>();
            foreach (var group in entries.GroupBy(e => e.Catalog.ToLowerInvariant()))
            {
                var wholeCatalog = group.Any(e => e.Schema == null);
                scopes.Add(new CatalogScope
                {
                    Catalog = group.Key,
                    Schemas = wholeCatalog
                        ? null
                        : group.Select(e => e.Schema.ToLowerInvariant()).Distinct().ToList()
                });
            }

            return scopes;
        }

        /// <summary>
        /// Discovers every table and view in scope, with its columns and informational primary key.
        /// Samples and counts are left out (count is Unavailable); a refresh adds them.
        /// A catalog that cannot be read is logged and skipped.
        /// </summary>
        public static async IAsyncEnumerable<Schema> GetAllSchemas(IApiClient client, Settings settings,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var scope in await GetCatalogsInScopeAsync(client, settings, cancellationToken))
            {
                List<Schema> schemas;
                try
                {
                    schemas = await GetSchemasAsync(client, scope.Catalog, scope.Schemas, null, cancellationToken);
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    Logger.Error(e, $"Skipping catalog {scope.Catalog}: {e.Message}");
                    continue;
                }

                Logger.Info($"Catalog {scope.Catalog}: {schemas.Count} tables and views");

                foreach (var schema in schemas)
                {
                    yield return schema;
                }
            }
        }

        /// <summary>
        /// Reads table and column metadata for one catalog, optionally limited to some schemas or
        /// one table. Tables that information_schema lists without columns get their columns from
        /// a LIMIT 0 query.
        /// </summary>
        /// <param name="client"></param>
        /// <param name="catalog"></param>
        /// <param name="schemaNames">Lowercase schema names, or null for all</param>
        /// <param name="tableName">Lowercase table name, or null for all</param>
        /// <param name="cancellationToken"></param>
        public static async Task<List<Schema>> GetSchemasAsync(IApiClient client, string catalog,
            IReadOnlyList<string> schemaNames, string tableName, CancellationToken cancellationToken)
        {
            var parameters = new List<StatementParameter>();
            var filter = new StringBuilder();

            if (schemaNames != null && schemaNames.Count > 0)
            {
                var names = schemaNames.Select((s, i) =>
                {
                    parameters.Add(new StatementParameter($"s{i}", s));
                    return $":s{i}";
                });
                filter.Append($"\n  AND t.table_schema IN ({string.Join(", ", names)})");
            }

            if (tableName != null)
            {
                parameters.Add(new StatementParameter("t", tableName));
                filter.Append("\n  AND t.table_name = :t");
            }

            var query = string.Format(TablesAndColumnsQuery, Utility.Utility.GetSafeName(catalog), filter);
            var result = await client.ExecuteStatementAsync(query, parameters, new StatementOptions
            {
                // a whole catalog's metadata can be large
                Disposition = tableName == null ? Disposition.ExternalLinks : Disposition.Inline
            }, cancellationToken);

            var schemas = new List<Schema>();
            Schema current = null;
            string currentId = null;

            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                var name = new TableName
                {
                    Catalog = (string) row[ColCatalog],
                    Schema = (string) row[ColSchema],
                    Table = (string) row[ColTable]
                };
                var id = name.GetSafeName();

                if (id != currentId)
                {
                    currentId = id;
                    current = new Schema
                    {
                        Id = id,
                        Name = name.GetDisplayName(),
                        Description = row[ColTableComment] as string ?? "",
                        DataFlowDirection = Schema.Types.DataFlowDirection.Read,
                        Count = new Count {Kind = Count.Types.Kind.Unavailable}
                    };
                    schemas.Add(current);
                }

                var columnName = row[ColColumn] as string;
                if (columnName == null)
                {
                    // the table has no rows in information_schema.columns
                    continue;
                }

                var dataType = row[ColDataType] as string;
                var fullDataType = row[ColFullDataType] as string;
                current.Properties.Add(new Property
                {
                    Id = Utility.Utility.GetSafeName(columnName),
                    Name = columnName,
                    Description = row[ColColumnComment] as string ?? "",
                    Type = TypeConversion.GetPropertyType(dataType, fullDataType),
                    TypeAtSource = (fullDataType ?? dataType ?? "").ToLowerInvariant(),
                    IsKey = row[ColIsKey] is long isKey && isKey == 1,
                    IsNullable = row[ColIsNullable] as string != "NO",
                    IsCreateCounter = false,
                    IsUpdateCounter = false,
                    PublisherMetaJson = ""
                });
            }

            var withoutColumns = schemas.Where(s => s.Properties.Count == 0).ToList();
            if (withoutColumns.Count > 0)
            {
                Logger.Info(
                    $"Catalog {catalog}: reading columns of {withoutColumns.Count} tables that information_schema lists without columns");
                await FillColumnsFromQueryAsync(client, withoutColumns, cancellationToken);
            }

            return schemas;
        }

        /// <summary>
        /// Gets columns from the result manifest of SELECT * ... LIMIT 0, a few tables at a time.
        /// A table that cannot be read keeps no properties and gets an error.
        /// </summary>
        private static async Task FillColumnsFromQueryAsync(IApiClient client, IEnumerable<Schema> schemas,
            CancellationToken cancellationToken)
        {
            using var throttle = new SemaphoreSlim(ColumnFallbackConcurrency);

            await Task.WhenAll(schemas.Select(async schema =>
            {
                await throttle.WaitAsync(cancellationToken);
                try
                {
                    var result = await client.ExecuteStatementAsync($"SELECT * FROM {schema.Id} LIMIT 0", null,
                        null, cancellationToken);
                    schema.Properties.AddRange(GetPropertiesFromColumns(result.Columns));
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    Logger.Error(e, $"Could not read the columns of {schema.Name}: {e.Message}");
                    schema.Errors.Add($"Could not read the columns of {schema.Name}: {e.Message}");
                }
                finally
                {
                    throttle.Release();
                }
            }));
        }

        /// <summary>
        /// Properties from a statement result's columns. Nullability is not known, so every property
        /// is nullable; repeated names get suffixes so IDs stay unique.
        /// </summary>
        public static List<Property> GetPropertiesFromColumns(IReadOnlyList<ColumnInfo> columns)
        {
            var names = Utility.Utility.GetUniqueColumnNames(columns.Select(c => c.Name));

            return columns.Select((column, i) => new Property
            {
                Id = Utility.Utility.GetSafeName(names[i]),
                Name = names[i],
                Description = "",
                Type = TypeConversion.GetPropertyType(column.TypeName, column.TypeText),
                TypeAtSource = (column.TypeText ?? column.TypeName ?? "").ToLowerInvariant(),
                IsKey = false,
                IsNullable = true,
                IsCreateCounter = false,
                IsUpdateCounter = false,
                PublisherMetaJson = ""
            }).ToList();
        }
    }
}
