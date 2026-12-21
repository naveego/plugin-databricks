using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using PluginDatabricks.API.Factory;
using PluginDatabricks.Helper;
using PluginDatabricksTest.TestHelpers;
using Xunit;
using Record = Aunalytics.Sdk.Plugins.Record;

namespace PluginDatabricksTest.Plugin
{
    /// <summary>
    /// Discovery and read through the gRPC service, with a fake Databricks client
    /// </summary>
    public class PluginDiscoverReadTest : IAsyncLifetime
    {
        private static readonly (string, string)[] MetadataColumns =
        {
            ("table_catalog", "STRING"), ("table_schema", "STRING"), ("table_name", "STRING"),
            ("table_comment", "STRING"), ("column_name", "STRING"), ("data_type", "STRING"),
            ("full_data_type", "STRING"), ("is_nullable", "STRING"), ("column_comment", "STRING"),
            ("is_key", "INT")
        };

        private readonly FakeApiClient _fake = new FakeApiClient();
        private Server _server;
        private Channel _channel;
        private Publisher.PublisherClient _client;

        public Task InitializeAsync()
        {
            _server = new Server
            {
                Services = {Publisher.BindService(new PluginDatabricks.Plugin.Plugin(_fake))},
                Ports = {new ServerPort("localhost", 0, ServerCredentials.Insecure)}
            };
            _server.Start();
            _channel = new Channel($"localhost:{_server.Ports.First().BoundPort}", ChannelCredentials.Insecure);
            _client = new Publisher.PublisherClient(_channel);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            await _channel.ShutdownAsync();
            await _server.ShutdownAsync();
        }

        private void Connect(Settings settings = null)
        {
            var response = _client.Connect(new ConnectRequest
                {SettingsJson = JsonConvert.SerializeObject(settings ?? TestData.PatSettings())});
            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
        }

        private async Task<List<Record>> ReadAsync(Schema schema, uint limit = 0)
        {
            var records = new List<Record>();
            using var call = _client.ReadStream(new ReadRequest {Schema = schema, Limit = limit, JobId = "job1"});
            while (await call.ResponseStream.MoveNext())
            {
                records.Add(call.ResponseStream.Current);
            }

            return records;
        }

        [Fact]
        public void DiscoverBeforeConnectTest()
        {
            var e = Assert.Throws<RpcException>(() =>
                _client.DiscoverSchemas(new DiscoverSchemasRequest {Mode = DiscoverSchemasRequest.Types.Mode.All}));

            Assert.Equal(StatusCode.FailedPrecondition, e.StatusCode);
            Assert.Equal("The plugin is not connected. Call Connect first.", e.Status.Detail);
        }

        [Fact]
        public async Task ReadBeforeConnectTest()
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => ReadAsync(new Schema {Id = "`a`.`b`.`c`"}));

