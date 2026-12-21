using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.DataContracts;
using PluginDatabricksTest.TestHelpers;
using Xunit;
using Record = Aunalytics.Sdk.Plugins.Record;

namespace PluginDatabricksTest.Plugin
{
    /// <summary>
    /// Replication form, PrepareWrite and WriteStream through the gRPC service, with a fake Databricks client
    /// </summary>
    public class PluginWriteTest : IAsyncLifetime
    {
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

        private void Connect()
        {
            var response = _client.Connect(new ConnectRequest {SettingsJson = JsonConvert.SerializeObject(TestData.PatSettings())});
            Assert.Equal("", response.ConnectionError);
        }

        private static Schema Shape()
        {
            return new Schema
            {
                Id = "shape1", Name = "Customers",
                Properties = {new Property {Id = "id", Name = "id", Type = PropertyType.Integer}}
            };
        }

        private static PrepareWriteRequest ReplicationRequest()
        {
            return new PrepareWriteRequest
            {
                Schema = Shape(),
                CommitSlaSeconds = 30,
                Replication = new ReplicationWriteRequest
                {
                    SettingsJson = JsonConvert.SerializeObject(new ConfigureReplicationFormData
                        {CatalogName = "main", SchemaName = "repl", GoldenTableName = "golden", VersionTableName = "versions"})
                },
                DataVersions = new DataVersions {JobId = "job1", JobDataVersion = 1, ShapeId = "shape1", ShapeDataVersion = 1}
            };
        }

        private async Task<List<RecordAck>> WriteAsync(params Record[] records)
        {
            var acks = new List<RecordAck>();
            using var call = _client.WriteStream();
            var reader = Task.Run(async () =>
            {
                while (await call.ResponseStream.MoveNext())
                {
                    acks.Add(call.ResponseStream.Current);
                }
            });

            foreach (var record in records)
            {
                await call.RequestStream.WriteAsync(record);
            }

            await call.RequestStream.CompleteAsync();
            await reader;
            return acks;
        }

        [Fact]
        public void ConfigureReplicationEmptyFormTest()
        {
            var response = _client.ConfigureReplication(new ConfigureReplicationRequest
                {Form = new ConfigurationFormRequest(), Schema = Shape()});

            Assert.Empty(response.Form.Errors);
            Assert.Contains("GoldenTableName", JObject.Parse(response.Form.SchemaJson)["properties"].ToString());
            Assert.Contains("ui:order", response.Form.UiJson);
        }

        [Fact]
        public void ConfigureReplicationValidatesTest()
        {
            var response = _client.ConfigureReplication(new ConfigureReplicationRequest
            {
                Schema = Shape(),
                Form = new ConfigurationFormRequest
                {
                    DataJson = JsonConvert.SerializeObject(new ConfigureReplicationFormData
                        {CatalogName = "main", SchemaName = "repl", GoldenTableName = "t", VersionTableName = "t"}),
                    StateJson = "{\"s\":1}"
                }
            });

            Assert.Equal("The Golden Record and Version Record tables must have different names.", response.Form.Errors.Single());
            Assert.Equal("{\"s\":1}", response.Form.StateJson);
        }

        [Fact]
        public void PrepareWriteBeforeConnectTest()
        {
            var e = Assert.Throws<RpcException>(() => _client.PrepareWrite(ReplicationRequest()));

            Assert.Equal(StatusCode.FailedPrecondition, e.StatusCode);
        }

        [Fact]
        public async Task WriteBeforePrepareTest()
        {
            Connect();

            var e = await Assert.ThrowsAsync<RpcException>(() => WriteAsync(new Record {CorrelationId = "c1"}));

            Assert.Equal(StatusCode.FailedPrecondition, e.StatusCode);
            Assert.Equal("The write is not prepared. Call PrepareWrite first.", e.Status.Detail);
        }

        [Fact]
        public void PrepareWriteFailureTest()
        {
            _fake.Throw("CREATE SCHEMA", new PluginDatabricks.API.Factory.DatabricksStatementException(
                "PERMISSION_DENIED: no CREATE SCHEMA on Catalog 'main'", "x", "FAILED", "PERMISSION_DENIED", null));
            Connect();

            var e = Assert.Throws<RpcException>(() => _client.PrepareWrite(ReplicationRequest()));

            Assert.Equal("PERMISSION_DENIED: no CREATE SCHEMA on Catalog 'main'", e.Status.Detail);
        }

