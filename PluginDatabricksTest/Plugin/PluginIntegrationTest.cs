using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using PluginDatabricks.API.Factory;
using PluginDatabricks.DataContracts;
using PluginDatabricks.Helper;
using PluginDatabricksTest.TestHelpers;
using Xunit;

namespace PluginDatabricksTest.Plugin
{
    /// <summary>
    /// Tests against a real workspace. They only read the built-in samples catalog.
    /// See IntegrationSettings for the environment variables.
    /// </summary>
    public class PluginIntegrationTest
    {
        private static async Task<ConnectResponse> ConnectAsync(Settings settings)
        {
            var server = new Server
            {
                Services = {Publisher.BindService(new PluginDatabricks.Plugin.Plugin())},
                Ports = {new ServerPort("localhost", 0, ServerCredentials.Insecure)}
            };
            server.Start();
            var channel = new Channel($"localhost:{server.Ports.First().BoundPort}", ChannelCredentials.Insecure);

            try
            {
                return new Publisher.PublisherClient(channel).Connect(new ConnectRequest
                {
                    SettingsJson = JsonConvert.SerializeObject(settings)
                });
            }
            finally
            {
                await channel.ShutdownAsync();
                await server.ShutdownAsync();
            }
        }

        private static IApiClient PatClient()
        {
            return new ApiClientFactory().CreateApiClient(IntegrationSettings.PatSettings());
        }

        [PatFact]
        public async Task ConnectPatTest()
        {
            var response = await ConnectAsync(IntegrationSettings.PatSettings());

            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
        }

        [OAuthFact]
        public async Task ConnectOAuthTest()
        {
            var response = await ConnectAsync(IntegrationSettings.OAuthSettings());

            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
        }

        [OAuthFact]
        public async Task OAuthReadSamplesTest()
        {
            var client = new ApiClientFactory().CreateApiClient(IntegrationSettings.OAuthSettings());

            var result = await client.ExecuteStatementAsync("SELECT n_name FROM samples.tpch.nation ORDER BY n_nationkey");
            var rows = await result.ReadRowsAsync().ToListAsync();

            Assert.Equal(25, rows.Count);
            Assert.Equal("ALGERIA", rows[0][0]);
        }

        [PatFact]
        public async Task ConnectInvalidTokenTest()
        {
            var settings = IntegrationSettings.PatSettings();
            settings.AccessToken = "dapi-not-a-real-token";

            var response = await ConnectAsync(settings);

            Assert.Contains("Invalid access token", response.ConnectionError);
        }

        [PatFact]
        public async Task WarehouseTest()
        {
            var warehouse = await PatClient().EnsureWarehouseRunningAsync();

            Assert.Equal(IntegrationSettings.WarehouseId, warehouse.Id);
            Assert.Equal(Warehouse.StateRunning, warehouse.State);
        }

        [PatFact]
        public async Task TypesTest()
        {
            var result = await PatClient().ExecuteStatementAsync(
                "SELECT true AS b, CAST(1 AS TINYINT) AS ti, 9223372036854775807 AS bi, CAST(2.25 AS DOUBLE) AS d, " +
                "CAST(123.4500 AS DECIMAL(10,4)) AS dec, DATE'2024-02-29' AS dt, X'0102FF' AS bin, " +
                "array(1,2) AS arr, CAST(NULL AS STRING) AS n, :p AS p",
                new[] {new StatementParameter("p", "42", "INT")});
            var row = (await result.ReadRowsAsync().ToListAsync()).Single();

            Assert.Equal(new[] {"BOOLEAN", "BYTE", "LONG", "DOUBLE", "DECIMAL", "DATE", "BINARY", "ARRAY", "STRING", "INT"},
                result.Columns.Select(c => c.TypeName));
            Assert.Equal(new object[] {true, 1L, long.MaxValue, 2.25, "123.4500", "2024-02-29", "AQL/", "[\"1\",\"2\"]", null, 42L},
                row);
        }

        [PatFact]
        public async Task InlineChunksTest()
        {
            // about 90k rows per inline chunk, so this spans several chunks
            var result = await PatClient().ExecuteStatementAsync("SELECT o_orderkey FROM samples.tpch.orders", null,
                new StatementOptions {RowLimit = 200000});
            var count = await result.ReadRowsAsync().CountAsync();

            Assert.Equal(200000, count);
            Assert.True(result.Truncated);
        }

        [PatFact]
        public async Task ExternalLinksTest()
        {
            var result = await PatClient().ExecuteStatementAsync(
                "SELECT o_orderkey, o_comment FROM samples.tpch.orders", null,
                new StatementOptions {Disposition = Disposition.ExternalLinks, RowLimit = 200000});

            var count = 0;
            await foreach (var row in result.ReadRowsAsync())
            {
                Assert.IsType<long>(row[0]);
                Assert.IsType<string>(row[1]);
                count++;
            }

            Assert.Equal(200000, count);
        }

        [PatFact]
        public async Task FailedStatementTest()
        {
            var e = await Assert.ThrowsAsync<DatabricksStatementException>(() =>
                PatClient().ExecuteStatementAsync("SELECT * FROM samples.does_not_exist.missing"));

            Assert.Contains("TABLE_OR_VIEW_NOT_FOUND", e.Message);
            Assert.Equal("42P01", e.SqlState);
            Assert.Equal("FAILED", e.State);
        }
    }
}