            Assert.Equal(StatusCode.FailedPrecondition, e.StatusCode);
        }

        [Fact]
        public void DiscoverAllTest()
        {
            _fake.On("information_schema.tables", MetadataColumns,
                new object[] {"main", "crm", "customers", null, "id", "LONG", "bigint", "NO", null, 1L},
                new object[] {"main", "crm", "orders", null, "id", "LONG", "bigint", "NO", null, 0L});
            var settings = TestData.PatSettings();
            settings.DiscoveryScope = new List<string> {"main"};
            Connect(settings);

            var response = _client.DiscoverSchemas(new DiscoverSchemasRequest
                {Mode = DiscoverSchemasRequest.Types.Mode.All, SampleSize = 5});

            Assert.Equal(new[] {"`main`.`crm`.`customers`", "`main`.`crm`.`orders`"}, response.Schemas.Select(s => s.Id));
            Assert.True(response.Schemas[0].Properties[0].IsKey);
        }

        [Fact]
        public void DisableDiscoveryTest()
        {
            var settings = TestData.PatSettings();
            settings.DisableDiscovery = true;
            Connect(settings);

            var response = _client.DiscoverSchemas(new DiscoverSchemasRequest {Mode = DiscoverSchemasRequest.Types.Mode.All});

            Assert.Empty(response.Schemas);
            Assert.Empty(_fake.Calls);
        }

        [Fact]
        public void DisableDiscoveryStillRefreshesTest()
        {
            _fake.On("information_schema.tables", MetadataColumns,
                    new object[] {"main", "crm", "customers", null, "id", "LONG", "bigint", "NO", null, 0L})
                .On("COUNT(*)", new[] {("c", "LONG")}, new object[] {1L});
            var settings = TestData.PatSettings();
            settings.DisableDiscovery = true;
            Connect(settings);

            var response = _client.DiscoverSchemas(new DiscoverSchemasRequest
            {
                Mode = DiscoverSchemasRequest.Types.Mode.Refresh,
                ToRefresh = {new Schema {Id = "`main`.`crm`.`customers`", Name = "customers"}}
            });

            Assert.Single(response.Schemas.Single().Properties);
        }

        [Fact]
        public async Task ReadStreamTest()
        {
            _fake.On("SELECT * FROM `main`.`crm`.`customers`", new[] {("id", "LONG"), ("name", "STRING")},
                new object[] {1L, "Ann"}, new object[] {2L, "Bo"}, new object[] {3L, "Cy"});
            Connect();
            var schema = new Schema
            {
                Id = "`main`.`crm`.`customers`",
                Properties =
                {
                    new Property {Id = "`id`", Name = "id", Type = PropertyType.Integer},
                    new Property {Id = "`name`", Name = "name", Type = PropertyType.String}
                }
            };

            var records = await ReadAsync(schema);

            Assert.Equal(3, records.Count);
            Assert.Equal("{\"`id`\":1,\"`name`\":\"Ann\"}", records[0].DataJson);
            Assert.Equal(Disposition.ExternalLinks, _fake.Calls.Single().Options.Disposition);
        }

        [Fact]
        public async Task ReadStreamLimitTest()
        {
            // the fake ignores the row limit, so the plugin's own limit check is tested too
            _fake.On("SELECT", new[] {("id", "LONG")},
                new object[] {1L}, new object[] {2L}, new object[] {3L}, new object[] {4L});
            Connect();
            var schema = new Schema
            {
                Id = "`main`.`crm`.`customers`",
                Properties = {new Property {Id = "`id`", Name = "id", Type = PropertyType.Integer}}
            };

            var records = await ReadAsync(schema, 2);

            Assert.Equal(2, records.Count);
            var call = _fake.Calls.Single();
            Assert.Equal("SELECT * FROM `main`.`crm`.`customers` LIMIT 2", call.Sql);
            Assert.Equal(2, call.Options.RowLimit);
        }

        [Fact]
        public async Task ReadStreamFailureTest()
        {
            _fake.Throw("SELECT", new DatabricksStatementException("[TABLE_OR_VIEW_NOT_FOUND] gone", "x", "FAILED", "BAD_REQUEST", "42P01"));
            Connect();

            var e = await Assert.ThrowsAsync<RpcException>(() => ReadAsync(new Schema {Id = "`main`.`crm`.`gone`"}));

            Assert.Equal("[TABLE_OR_VIEW_NOT_FOUND] gone", e.Status.Detail);
        }

        [Fact]
        public void DiscoverRelatedEntitiesTest()
        {
            _fake.On("referential_constraints", new[]
                {
                    ("direction", "STRING"), ("constraint_catalog", "STRING"), ("constraint_schema", "STRING"),
                    ("constraint_name", "STRING"), ("source_column", "STRING"), ("foreign_catalog", "STRING"),
                    ("foreign_schema", "STRING"), ("foreign_table", "STRING"), ("foreign_column", "STRING"),
                    ("position", "INT")
                },
                new object[] {"OUT", "main", "crm", "fk", "customer_id", "main", "crm", "customers", "id", 1L});
            Connect();

            var response = _client.DiscoverRelatedEntities(new DiscoverRelatedEntitiesRequest
                {ToRelate = {new Schema {Id = "`main`.`crm`.`orders`", Name = "orders"}}});

            var entity = response.RelatedEntities.Single();
            Assert.Equal("`main`.`crm`.`customers`", entity.ForeignResource);
        }
    }
}