        [Fact]
        public async Task ReplicationTest()
        {
            _fake.On(sql => sql.StartsWith("SELECT `Request`"), new[] {("Request", "STRING")})
                .On(sql => sql.Contains("LIMIT 0"), new[] {("id", "BIGINT")})
                .On(sql => true, new (string, string)[0]);
            Connect();
            _client.PrepareWrite(ReplicationRequest());

            var acks = await WriteAsync(
                new Record {RecordId = "r1", CorrelationId = "c1", DataJson = "{\"id\":1}"},
                new Record {RecordId = "r2", CorrelationId = "c2", DataJson = "{\"id\":2}"});

            Assert.Equal(new[] {"c1", "c2"}, acks.Select(a => a.CorrelationId));
            Assert.All(acks, a => Assert.Equal("", a.Error));
            Assert.Contains(_fake.Calls, c => c.Sql.StartsWith("MERGE INTO `main`.`repl`.`golden`"));
        }

        private const string ProcedureId = "`workspace`.`augr_test`.`upsert_customer`";

        private ConfigureWriteResponse ConfigureWrite(string dataJson = "")
        {
            return _client.ConfigureWrite(new ConfigureWriteRequest
            {
                Form = new ConfigurationFormRequest {DataJson = dataJson, StateJson = "{\"s\":1}"}
            });
        }

        [Fact]
        public void ConfigureWriteBeforeConnectTest()
        {
            var e = Assert.Throws<RpcException>(() => ConfigureWrite());

            Assert.Equal(StatusCode.FailedPrecondition, e.StatusCode);
        }

        [Fact]
        public void ConfigureWriteListsProceduresTest()
        {
            _fake.WithUpsertCustomer();
            Connect();

            var response = ConfigureWrite();

            Assert.Empty(response.Form.Errors);
            Assert.Null(response.Schema);
            var property = JObject.Parse(response.Form.SchemaJson)["properties"]["StoredProcedure"];
            Assert.Equal(new[] {ProcedureId}, property["enum"].Select(t => (string) t));
            Assert.Equal("{\"ui:order\":[\"StoredProcedure\"]}", response.Form.UiJson);
            Assert.Equal("{\"s\":1}", response.Form.StateJson);
        }

        [Fact]
        public void ConfigureWriteSchemaTest()
        {
            _fake.WithUpsertCustomer();
            Connect();

            var response = ConfigureWrite(JsonConvert.SerializeObject(new ConfigureWriteFormData {StoredProcedure = ProcedureId}));

            Assert.Empty(response.Form.Errors);
            Assert.Equal(ProcedureId, response.Schema.Id);
            Assert.Equal(ProcedureId, response.Schema.Query);
            Assert.Equal(Schema.Types.DataFlowDirection.Write, response.Schema.DataFlowDirection);
            Assert.Equal(6, response.Schema.Properties.Count);
            Assert.Equal("bigint", response.Schema.Properties[0].TypeAtSource);
            Assert.Contains("upsert_customer", response.Form.DataJson);
        }

        [Fact]
        public void ConfigureWriteUnknownProcedureTest()
        {
            _fake.WithUpsertCustomer();
            Connect();

            var response = ConfigureWrite("{\"StoredProcedure\":\"`a`.`b`.`c`\"}");

            Assert.Null(response.Schema);
            Assert.Equal("The stored procedure `a`.`b`.`c` was not found in the Discovery Scope, or the credentials cannot see it.",
                response.Form.Errors.Single());
        }

