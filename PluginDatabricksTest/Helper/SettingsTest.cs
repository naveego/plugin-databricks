using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using PluginDatabricks.API.Utility;
using PluginDatabricks.Helper;
using Xunit;

namespace PluginDatabricksTest.Helper
{
    public class SettingsTest
    {
        private static Settings GetOAuthSettings()
        {
            return new Settings
            {
                WorkspaceUrl = "https://adb-1234567890123456.7.azuredatabricks.net",
                WarehouseId = "abcdef1234567890",
                AuthType = Constants.AuthTypeOAuthM2M,
                ClientId = "client-id",
                ClientSecret = "client-secret"
            };
        }

        private static Settings GetPatSettings()
        {
            return new Settings
            {
                WorkspaceUrl = "https://adb-1234567890123456.7.azuredatabricks.net",
                WarehouseId = "abcdef1234567890",
                AuthType = Constants.AuthTypePat,
                AccessToken = "dapi-token"
            };
        }

        [Fact]
        public void ValidateValidOAuthTest()
        {
            var settings = GetOAuthSettings();

            settings.Validate();

            Assert.True(settings.IsOAuthM2M());
        }

        [Fact]
        public void ValidateValidPatTest()
        {
            var settings = GetPatSettings();

            settings.Validate();

            Assert.False(settings.IsOAuthM2M());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void ValidateMissingWorkspaceUrlTest(string workspaceUrl)
        {
            var settings = GetOAuthSettings();
            settings.WorkspaceUrl = workspaceUrl;

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The WorkspaceUrl property must be set", e.Message);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void ValidateMissingWarehouseIdTest(string warehouseId)
        {
            var settings = GetOAuthSettings();
            settings.WarehouseId = warehouseId;

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The WarehouseId property must be set", e.Message);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("oauth m2m")]
        [InlineData("Entra ID")]
        public void ValidateUnknownAuthTypeTest(string authType)
        {
            var settings = GetOAuthSettings();
            settings.AuthType = authType;

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The AuthType property must be one of: 'OAuth M2M', 'Personal Access Token'", e.Message);
        }

        [Fact]
        public void ValidateOAuthMissingClientIdTest()
        {
            var settings = GetOAuthSettings();
            settings.ClientId = "";

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The ClientId property must be set when AuthType is OAuth M2M", e.Message);
        }

        [Fact]
        public void ValidateOAuthMissingClientSecretTest()
        {
            var settings = GetOAuthSettings();
            settings.ClientSecret = null;

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The ClientSecret property must be set when AuthType is OAuth M2M", e.Message);
        }

        [Fact]
        public void ValidateOAuthIgnoresAccessTokenTest()
        {
            var settings = GetOAuthSettings();
            settings.AccessToken = null;

            settings.Validate();

            Assert.True(settings.IsOAuthM2M());
        }

        [Fact]
        public void ValidatePatMissingAccessTokenTest()
        {
            var settings = GetPatSettings();
            settings.AccessToken = " ";

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The AccessToken property must be set when AuthType is Personal Access Token", e.Message);
        }

        [Fact]
        public void ValidatePatIgnoresClientCredentialsTest()
        {
            // the platform may fill in client credentials, but AuthType alone decides
            var settings = GetPatSettings();
            settings.ClientId = "client-id";
            settings.ClientSecret = "client-secret";

            settings.Validate();

            Assert.False(settings.IsOAuthM2M());
        }

        [Theory]
        [InlineData("https://adb-1.2.azuredatabricks.net", "https://adb-1.2.azuredatabricks.net")]
        [InlineData("https://adb-1.2.azuredatabricks.net/", "https://adb-1.2.azuredatabricks.net")]
        [InlineData("adb-1.2.azuredatabricks.net", "https://adb-1.2.azuredatabricks.net")]
        [InlineData("  adb-1.2.azuredatabricks.net  ", "https://adb-1.2.azuredatabricks.net")]
        [InlineData("https://adb-1.2.azuredatabricks.net/?o=1234567890#", "https://adb-1.2.azuredatabricks.net")]
        [InlineData("https://adb-1.2.azuredatabricks.net/sql/editor", "https://adb-1.2.azuredatabricks.net")]
        [InlineData("https://localhost:8443", "https://localhost:8443")]
        public void GetWorkspaceUrlTest(string input, string expected)
        {
            var settings = GetOAuthSettings();
            settings.WorkspaceUrl = input;

            Assert.Equal(expected, settings.GetWorkspaceUrl());
        }

        [Fact]
        public void ValidateHttpWorkspaceUrlTest()
        {
            var settings = GetOAuthSettings();
            settings.WorkspaceUrl = "http://adb-1.2.azuredatabricks.net";

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The WorkspaceUrl property must use https", e.Message);
        }

        [Theory]
        [InlineData("https://")]
        [InlineData("not a url")]
        public void ValidateInvalidWorkspaceUrlTest(string workspaceUrl)
        {
            var settings = GetOAuthSettings();
            settings.WorkspaceUrl = workspaceUrl;

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal($"The WorkspaceUrl property '{workspaceUrl}' is not a valid URL", e.Message);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public void ValidateWarehouseStartTimeoutTest(int timeout)
        {
            var settings = GetOAuthSettings();
            settings.WarehouseStartTimeoutSeconds = timeout;

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The WarehouseStartTimeoutSeconds property must be greater than 0", e.Message);
        }

        [Fact]
        public void ValidateReplicationBatchSizeTest()
        {
            var settings = GetOAuthSettings();
            settings.ReplicationBatchSize = 0;

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal("The ReplicationBatchSize property must be greater than 0", e.Message);
        }

        [Fact]
        public void ValidateDiscoveryScopeTest()
        {
            var settings = GetOAuthSettings();
            settings.DiscoveryScope = new List<string> {"main", "sales.crm", ""};

            settings.Validate();

            var scope = settings.GetDiscoveryScope();
            Assert.Equal(2, scope.Count);
            Assert.Equal("main", scope[0].Catalog);
            Assert.Null(scope[0].Schema);
            Assert.Equal("sales", scope[1].Catalog);
            Assert.Equal("crm", scope[1].Schema);
        }

        [Fact]
        public void ValidateNullDiscoveryScopeTest()
        {
            var settings = GetOAuthSettings();
            settings.DiscoveryScope = null;

            settings.Validate();

            Assert.Empty(settings.GetDiscoveryScope());
        }

        [Fact]
        public void ValidateInvalidDiscoveryScopeTest()
        {
            var settings = GetOAuthSettings();
            settings.DiscoveryScope = new List<string> {"main", "sales.crm.customers"};

            var e = Assert.Throws<Exception>(() => settings.Validate());

            Assert.Equal(
                "Discovery Scope entry 'sales.crm.customers' must be a catalog or catalog.schema, not a table.",
                e.Message);
        }

        [Fact]
        public void DeserializeDefaultsTest()
        {
            var json = JsonConvert.SerializeObject(new
            {
                WorkspaceUrl = "adb-1.2.azuredatabricks.net",
                WarehouseId = "abc",
                ClientId = "id",
                ClientSecret = "secret"
            });

            var settings = JsonConvert.DeserializeObject<Settings>(json);

            settings.Validate();
            Assert.Equal(Constants.AuthTypeOAuthM2M, settings.AuthType);
            Assert.Equal(Constants.DefaultWarehouseStartTimeoutSeconds, settings.WarehouseStartTimeoutSeconds);
            Assert.Equal(Constants.DefaultReplicationBatchSize, settings.ReplicationBatchSize);
            Assert.False(settings.DisableDiscovery);
            Assert.Empty(settings.GetDiscoveryScope());
        }
    }
}
