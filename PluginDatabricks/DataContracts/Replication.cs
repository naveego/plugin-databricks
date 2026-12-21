using System;
using System.Collections.Generic;
using System.Linq;
using Aunalytics.Sdk.Plugins;
using PluginDatabricks.API.Utility;

namespace PluginDatabricks.DataContracts
{
    /// <summary>
    /// The replication form: where the golden and version tables go
    /// </summary>
    public class ConfigureReplicationFormData
    {
        public string CatalogName { get; set; }
        public string SchemaName { get; set; }
        public string GoldenTableName { get; set; }
        public string VersionTableName { get; set; }
    }

    public class ReplicationColumn
    {
        public string ColumnName { get; set; }

        /// <summary>
        /// Databricks type, e.g. string, bigint or decimal(38,18)
        /// </summary>
        public string DataType { get; set; }

        public bool PrimaryKey { get; set; }

        /// <summary>
        /// The value is stored as JSON text
        /// </summary>
        public bool Serialize { get; set; }

        /// <summary>
        /// The shape property this column holds, or null for a Naveego column
        /// </summary>
        public string PropertyId { get; set; }
    }

    public class ReplicationTable
    {
        public string CatalogName { get; set; }
        public string SchemaName { get; set; }
        public string TableName { get; set; }
        public List<ReplicationColumn> Columns { get; set; } = new List<ReplicationColumn>();

        public string GetSafeName()
        {
            return new TableName {Catalog = CatalogName, Schema = SchemaName, Table = TableName}.GetSafeName();
        }

        public string GetSafeSchemaName()
        {
            return $"{Utility.GetSafeName(CatalogName)}.{Utility.GetSafeName(SchemaName)}";
        }

        public ReplicationColumn GetKeyColumn()
        {
            return Columns.FirstOrDefault(c => c.PrimaryKey) ??
                   throw new InvalidOperationException($"Replication table {TableName} has no key column.");
        }

        public ReplicationColumn FindColumn(string name)
        {
            return Columns.FirstOrDefault(c => string.Equals(c.ColumnName, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public class ReplicationMetaData
    {
        public PrepareWriteRequest Request { get; set; }
        public DateTime Timestamp { get; set; }
        public string ReplicatedShapeId { get; set; }
        public string ReplicatedShapeName { get; set; }
    }

    /// <summary>
    /// The golden and version tables of a prepared replication job, with their actual column types
    /// </summary>
    public class ReplicationTables
    {
        public ReplicationTable Golden { get; set; }
        public ReplicationTable Version { get; set; }
    }
}