        [Fact]
        public void ConfigureWriteOutParameterTest()
        {
            _fake.On("current_version()", StoredProcedureData.VersionColumns, new object[] {StoredProcedureData.SqlWarehouseVersion})
                .On("information_schema.routines", StoredProcedureData.RoutineColumns, StoredProcedureData.Routine())
                .On("information_schema.parameters", StoredProcedureData.ParameterColumns,
                    StoredProcedureData.Parameter(0, "x", "INT", "int"),
                    StoredProcedureData.Parameter(1, "area", "INT", "int", "OUT"));
            Connect();

            var response = ConfigureWrite(JsonConvert.SerializeObject(new ConfigureWriteFormData {StoredProcedure = ProcedureId}));

            Assert.Null(response.Schema);
            Assert.Contains("is an OUT parameter", response.Form.Errors.Single());
        }

        [Fact]
        public void ConfigureWriteUnsupportedTest()
        {
            _fake.WithUpsertCustomer("{\"dbr_version\":\"15.4.x-scala2.12\",\"dbsql_version\":null}");
            Connect();

            var response = ConfigureWrite();

            // the version problem is a form error, not a failed call
            Assert.Null(response.Schema);
            Assert.Equal(
                "Writing needs stored procedures, which need Databricks Runtime 17.0 or later or Databricks SQL. The warehouse reports Databricks Runtime 15.4.x-scala2.12.",
                response.Form.Errors.Single());
            Assert.Empty(JObject.Parse(response.Form.SchemaJson)["properties"]["StoredProcedure"]["enum"]);
        }

        [Fact]
        public void PrepareStoredProcedureNotFoundTest()
        {
            _fake.On("information_schema.routines", StoredProcedureData.RoutineColumns);
            Connect();

            var e = Assert.Throws<RpcException>(() => _client.PrepareWrite(new PrepareWriteRequest
            {
                Schema = new Schema {Id = ProcedureId, Query = ProcedureId}, DataVersions = new DataVersions {JobId = "job1"}
            }));

            Assert.StartsWith("The stored procedure workspace.augr_test.upsert_customer was not found.", e.Status.Detail);
        }

        [Fact]
        public async Task StoredProcedureWriteTest()
        {
            _fake.WithUpsertCustomer()
                .Throw(c => c.Sql.StartsWith("CALL") && c.HasValue("oops"),
                    new PluginDatabricks.API.Factory.DatabricksStatementException(
                        "[CAST_INVALID_INPUT] The value 'oops' cannot be cast to \"DECIMAL(18,2)\"", "s", "FAILED", "22018", null))
                .On(sql => sql.StartsWith("CALL"), new (string, string)[0]);
            Connect();
            var configured = ConfigureWrite(JsonConvert.SerializeObject(new ConfigureWriteFormData {StoredProcedure = ProcedureId}));
            _client.PrepareWrite(new PrepareWriteRequest
            {
                Schema = configured.Schema, CommitSlaSeconds = 30, DataVersions = new DataVersions {JobId = "job1"}
            });

            static Record Customer(string correlationId, long id, string balance)
            {
                return new Record
                {
                    RecordId = $"r{id}", CorrelationId = correlationId,
                    DataJson = JsonConvert.SerializeObject(new Dictionary<string, object>
                    {
                        {"p_customer_id", id}, {"p_name", "n"}, {"p_balance", balance}, {"p_active", true},
                        {"p_signup_date", "2026-01-15"}, {"p_updated_at", "2026-12-18T10:00:00Z"}
                    })
                };
            }

            var acks = await WriteAsync(Customer("c1", 1, "1.5"), Customer("c2", 2, "oops"), Customer("c3", 3, "3"),
                new Record {RecordId = "r4", CorrelationId = "c4", DataJson = "{\"p_customer_id\":4}"});

            Assert.Equal(new[] {"c1", "c2", "c3", "c4"}, acks.Select(a => a.CorrelationId));
            Assert.Equal("", acks[0].Error);
            Assert.Equal("[CAST_INVALID_INPUT] The value 'oops' cannot be cast to \"DECIMAL(18,2)\"", acks[1].Error);
            Assert.Equal("", acks[2].Error);
            Assert.StartsWith("The stored procedure workspace.augr_test.upsert_customer requires p_name,", acks[3].Error);

            var calls = _fake.Calls.Where(c => c.Sql.StartsWith("CALL")).ToList();
            Assert.Equal(3, calls.Count);
            Assert.Equal(new[] {"1", "2", "3"}, calls.Select(c => c.Parameter("v0")));
        }
    }
}
