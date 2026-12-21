using System;
using System.Collections.Generic;
using System.Linq;
using PluginDatabricks.API.Utility;

namespace PluginDatabricks.Helper
{
    public class Settings
    {
        /// <summary>
        /// The workspace URL, e.g. https://adb-1234567890123456.7.azuredatabricks.net
        /// </summary>
        public string WorkspaceUrl { get; set; }

        /// <summary>
        /// The ID of the SQL warehouse that runs all statements
        /// </summary>
        public string WarehouseId { get; set; }

        /// <summary>
        /// One of Constants.AuthTypes
        /// </summary>
        public string AuthType { get; set; } = Constants.AuthTypeOAuthM2M;

        /// <summary>
        /// Service principal application ID, used when AuthType is OAuth M2M
        /// </summary>
        public string ClientId { get; set; }

        /// <summary>
        /// Service principal OAuth secret, used when AuthType is OAuth M2M
        /// </summary>
        public string ClientSecret { get; set; }

        /// <summary>
        /// Personal access token, used when AuthType is Personal Access Token
        /// </summary>
        public string AccessToken { get; set; }

        /// <summary>
        /// Optional catalogs (catalog) or schemas (catalog.schema) to discover. Empty means everything.
        /// </summary>
        public List<string> DiscoveryScope { get; set; } = new List<string>();

        public bool DisableDiscovery { get; set; }

        public int WarehouseStartTimeoutSeconds { get; set; } = Constants.DefaultWarehouseStartTimeoutSeconds;

        public int ReplicationBatchSize { get; set; } = Constants.DefaultReplicationBatchSize;

        /// <summary>
        /// Validates the settings input object
        /// </summary>
        /// <exception cref="Exception"></exception>
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(WorkspaceUrl))
            {
                throw new Exception("The WorkspaceUrl property must be set");
            }

            // throws if the URL is not usable
            GetWorkspaceUrl();

            if (string.IsNullOrWhiteSpace(WarehouseId))
            {
                throw new Exception("The WarehouseId property must be set");
            }

            switch (AuthType)
            {
                case Constants.AuthTypeOAuthM2M:
                    if (string.IsNullOrWhiteSpace(ClientId))
                    {
                        throw new Exception("The ClientId property must be set when AuthType is OAuth M2M");
                    }

                    if (string.IsNullOrWhiteSpace(ClientSecret))
                    {
                        throw new Exception("The ClientSecret property must be set when AuthType is OAuth M2M");
                    }

                    break;
                case Constants.AuthTypePat:
                    if (string.IsNullOrWhiteSpace(AccessToken))
                    {
                        throw new Exception(
                            "The AccessToken property must be set when AuthType is Personal Access Token");
                    }

                    break;
                default:
                    throw new Exception(
                        $"The AuthType property must be one of: {string.Join(", ", Constants.AuthTypes.Select(t => $"'{t}'"))}");
            }

            if (WarehouseStartTimeoutSeconds <= 0)
            {
                throw new Exception("The WarehouseStartTimeoutSeconds property must be greater than 0");
            }

            if (ReplicationBatchSize <= 0)
            {
                throw new Exception("The ReplicationBatchSize property must be greater than 0");
            }

            try
            {
                GetDiscoveryScope();
            }
            catch (FormatException e)
            {
                throw new Exception(e.Message);
            }
        }

        /// <summary>
        /// Gets the normalized workspace URL: https://host[:port] with no path, query or trailing slash.
        /// Accepts a bare hostname (as shown in a warehouse's connection details) or a URL copied
        /// from the browser, which may include a path and ?o=workspace-id.
        /// </summary>
        /// <returns></returns>
        /// <exception cref="Exception">The URL is not a valid https URL</exception>
        public string GetWorkspaceUrl()
        {
            var raw = WorkspaceUrl?.Trim() ?? "";

            if (!raw.Contains("://"))
            {
                raw = $"https://{raw}";
            }

            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
            {
                throw new Exception($"The WorkspaceUrl property '{WorkspaceUrl}' is not a valid URL");
            }

            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                throw new Exception("The WorkspaceUrl property must use https");
            }

            return $"https://{uri.Authority}";
        }

        /// <summary>
        /// Returns true when the OAuth M2M (service principal) credentials should be used
        /// </summary>
        /// <returns></returns>
        public bool IsOAuthM2M()
        {
            return AuthType == Constants.AuthTypeOAuthM2M;
        }

        /// <summary>
        /// Gets the parsed discovery scope. Empty means discover everything.
        /// </summary>
        /// <returns></returns>
        public List<DiscoveryScopeEntry> GetDiscoveryScope()
        {
            return API.Utility.DiscoveryScope.Parse(DiscoveryScope);
        }
    }
}
