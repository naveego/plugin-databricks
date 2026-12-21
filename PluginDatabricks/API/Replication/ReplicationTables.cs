using System.Collections.Generic;
using System.Linq;
using Aunalytics.Sdk.Plugins;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Replication
{
    public static partial class Replication
    {
        private static readonly string[] SystemColumns =
        {
            Constants.ReplicationRecordId, Constants.ReplicationVersionIds, Constants.ReplicationVersionRecordId
        };

        /// <summary>
        /// The column type for a property. TypeAtSource is never used: it can come from another
        /// system and not be valid here. Dates and times are strings, as in the other database plugins,
        /// so a badly formatted date cannot fail a write.
        /// </summary>
        public static string GetColumnType(PropertyType type)
        {
            switch (type)
            {
                case PropertyType.Integer:
                    return "bigint";
                case PropertyType.Float:
                    return "double";
                case PropertyType.Bool:
                    return "boolean";
                case PropertyType.Decimal:
                    return "decimal(38,18)";
                default:
                    return "string";
            }
        }

        /// <summary>
        /// One column per shape property. Column names come from property names, made unique
        /// ignoring case (Databricks column names are case-insensitive) and never equal to a
        /// Naveego column name.
        /// </summary>
        public static ReplicationTable ConvertSchemaToReplicationTable(Schema schema, string catalogName,
            string schemaName, string tableName)
        {
            var names = Utility.Utility.GetUniqueColumnNames(SystemColumns.Concat(schema.Properties.Select(p => p.Name)))
                .Skip(SystemColumns.Length)
                .ToList();

            return new ReplicationTable
            {
                CatalogName = catalogName,
                SchemaName = schemaName,
                TableName = tableName,
                Columns = schema.Properties.Select((property, i) => new ReplicationColumn
                {
                    ColumnName = names[i],
                    DataType = GetColumnType(property.Type),
                    PrimaryKey = false,
                    PropertyId = property.Id
                }).ToList()
            };
        }

        public static ReplicationTable GetGoldenReplicationTable(Schema schema, ConfigureReplicationFormData form)
        {
            var table = ConvertSchemaToReplicationTable(schema, form.CatalogName, form.SchemaName,
                form.GoldenTableName);
            table.Columns.Add(new ReplicationColumn
                {ColumnName = Constants.ReplicationRecordId, DataType = "string", PrimaryKey = true});
            table.Columns.Add(new ReplicationColumn
                {ColumnName = Constants.ReplicationVersionIds, DataType = "string", Serialize = true});
            return table;
        }

        public static ReplicationTable GetVersionReplicationTable(Schema schema, ConfigureReplicationFormData form)
        {
            var table = ConvertSchemaToReplicationTable(schema, form.CatalogName, form.SchemaName,
                form.VersionTableName);
            table.Columns.Add(new ReplicationColumn
                {ColumnName = Constants.ReplicationVersionRecordId, DataType = "string", PrimaryKey = true});
            table.Columns.Add(new ReplicationColumn
                {ColumnName = Constants.ReplicationRecordId, DataType = "string"});
            return table;
        }

        public static ReplicationTable GetMetaDataReplicationTable(string catalogName, string schemaName)
        {
            return new ReplicationTable
            {
                CatalogName = catalogName,
                SchemaName = schemaName,
                TableName = Constants.ReplicationMetaDataTableName,
                Columns = new List<ReplicationColumn>
                {
                    new ReplicationColumn {ColumnName = Constants.ReplicationMetaDataJobId, DataType = "string", PrimaryKey = true},
                    new ReplicationColumn {ColumnName = Constants.ReplicationMetaDataRequest, DataType = "string"},
                    new ReplicationColumn {ColumnName = Constants.ReplicationMetaDataReplicatedShapeId, DataType = "string"},
                    new ReplicationColumn {ColumnName = Constants.ReplicationMetaDataReplicatedShapeName, DataType = "string"},
                    new ReplicationColumn {ColumnName = Constants.ReplicationMetaDataTimestamp, DataType = "string"}
                }
            };
        }
    }
}
