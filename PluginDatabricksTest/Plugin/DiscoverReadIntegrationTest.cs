using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using PluginDatabricks.Helper;
using PluginDatabricksTest.TestHelpers;
using Xunit;

namespace PluginDatabricksTest.Plugin
{
    /// <summary>
    /// Discovery and read against a real workspace, through the gRPC service. Reads only the
    /// samples catalog. See IntegrationSettings for the environment variables.
    /// </summary>
    public class DiscoverReadIntegrationTest : IAsyncLifetime
    {
        private Server _server;
        private Channel _channel;
        private Publisher.PublisherClient _client;

        public Task InitializeAsync()
        {
            _server = new Server
            {
                Services = {Publisher.BindService(new PluginDatabricks.Plugin.Plugin())},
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

        private void Connect(Settings settings)
        {
            var response = _client.Connect(new ConnectRequest {SettingsJson = JsonConvert.SerializeObject(settings)});
            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
        }

        private static Settings PatSettings(params string[] scope)
        {
            var settings = IntegrationSettings.PatSettings();
            settings.DiscoveryScope = scope.ToList();
            return settings;
        }

        private Schema Refresh(Schema schema, uint sampleSize = 5)
        {
            var response = _client.DiscoverSchemas(new DiscoverSchemasRequest
            {
                Mode = DiscoverSchemasRequest.Types.Mode.Refresh,
                ToRefresh = {schema},
                SampleSize = sampleSize
            });
            return response.Schemas.Single();
        }

        private async Task<List<Dictionary<string, object>>> ReadAsync(Schema schema, uint limit = 0)
        {
            var records = new List<Dictionary<string, object>>();
            using var call = _client.ReadStream(new ReadRequest {Schema = schema, Limit = limit, JobId = "test"});
            while (await call.ResponseStream.MoveNext())
            {
                records.Add(JsonConvert.DeserializeObject<Dictionary<string, object>>(call.ResponseStream.Current.DataJson));
            }

            return records;
        }

        [PatFact]
        public void DiscoverAllScopedTest()
        {
            Connect(PatSettings("samples.tpch"));

            var response = _client.DiscoverSchemas(new DiscoverSchemasRequest
                {Mode = DiscoverSchemasRequest.Types.Mode.All, SampleSize = 5});

            Assert.Equal(
                new[] {"customer", "lineitem", "nation", "orders", "part", "partsupp", "region", "supplier"}
                    .Select(t => $"`samples`.`tpch`.`{t}`"),
                response.Schemas.Select(s => s.Id));
            Assert.All(response.Schemas, s =>
            {
                Assert.NotEmpty(s.Properties);
                Assert.Empty(s.Errors);
                Assert.Empty(s.Sample);
                Assert.Equal(Count.Types.Kind.Unavailable, s.Count.Kind);
                Assert.Equal(Schema.Types.DataFlowDirection.Read, s.DataFlowDirection);
            });

            var nation = response.Schemas.Single(s => s.Name == "samples.tpch.nation");
            Assert.Equal(new[] {"n_nationkey", "n_name", "n_regionkey", "n_comment"}, nation.Properties.Select(p => p.Name));
            var key = nation.Properties[0];
            Assert.Equal("`n_nationkey`", key.Id);
            Assert.Equal(PropertyType.Integer, key.Type);
            Assert.Equal("bigint", key.TypeAtSource);
            Assert.True(key.IsNullable);
        }

        [PatFact]
        public void DiscoverAllUnscopedTest()
        {
            Connect(PatSettings());

            var response = _client.DiscoverSchemas(new DiscoverSchemasRequest
                {Mode = DiscoverSchemasRequest.Types.Mode.All});

            Assert.Contains(response.Schemas, s => s.Id == "`samples`.`nyctaxi`.`trips`");
            Assert.DoesNotContain(response.Schemas, s => s.Id.StartsWith("`system`."));
            Assert.DoesNotContain(response.Schemas, s => s.Id.Contains("`information_schema`"));
            Assert.All(response.Schemas, s => Assert.True(s.Properties.Count > 0 || s.Errors.Count > 0, s.Id));
        }

        [OAuthFact]
        public void DiscoverAllOAuthTest()
        {
            var settings = IntegrationSettings.OAuthSettings();
            settings.DiscoveryScope = new List<string> {"samples.bakehouse"};
            Connect(settings);

            var response = _client.DiscoverSchemas(new DiscoverSchemasRequest
                {Mode = DiscoverSchemasRequest.Types.Mode.All});

            Assert.NotEmpty(response.Schemas);
            Assert.All(response.Schemas, s => Assert.NotEmpty(s.Properties));
        }

        [PatFact]
        public void RefreshTableTest()
        {
            Connect(PatSettings());

            var schema = Refresh(new Schema {Id = "`samples`.`tpch`.`nation`", Name = "samples.tpch.nation"});

            Assert.Empty(schema.Errors);
            Assert.Equal(4, schema.Properties.Count);
            Assert.Equal(5, schema.Sample.Count);
            Assert.Equal(Count.Types.Kind.Exact, schema.Count.Kind);
            Assert.Equal(25, schema.Count.Value);

            var record = JsonConvert.DeserializeObject<Dictionary<string, object>>(schema.Sample[0].DataJson);
            Assert.Equal(new[] {"`n_nationkey`", "`n_name`", "`n_regionkey`", "`n_comment`"}, record.Keys);
        }

        [PatFact]
        public void RefreshMissingTableTest()
        {
            Connect(PatSettings());

            var schema = Refresh(new Schema {Id = "`samples`.`tpch`.`no_such_table`", Name = "x"});

            Assert.Equal("Table samples.tpch.no_such_table was not found, or the credentials cannot access it.",
                schema.Errors.Single());
            Assert.Equal(Count.Types.Kind.Unavailable, schema.Count.Kind);
        }

        [PatFact]
        public void RefreshQueryTest()
        {
            Connect(PatSettings());

            var schema = Refresh(new Schema
            {
                Id = "custom",
                Name = "custom",
                Query = "SELECT n_nationkey, n_name, n_nationkey, CAST(n_regionkey AS DECIMAL(10,2)) AS r FROM samples.tpch.nation ;"
            }, 3);

            Assert.Empty(schema.Errors);
            Assert.Equal(new[] {"n_nationkey", "n_name", "n_nationkey_1", "r"}, schema.Properties.Select(p => p.Name));
            Assert.Equal(new[] {PropertyType.Integer, PropertyType.String, PropertyType.Integer, PropertyType.Decimal},
                schema.Properties.Select(p => p.Type));
            Assert.Equal("decimal(10,2)", schema.Properties[3].TypeAtSource);
            Assert.Equal(3, schema.Sample.Count);
            Assert.Equal(25, schema.Count.Value);
        }

        [PatFact]
        public void RefreshUnwrappableQueryTest()
        {
            Connect(PatSettings());

            var schema = Refresh(new Schema {Id = "tables", Name = "tables", Query = "SHOW TABLES IN samples.tpch"}, 3);

            Assert.Empty(schema.Errors);
            Assert.Contains(schema.Properties, p => p.Name == "tableName");
            Assert.Equal(3, schema.Sample.Count);
        }

        [PatFact]
        public async Task ReadTableTest()
        {
            Connect(PatSettings());
            var schema = Refresh(new Schema {Id = "`samples`.`tpch`.`nation`", Name = "samples.tpch.nation"});

            var records = await ReadAsync(schema);

            Assert.Equal(25, records.Count);
            var algeria = records.Single(r => (long) r["`n_nationkey`"] == 0);
            Assert.Equal("ALGERIA", algeria["`n_name`"]);
        }

        [PatFact]
        public async Task ReadLimitTest()
        {
            Connect(PatSettings());
            var schema = Refresh(new Schema {Id = "`samples`.`tpch`.`orders`", Name = "samples.tpch.orders"}, 0);

            var records = await ReadAsync(schema, 1000);

            Assert.Equal(1000, records.Count);
            Assert.All(records, r => Assert.IsType<string>(r["`o_totalprice`"]));
        }

        [PatFact]
        public async Task ReadLargeTableTest()
        {
            // more rows than an INLINE read allows, so they stream from external links
            Connect(PatSettings());
            var schema = Refresh(new Schema {Id = "`samples`.`tpch`.`supplier`", Name = "samples.tpch.supplier"}, 0);
            Assert.Equal(Count.Types.Kind.Exact, schema.Count.Kind);
            Assert.True(schema.Count.Value > PluginDatabricks.API.Read.Read.MaxInlineRows);

            var records = await ReadAsync(schema);

            Assert.Equal(schema.Count.Value, records.Count);
            Assert.Equal(schema.Count.Value, records.Select(r => (long) r["`s_suppkey`"]).Distinct().Count());
        }

        [PatFact]
        public async Task ReadQueryTest()
        {
            Connect(PatSettings());
            var schema = Refresh(new Schema
            {
                Id = "custom", Name = "custom",
                Query = "SELECT r_regionkey, r_name FROM samples.tpch.region ORDER BY r_regionkey"
            });

            var records = await ReadAsync(schema);

            Assert.Equal(new[] {"AFRICA", "AMERICA", "ASIA", "EUROPE", "MIDDLE EAST"}, records.Select(r => r["`r_name`"]));
        }

        [PatFact]
        public void RelatedEntitiesTest()
        {
            // samples declares no constraints, so this checks the query runs and returns nothing
            Connect(PatSettings());

            var response = _client.DiscoverRelatedEntities(new DiscoverRelatedEntitiesRequest
            {
                ToRelate = {new Schema {Id = "`samples`.`tpch`.`orders`", Name = "samples.tpch.orders"}}
            });

            Assert.Empty(response.RelatedEntities);
        }
    }
}
