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
    }
}
