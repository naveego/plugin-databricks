using System;
using PluginDatabricks.API.Utility;
using PluginDatabricks.Helper;
using Xunit;

namespace PluginDatabricksTest.TestHelpers
{
    /// <summary>
    /// Settings for tests against a real Databricks workspace, read from environment variables:
    /// DATABRICKS_HOST, DATABRICKS_WAREHOUSE_ID, and DATABRICKS_TOKEN and/or
    /// DATABRICKS_CLIENT_ID + DATABRICKS_CLIENT_SECRET. Tests that create tables also need
    /// DATABRICKS_TEST_SCHEMA (catalog.schema) where the credentials can create, modify and drop tables.
    /// </summary>
    public static class IntegrationSettings
    {
        public static string Host => Env("DATABRICKS_HOST");
        public static string WarehouseId => Env("DATABRICKS_WAREHOUSE_ID");
        public static string Token => Env("DATABRICKS_TOKEN");
        public static string ClientId => Env("DATABRICKS_CLIENT_ID");
        public static string ClientSecret => Env("DATABRICKS_CLIENT_SECRET");

        public static bool HasWorkspace => Host != null && WarehouseId != null;
        public static bool HasPat => HasWorkspace && Token != null;
        public static bool HasOAuth => HasWorkspace && ClientId != null && ClientSecret != null;

        /// <summary>
        /// catalog.schema where tests may create tables
        /// </summary>
        public static string TestSchema => Env("DATABRICKS_TEST_SCHEMA");

        public static bool HasWritableSchema => (HasOAuth || HasPat) && TestSchema != null;

        public static string TestCatalogName => TestSchema?.Split('.')[0];
        public static string TestSchemaName => TestSchema?.Split('.')[1];

        /// <summary>
        /// The service principal when configured (it is what the grants are for), else the PAT
        /// </summary>
        public static Settings WritableSettings()
        {
            return HasOAuth ? OAuthSettings() : PatSettings();
        }

        public static Settings PatSettings()
        {
            return new Settings
            {
                WorkspaceUrl = Host,
                WarehouseId = WarehouseId,
                AuthType = Constants.AuthTypePat,
                AccessToken = Token
            };
        }

        public static Settings OAuthSettings()
        {
            return new Settings
            {
                WorkspaceUrl = Host,
                WarehouseId = WarehouseId,
                AuthType = Constants.AuthTypeOAuthM2M,
                ClientId = ClientId,
                ClientSecret = ClientSecret
            };
        }

        private static string Env(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }

    /// <summary>
    /// A test that needs a workspace and a personal access token; skipped when they are not configured
    /// </summary>
    public sealed class PatFactAttribute : FactAttribute
    {
        public PatFactAttribute()
        {
            if (!IntegrationSettings.HasPat)
            {
                Skip = "Set DATABRICKS_HOST, DATABRICKS_WAREHOUSE_ID and DATABRICKS_TOKEN to run";
            }
        }
    }

    /// <summary>
    /// A test that creates tables; skipped unless credentials and DATABRICKS_TEST_SCHEMA are set
    /// </summary>
    public sealed class WritableFactAttribute : FactAttribute
    {
        public WritableFactAttribute()
        {
            if (!IntegrationSettings.HasWritableSchema)
            {
                Skip = "Set the workspace and credential variables and DATABRICKS_TEST_SCHEMA (catalog.schema) to run";
            }
        }
    }

    /// <summary>
    /// A test that needs a workspace and service principal credentials; skipped when they are not configured
    /// </summary>
    public sealed class OAuthFactAttribute : FactAttribute
    {
        public OAuthFactAttribute()
        {
            if (!IntegrationSettings.HasOAuth)
            {
                Skip = "Set DATABRICKS_HOST, DATABRICKS_WAREHOUSE_ID, DATABRICKS_CLIENT_ID and DATABRICKS_CLIENT_SECRET to run";
            }
        }
    }
}
