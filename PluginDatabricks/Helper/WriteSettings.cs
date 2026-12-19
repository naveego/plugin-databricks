using Aunalytics.Sdk.Plugins;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.Helper
{
    public class WriteSettings
    {
        public int CommitSLA { get; set; }
        public Schema Schema { get; set; }
        public ReplicationWriteRequest Replication { get; set; }
        public DataVersions DataVersions { get; set; }

        /// <summary>
        /// The prepared golden and version tables, when replicating
        /// </summary>
        public ReplicationTables ReplicationTables { get; set; }

        /// <summary>
        /// The prepared stored procedure and its parameters, when writing back
        /// </summary>
        public PreparedStoredProcedure StoredProcedure { get; set; }

        /// <summary>
        /// Returns if mode is set to replication
        /// </summary>
        /// <returns></returns>
        public bool IsReplication()
        {
            return Replication != null;
        }
    }
}
