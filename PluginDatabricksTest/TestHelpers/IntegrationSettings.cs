using System;
using PluginDatabricks.API.Utility;
using PluginDatabricks.Helper;
using Xunit;

namespace PluginDatabricksTest.TestHelpers
{
    /// <summary>
    /// Settings for tests against a real Databricks workspace, read from environment variables:
    /// DATABRICKS_HOST, DATABRICKS_WAREHOUSE_ID, and DATABRICKS_TOKEN and/or
    /// DATABRICKS_CLIENT_ID + DATABRICKS_CLIENT_SECRET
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
