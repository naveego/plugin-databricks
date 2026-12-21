using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;
using PluginDatabricksTest.TestHelpers;
using Xunit;
using Record = Aunalytics.Sdk.Plugins.Record;

namespace PluginDatabricksTest.Plugin
{
    /// <summary>
    /// Stored procedure write-back against a real workspace. Creates a table and procedures in
    /// DATABRICKS_TEST_SCHEMA, which needs CREATE TABLE and CREATE FUNCTION there, and drops them afterwards.
    /// </summary>
    public class WriteIntegrationTest : IAsyncLifetime
    {
        private readonly string _suffix = Guid.NewGuid().ToString("N").Substring(0, 8);

        private Server _server;
        private Channel _channel;
        private Publisher.PublisherClient _client;
        private IApiClient _api;

        private string Table => Fqn($"augr_sp_target_{_suffix}");
        private string Procedure => Fqn($"augr_sp_write_{_suffix}");
        private string OutProcedure => Fqn($"augr_sp_out_{_suffix}");

        public async Task InitializeAsync()
        {
            _server = new Server
            {
                Services = {Publisher.BindService(new PluginDatabricks.Plugin.Plugin())},
                Ports = {new ServerPort("localhost", 0, ServerCredentials.Insecure)}
            };
            _server.Start();
            _channel = new Channel($"localhost:{_server.Ports.First().BoundPort}", ChannelCredentials.Insecure);
            _client = new Publisher.PublisherClient(_channel);

            if (!IntegrationSettings.HasWritableSchema)
            {
                return;
            }

            _api = new ApiClientFactory().CreateApiClient(IntegrationSettings.WritableSettings());

            await _api.ExecuteStatementAsync($@"CREATE TABLE {Table} (
  id BIGINT, name STRING, balance DECIMAL(18,2), active BOOLEAN, signup DATE, updated TIMESTAMP,
  tags ARRAY<STRING>, point STRUCT<x:INT,y:STRING>, payload BINARY, tier INT)");

            await _api.ExecuteStatementAsync($@"CREATE PROCEDURE {Procedure}(
  IN p_id BIGINT, IN p_name STRING, IN p_balance DECIMAL(18,2), IN p_active BOOLEAN, IN p_signup DATE,
  IN p_updated TIMESTAMP, IN p_tags ARRAY<STRING>, IN p_point STRUCT<x:INT,y:STRING>, IN p_payload BINARY,
  IN p_tier INT DEFAULT 7 COMMENT 'Customer tier')
LANGUAGE SQL
SQL SECURITY INVOKER
COMMENT 'AUGR plugin test procedure'
AS BEGIN
  INSERT INTO {Table} VALUES (p_id, p_name, p_balance, p_active, p_signup, p_updated, p_tags, p_point, p_payload, p_tier);
END");

            await _api.ExecuteStatementAsync($@"CREATE PROCEDURE {OutProcedure}(IN x INT, OUT doubled INT)
LANGUAGE SQL
SQL SECURITY INVOKER
AS BEGIN
  SET doubled = x * 2;
END");
        }

        public async Task DisposeAsync()
        {
            try
            {
                if (_api != null)
                {
                    await _api.ExecuteStatementAsync($"DROP PROCEDURE IF EXISTS {Procedure}");
                    await _api.ExecuteStatementAsync($"DROP PROCEDURE IF EXISTS {OutProcedure}");
                    await _api.ExecuteStatementAsync($"DROP TABLE IF EXISTS {Table}");
                }
            }
            finally
            {
                await _channel.ShutdownAsync();
                await _server.ShutdownAsync();
            }
        }

        private static string Fqn(string name)
        {
            return new TableName
            {
                Catalog = IntegrationSettings.TestCatalogName, Schema = IntegrationSettings.TestSchemaName, Table = name
            }.GetSafeName();
        }

        private void Connect()
        {
            var settings = IntegrationSettings.WritableSettings();
            settings.DiscoveryScope = new List<string> {IntegrationSettings.TestSchema};
            var response = _client.Connect(new ConnectRequest {SettingsJson = JsonConvert.SerializeObject(settings)});
            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
        }

        private ConfigureWriteResponse ConfigureWrite(string procedureId)
        {
            return _client.ConfigureWrite(new ConfigureWriteRequest
            {
                Form = new ConfigurationFormRequest
                {
                    DataJson = procedureId == null
                        ? ""
                        : JsonConvert.SerializeObject(new ConfigureWriteFormData {StoredProcedure = procedureId})
                }
            });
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

        private static Record Row(long id, Dictionary<string, object> data)
        {
            data["p_id"] = id;
            return new Record
            {
                Action = Record.Types.Action.Upsert,
                RecordId = $"r{id}",
                CorrelationId = $"c{id}",
                DataJson = JsonConvert.SerializeObject(data)
            };
        }

        [WritableFact]
        public void ConfigureWriteTest()
        {
            Connect();

            var form = ConfigureWrite(null);
            Assert.Empty(form.Form.Errors);
            var choices = JObject.Parse(form.Form.SchemaJson)["properties"]["StoredProcedure"]["enum"]
                .Select(t => (string) t).ToList();
            Assert.Contains(Procedure, choices);
            Assert.Contains(OutProcedure, choices);

            var configured = ConfigureWrite(Procedure);
            Assert.Empty(configured.Form.Errors);
            var schema = configured.Schema;
            Assert.Equal(Procedure, schema.Id);
            Assert.Equal("AUGR plugin test procedure", schema.Description);
            Assert.Equal(
                new[] {"p_id", "p_name", "p_balance", "p_active", "p_signup", "p_updated", "p_tags", "p_point", "p_payload", "p_tier"},
                schema.Properties.Select(p => p.Id));
            Assert.Equal(
                new[]
                {
                    PropertyType.Integer, PropertyType.String, PropertyType.Decimal, PropertyType.Bool, PropertyType.Date,
                    PropertyType.Datetime, PropertyType.Json, PropertyType.Json, PropertyType.Blob, PropertyType.Integer
                },
                schema.Properties.Select(p => p.Type));
            Assert.Equal("decimal(18,2)", schema.Properties[2].TypeAtSource);
            Assert.Equal("Customer tier Optional; defaults to 7.", schema.Properties[9].Description);

            var outForm = ConfigureWrite(OutProcedure);
            Assert.Null(outForm.Schema);
            Assert.Contains("doubled", outForm.Form.Errors.Single());
            Assert.Contains("is an OUT parameter", outForm.Form.Errors.Single());
        }

        [WritableFact]
        public async Task WriteStoredProcedureTest()
        {
            Connect();
            var schema = ConfigureWrite(Procedure).Schema;
            _client.PrepareWrite(new PrepareWriteRequest
            {
                Schema = schema, CommitSlaSeconds = 30, DataVersions = new DataVersions {JobId = $"job-{_suffix}"}
            });

            var full = new Dictionary<string, object>
            {
                {"p_name", "O'Brien \"quoted\" ✓"}, {"p_balance", 1234.5m}, {"p_active", true},
                {"p_signup", "2026-01-15"}, {"p_updated", "2026-12-18T10:00:00Z"},
                {"p_tags", new[] {"a", "b"}}, {"p_point", new {x = 1, y = "z"}},
                {"p_payload", Convert.ToBase64String(new byte[] {0x68, 0x69})}, {"p_tier", 2.0}
            };

            var acks = await WriteAsync(
                Row(1, full),
                Row(2, new Dictionary<string, object>(full) {["p_balance"] = "not a number"}),
                // empty and null values, and no p_tier, which takes its default
                Row(3, new Dictionary<string, object>
                {
                    {"p_name", ""}, {"p_balance", ""}, {"p_active", null}, {"p_signup", null}, {"p_updated", ""},
                    {"p_tags", null}, {"p_point", null}, {"p_payload", null}
                }),
                Row(4, new Dictionary<string, object>(full) {["p_point"] = "{not json"}),
                Row(5, new Dictionary<string, object> {{"p_name", "missing everything else"}}));

            Assert.Equal(new[] {"c1", "c2", "c3", "c4", "c5"}, acks.Select(a => a.CorrelationId));
            Assert.Equal("", acks[0].Error);
            Assert.Contains("CAST_INVALID_INPUT", acks[1].Error);
            Assert.Equal("", acks[2].Error);
            Assert.Contains("MALFORMED_RECORD_IN_PARSING", acks[3].Error);
            Assert.StartsWith($"The stored procedure {Procedure.Replace("`", "")} requires p_balance, p_active,",
                acks[4].Error);

            var result = await _api.ExecuteStatementAsync(
                $"SELECT id, name, balance, active, signup, updated, to_json(tags), to_json(point), hex(payload), tier FROM {Table} ORDER BY id");
            var rows = await result.ReadRowsAsync().ToListAsync();

            Assert.Equal(new object[] {1L, 3L}, rows.Select(r => r[0]));
            Assert.Equal(
                new object[]
                {
                    1L, "O'Brien \"quoted\" ✓", "1234.50", true, "2026-01-15", "2026-12-18T10:00:00.000Z",
                    "[\"a\",\"b\"]", "{\"x\":1,\"y\":\"z\"}", "6869", 2L
                },
                rows[0]);
            Assert.Equal(new object[] {3L, "", null, null, null, null, null, null, null, 7L}, rows[1]);
        }
    }
}
