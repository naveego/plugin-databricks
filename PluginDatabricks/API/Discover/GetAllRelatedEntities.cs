using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Google.Protobuf.Collections;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Discover
{
    public static partial class Discover
    {
        public const string RelationshipForeignKey = "FOREIGN KEY";
        public const string RelationshipMultipartForeignKey = "MULTIPART FOREIGN KEY";
        public const string RelationshipReferencedBy = "REFERENCED BY FOREIGN KEY";
        public const string RelationshipMultipartReferencedBy = "REFERENCED BY MULTIPART FOREIGN KEY";

        // OUT: the table's own foreign keys. IN: other tables' foreign keys that reference the table.
        // system.information_schema is used because a foreign key can reference another catalog.
        private const string RelatedEntitiesQuery = @"SELECT
  'OUT' AS direction,
  rc.constraint_catalog, rc.constraint_schema, rc.constraint_name,
  fk.column_name AS source_column,
  pk.table_catalog AS foreign_catalog, pk.table_schema AS foreign_schema, pk.table_name AS foreign_table,
  pk.column_name AS foreign_column,
  fk.ordinal_position AS position
FROM system.information_schema.referential_constraints rc
JOIN system.information_schema.key_column_usage fk
  ON fk.constraint_catalog = rc.constraint_catalog AND fk.constraint_schema = rc.constraint_schema
  AND fk.constraint_name = rc.constraint_name
JOIN system.information_schema.key_column_usage pk
  ON pk.constraint_catalog = rc.unique_constraint_catalog AND pk.constraint_schema = rc.unique_constraint_schema
  AND pk.constraint_name = rc.unique_constraint_name AND pk.ordinal_position = fk.position_in_unique_constraint
WHERE fk.table_catalog = :c AND fk.table_schema = :s AND fk.table_name = :t
UNION ALL
SELECT
  'IN' AS direction,
  rc.constraint_catalog, rc.constraint_schema, rc.constraint_name,
  pk.column_name AS source_column,
  fk.table_catalog AS foreign_catalog, fk.table_schema AS foreign_schema, fk.table_name AS foreign_table,
  fk.column_name AS foreign_column,
  fk.ordinal_position AS position
FROM system.information_schema.referential_constraints rc
JOIN system.information_schema.key_column_usage fk
  ON fk.constraint_catalog = rc.constraint_catalog AND fk.constraint_schema = rc.constraint_schema
  AND fk.constraint_name = rc.constraint_name
JOIN system.information_schema.key_column_usage pk
  ON pk.constraint_catalog = rc.unique_constraint_catalog AND pk.constraint_schema = rc.unique_constraint_schema
  AND pk.constraint_name = rc.unique_constraint_name AND pk.ordinal_position = fk.position_in_unique_constraint
WHERE pk.table_catalog = :c AND pk.table_schema = :s AND pk.table_name = :t
ORDER BY direction, constraint_catalog, constraint_schema, constraint_name, position";

        /// <summary>
        /// Finds the informational foreign keys of each table schema, in both directions: the
        /// table's own foreign keys, and other tables' foreign keys that reference it. The source is
        /// always the input table. Query schemas have no relationships.
        /// </summary>
        public static async IAsyncEnumerable<RelatedEntity> GetAllRelatedEntities(IApiClient client,
            RepeatedField<Schema> schemas, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var schema in schemas)
            {
                if (!string.IsNullOrWhiteSpace(schema.Query))
                {
                    continue;
                }

                List<RelatedEntity> entities;
                try
                {
                    entities = await GetRelatedEntitiesForTableAsync(client, schema, cancellationToken);
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    Logger.Error(e, $"Could not discover related entities of {schema.Name}: {e.Message}");
                    continue;
                }

                foreach (var entity in entities)
                {
                    yield return entity;
                }
            }
        }

        private static async System.Threading.Tasks.Task<List<RelatedEntity>> GetRelatedEntitiesForTableAsync(
            IApiClient client, Schema schema, CancellationToken cancellationToken)
        {
            var name = Utility.Utility.ParseTableName(schema.Id);
            var result = await client.ExecuteStatementAsync(RelatedEntitiesQuery, new[]
            {
                new StatementParameter("c", name.Catalog.ToLowerInvariant()),
                new StatementParameter("s", name.Schema.ToLowerInvariant()),
                new StatementParameter("t", name.Table.ToLowerInvariant())
            }, null, cancellationToken);

            var rows = await result.ReadRowsAsync(cancellationToken).ToListAsync(cancellationToken);

            // one entity per constraint and direction, with its columns in key order
            return rows
                .GroupBy(r => (Direction: (string) r[0], Constraint: $"{r[1]}.{r[2]}.{r[3]}"))
                .Select(g =>
                {
                    var first = g.First();
                    var foreign = new TableName
                        {Catalog = (string) first[5], Schema = (string) first[6], Table = (string) first[7]};
                    var multipart = g.Count() > 1;
                    var outgoing = g.Key.Direction == "OUT";

                    return new RelatedEntity
                    {
                        SchemaId = schema.Id,
                        SourceResource = name.GetSafeName(),
                        SourceColumn = string.Join(", ", g.Select(r => Utility.Utility.GetSafeName((string) r[4]))),
                        ForeignResource = foreign.GetSafeName(),
                        ForeignColumn = string.Join(", ", g.Select(r => Utility.Utility.GetSafeName((string) r[8]))),
                        RelationshipName = outgoing
                            ? (multipart ? RelationshipMultipartForeignKey : RelationshipForeignKey)
                            : (multipart ? RelationshipMultipartReferencedBy : RelationshipReferencedBy)
                    };
                })
                .ToList();
        }
    }
}
