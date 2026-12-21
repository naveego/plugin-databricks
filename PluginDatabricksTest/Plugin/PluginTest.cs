using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using System.Net;
using System.Net.Http;
using Newtonsoft.Json;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.Helper;
using PluginDatabricksTest.TestHelpers;
using RichardSzalay.MockHttp;
using Xunit;

namespace PluginDatabricksTest.Plugin
{
    public class PluginTest
    {
        private static Settings GetSettings()
        {
            return TestData.PatSettings();
        }

        private static ConnectRequest GetConnectSettings(Settings settings = null)
        {
            return new ConnectRequest
            {
                SettingsJson = JsonConvert.SerializeObject(settings ?? GetSettings()),
                OauthConfiguration = new OAuthConfiguration(),
                OauthStateJson = ""
            };
        }

        private readonly MockHttpMessageHandler _mock = new MockHttpMessageHandler();
        private readonly FakeTime _time = new FakeTime();

        /// <summary>
        /// A healthy workspace: the warehouse is running and SELECT 1 succeeds
        /// </summary>
        private void MockHealthyWorkspace()
        {
            _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));
            _mock.When(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(new[] {("ok", "LONG")}, new[] {new[] {"1"}}));
        }

        private (Server, Channel, Publisher.PublisherClient) StartServer()
        {
            var factory = new ApiClientFactory(_mock, _time.Delay, _time.UtcNow);
            var server = new Server
            {
                Services = {Publisher.BindService(new PluginDatabricks.Plugin.Plugin(factory))},
                Ports = {new ServerPort("localhost", 0, ServerCredentials.Insecure)}
            };
            server.Start();

            var port = server.Ports.First().BoundPort;
            var channel = new Channel($"localhost:{port}", ChannelCredentials.Insecure);
            var client = new Publisher.PublisherClient(channel);

            return (server, channel, client);
        }

        [Fact]
        public async Task ConfigureTest()
        {
            // setup
            var (server, channel, client) = StartServer();
            var root = Path.Combine(Path.GetTempPath(), $"plugin-databricks-test-{Guid.NewGuid()}");

            var request = new ConfigureRequest
            {
                LogLevel = LogLevel.Info,
                LogDirectory = Path.Combine(root, "logs"),
                PermanentDirectory = Path.Combine(root, "perm"),
                TemporaryDirectory = Path.Combine(root, "temp")
            };

            try
            {
                // act
                var response = client.Configure(request);

                // assert
                Assert.IsType<ConfigureResponse>(response);
                Assert.True(Directory.Exists(request.LogDirectory));
                Assert.True(Directory.Exists(request.PermanentDirectory));
                Assert.True(Directory.Exists(request.TemporaryDirectory));
            }
            finally
            {
                // cleanup
                await channel.ShutdownAsync();
                await server.ShutdownAsync();
            }
        }

        [Fact]
        public async Task ConnectTest()
        {
            // setup
            MockHealthyWorkspace();
            var (server, channel, client) = StartServer();

            // act
            var response = client.Connect(GetConnectSettings());

            // assert
            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
            Assert.Equal("", response.OauthError);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task ConnectOAuthTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("oauth-tok"));
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl)
                .WithHeaders("Authorization", "Bearer oauth-tok")
                .Respond("application/json", TestData.Warehouse("RUNNING"));
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .WithHeaders("Authorization", "Bearer oauth-tok")
                .Respond("application/json", TestData.Succeeded(new[] {("ok", "LONG")}, new[] {new[] {"1"}}));
            var (server, channel, client) = StartServer();

            // act
            var response = client.Connect(GetConnectSettings(TestData.OAuthSettings()));

            // assert
            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
            _mock.VerifyNoOutstandingExpectation();

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task ConnectStartsStoppedWarehouseTest()
        {
            // setup
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("STOPPED"));
            _mock.Expect(HttpMethod.Post, $"{TestData.WarehouseUrl}/start").Respond("application/json", "{}");
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(new[] {("ok", "LONG")}, new[] {new[] {"1"}}));
            var (server, channel, client) = StartServer();

            // act
            var response = client.Connect(GetConnectSettings());

            // assert
            Assert.Equal("", response.ConnectionError);
            _mock.VerifyNoOutstandingExpectation();

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task ConnectInvalidTokenTest()
        {
            // setup
            _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond(HttpStatusCode.Forbidden, "application/json",
                "{\"error_code\":403,\"message\":\"Invalid access token. [ReqId: x]\"}");
            var (server, channel, client) = StartServer();

            // act
            var response = client.Connect(GetConnectSettings());

            // assert
            Assert.Equal("", response.SettingsError);
            Assert.Equal(
                "Could not connect to Databricks using Personal Access Token: Databricks GET /api/2.0/sql/warehouses/wh1 failed with HTTP 403: Invalid access token. [ReqId: x]",
                response.ConnectionError);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task ConnectInvalidOAuthClientTest()
        {
            // setup
            _mock.When(HttpMethod.Post, TestData.TokenUrl).Respond(HttpStatusCode.Unauthorized, "application/json",
                "{\"error\":\"invalid_client\",\"error_description\":\"Client authentication failed\"}");
            var (server, channel, client) = StartServer();

            // act
            var response = client.Connect(GetConnectSettings(TestData.OAuthSettings()));

            // assert
            Assert.StartsWith(
                "Could not connect to Databricks using OAuth M2M: Could not get an OAuth access token for client ID client-id (HTTP 401): Client authentication failed.",
                response.ConnectionError);
            Assert.DoesNotContain(TestData.ClientSecret, response.ConnectionError);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task ConnectTestQueryFailsTest()
        {
            // setup
            _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));
            _mock.When(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json",
                TestData.Failed("PERMISSION_DENIED", "User does not have CAN USE on warehouse."));
            var (server, channel, client) = StartServer();

            // act
            var response = client.Connect(GetConnectSettings());

            // assert
            Assert.Equal(
                "Could not connect to Databricks using Personal Access Token: User does not have CAN USE on warehouse.",
                response.ConnectionError);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task ConnectInvalidSettingsTest()
        {
            // setup
            var (server, channel, client) = StartServer();
            var settings = GetSettings();
            settings.AccessToken = "";

            // act
            var response = client.Connect(GetConnectSettings(settings));

            // assert
            Assert.Equal("The AccessToken property must be set when AuthType is Personal Access Token",
                response.SettingsError);
            Assert.Equal("", response.ConnectionError);
            Assert.Equal("", response.OauthError);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Theory]
        [InlineData("")]
        [InlineData("not json")]
        public async Task ConnectUnreadableSettingsTest(string settingsJson)
        {
            // setup
            var (server, channel, client) = StartServer();

            // act
            var response = client.Connect(new ConnectRequest {SettingsJson = settingsJson});

            // assert
            Assert.NotEqual("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task ConnectSessionTest()
        {
            // setup
            MockHealthyWorkspace();
            var (server, channel, client) = StartServer();
            var responses = new List<ConnectResponse>();

            // act
            using (var call = client.ConnectSession(GetConnectSettings()))
            {
                while (await call.ResponseStream.MoveNext())
                {
                    responses.Add(call.ResponseStream.Current);
                    client.Disconnect(new DisconnectRequest());
                }
            }

            // assert
            Assert.Single(responses);
            Assert.Equal("", responses[0].SettingsError);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }

        [Fact]
        public async Task DisconnectWithoutSessionTest()
        {
            // setup
            var (server, channel, client) = StartServer();

            // act
            var response = client.Disconnect(new DisconnectRequest());

            // assert
            Assert.IsType<DisconnectResponse>(response);

            // cleanup
            await channel.ShutdownAsync();
            await server.ShutdownAsync();
        }
    }
}
