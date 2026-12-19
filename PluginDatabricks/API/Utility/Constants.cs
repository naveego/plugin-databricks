namespace PluginDatabricks.API.Utility
{
    public static class Constants
    {
        // authentication types, must match the AuthType enum in manifest.json
        public const string AuthTypeOAuthM2M = "OAuth M2M";
        public const string AuthTypePat = "Personal Access Token";
        public static readonly string[] AuthTypes = {AuthTypeOAuthM2M, AuthTypePat};

        // setting defaults, must match the defaults in manifest.json
        public const int DefaultWarehouseStartTimeoutSeconds = 600;
        public const int DefaultReplicationBatchSize = 500;

        /// <summary>
        /// Databricks rejects statements with more named parameters than this
        /// </summary>
        public const int MaxStatementParameters = 10000;

        // replication column and table names, the same as the other Naveego database plugins
        public const string ReplicationRecordId = "NaveegoReplicationRecordId";
        public const string ReplicationVersionIds = "NaveegoVersionIds";
        public const string ReplicationVersionRecordId = "NaveegoReplicationVersionRecordId";

        public const string ReplicationMetaDataTableName = "NaveegoReplicationMetaData";
        public const string ReplicationMetaDataJobId = "NaveegoJobId";
        public const string ReplicationMetaDataRequest = "Request";
        public const string ReplicationMetaDataReplicatedShapeId = "NaveegoShapeId";
        public const string ReplicationMetaDataReplicatedShapeName = "NaveegoShapeName";
        public const string ReplicationMetaDataTimestamp = "Timestamp";
    }
}
