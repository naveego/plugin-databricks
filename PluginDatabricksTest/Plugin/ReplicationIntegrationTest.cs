using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;
using PluginDatabricks.Helper;
using PluginDatabricksTest.TestHelpers;
using Xunit;
using Record = Aunalytics.Sdk.Plugins.Record;

namespace PluginDatabricksTest.Plugin
{
    /// <summary>
    /// Replication and related-entity tests that create tables in DATABRICKS_TEST_SCHEMA.
    /// Every table they create is dropped afterwards.
    /// </summary>
    public class ReplicationIntegrationTest : IAsyncLifetime
    {
        private readonly string _suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        private readonly List<string> _tables = new List<string>();
        private readonly List<string> _jobs = new List<string>();

        private Server _server;
        private Channel _channel;
        private Publisher.PublisherClient _client;
        private IApiClient _api;

        private string Catalog => IntegrationSettings.TestCatalogName;
        private string SchemaName => IntegrationSettings.TestSchemaName;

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
            if (IntegrationSettings.HasWritableSchema)
            {
                _api = new ApiClientFactory().CreateApiClient(IntegrationSettings.WritableSettings());
            }

            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            try
            {
                if (_api != null)
                {
                    foreach (var table in _tables.Distinct())
                    {
                        await _api.ExecuteStatementAsync($"DROP TABLE IF EXISTS {Fqn(table)}");
                    }

                    if (_jobs.Count > 0)
                    {
                        var meta = Fqn(Constants.ReplicationMetaDataTableName);
                        await _api.ExecuteStatementAsync(
                            $"DELETE FROM {meta} WHERE `NaveegoJobId` IN ({string.Join(", ", _jobs.Select((_, i) => $":j{i}"))})",
                            _jobs.Select((j, i) => new StatementParameter($"j{i}", j)));

                        // leave the metadata table only if other jobs still use it
                        var left = await (await _api.ExecuteStatementAsync($"SELECT COUNT(*) FROM {meta}"))
                            .ReadRowsAsync().FirstAsync();
                        if ((long) left[0] == 0)
                        {
                            await _api.ExecuteStatementAsync($"DROP TABLE IF EXISTS {meta}");
                        }
                    }
                }
            }
            finally
            {
                await _channel.ShutdownAsync();
                await _server.ShutdownAsync();
            }
        }

        private string Fqn(string table)
        {
            return new TableName {Catalog = Catalog, Schema = SchemaName, Table = table}.GetSafeName();
        }

        private string NewTable(string prefix)
        {
            var name = $"{prefix}_{_suffix}";
            _tables.Add(name);
            return name;
        }

        private void Connect(int batchSize = 500)
        {
            var settings = IntegrationSettings.WritableSettings();
            settings.ReplicationBatchSize = batchSize;
            var response = _client.Connect(new ConnectRequest {SettingsJson = JsonConvert.SerializeObject(settings)});
            Assert.Equal("", response.SettingsError);
            Assert.Equal("", response.ConnectionError);
        }

        private static Schema ShapeSchema(bool withExtra = false)
        {
            var schema = new Schema
            {
                Id = "shape1",
                Name = "Customers",
                Properties =
                {
                    new Property {Id = "id", Name = "id", Type = PropertyType.Integer},
                    new Property {Id = "name", Name = "Customer Name", Type = PropertyType.String},
                    new Property {Id = "amount", Name = "amount (usd)", Type = PropertyType.Decimal},
                    new Property {Id = "active", Name = "active", Type = PropertyType.Bool},
                    new Property {Id = "seen", Name = "last seen", Type = PropertyType.Datetime}
                }
            };
            if (withExtra)
            {
                schema.Properties.Add(new Property {Id = "tier", Name = "tier", Type = PropertyType.String});
            }

            return schema;
        }

        private void Prepare(string golden, string version, string jobId, uint jobVersion = 1,
            Schema schema = null, int commitSla = 30)
        {
            if (!_jobs.Contains(jobId))
            {
                _jobs.Add(jobId);
            }

            _client.PrepareWrite(new PrepareWriteRequest
            {
                Schema = schema ?? ShapeSchema(),
                CommitSlaSeconds = commitSla,
                Replication = new ReplicationWriteRequest
                {
                    SettingsJson = JsonConvert.SerializeObject(new ConfigureReplicationFormData
                    {
                        CatalogName = Catalog,
                        SchemaName = SchemaName,
                        GoldenTableName = golden,
                        VersionTableName = version
                    })
                },
                DataVersions = new DataVersions
                    {JobId = jobId, JobDataVersion = jobVersion, ShapeId = "shape1", ShapeDataVersion = 1}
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

        private static Record Golden(string recordId, object data, params (string Id, object Data)[] versions)
        {
            var record = new Record
            {
                Action = Record.Types.Action.Upsert,
                CorrelationId = $"corr-{recordId}-{Guid.NewGuid():N}",
                RecordId = recordId,
                DataJson = JsonConvert.SerializeObject(data)
            };
            foreach (var (id, versionData) in versions)
            {
                record.Versions.Add(new RecordVersion {RecordId = id, DataJson = JsonConvert.SerializeObject(versionData)});
            }

            return record;
        }

        private async Task<Dictionary<string, object[]>> ReadTableAsync(string table, string keyColumn)
        {
            var result = await _api.ExecuteStatementAsync($"SELECT * FROM {Fqn(table)}");
            var columns = result.Columns.Select(c => c.Name).ToList();
            var key = columns.IndexOf(keyColumn);
            var rows = await result.ReadRowsAsync().ToListAsync();
            return rows.ToDictionary(r => (string) r[key], r => r);
        }

        private async Task<List<string>> ColumnsAsync(string table)
        {
            var result = await _api.ExecuteStatementAsync($"SELECT * FROM {Fqn(table)} LIMIT 0");
            return result.Columns.Select(c => c.Name).ToList();
        }

        [WritableFact]
        public async Task ReplicationEndToEndTest()
        {
            var golden = NewTable("gr");
            var version = NewTable("vr");
            var job = $"job_{_suffix}";
            Connect();
            Prepare(golden, version, job);

            Assert.Equal(new[] {"id", "Customer Name", "amount (usd)", "active", "last seen", "NaveegoReplicationRecordId", "NaveegoVersionIds"},
                await ColumnsAsync(golden));

            var first = new[]
            {
                Golden("r1", new {id = 1, name = "Ann's \"shop\"", amount = 12.5m, active = true, seen = "2024-02-29T13:45:01Z"},
                    ("v1a", new {id = 1, name = "Ann"}), ("v1b", new {id = 1.0, name = "Ann S"})),
                Golden("r2", new {id = 2, name = "Bo", amount = (decimal?) null, active = false},
                    ("v2a", new {id = 2, name = "Bo"})),
                Golden("r2", new {id = 2, name = "Bo (newer)", amount = 3m, active = false},
                    ("v2a", new {id = 2, name = "Bo (newer)"})),
                Golden("r3", new { }),
                Golden("r4", new {id = 4, name = "Bad", amount = "not a number"})
            };

            var acks = await WriteAsync(first);

            Assert.Equal(first.Select(r => r.CorrelationId).OrderBy(c => c), acks.Select(a => a.CorrelationId).OrderBy(c => c));
            var bad = acks.Single(a => a.CorrelationId == first[4].CorrelationId);
            Assert.Contains("not a number", bad.Error);
            Assert.All(acks.Where(a => a != bad), a => Assert.Equal("", a.Error));

            var goldenRows = await ReadTableAsync(golden, "NaveegoReplicationRecordId");
            Assert.Equal(new[] {"r1", "r2"}, goldenRows.Keys.OrderBy(k => k));
            Assert.Equal(new object[] {1L, "Ann's \"shop\"", "12.500000000000000000", true, "2024-02-29T13:45:01Z", "r1", "[\"v1a\",\"v1b\"]"},
                goldenRows["r1"]);
            Assert.Equal("Bo (newer)", goldenRows["r2"][1]);

            var versionRows = await ReadTableAsync(version, "NaveegoReplicationVersionRecordId");
            Assert.Equal(new[] {"v1a", "v1b", "v2a"}, versionRows.Keys.OrderBy(k => k));
            Assert.Equal(1L, versionRows["v1b"][0]);

            // r1 loses version v1b, r2 is deleted
            acks = await WriteAsync(
                Golden("r1", new {id = 1, name = "Ann", amount = 1m, active = true}, ("v1a", new {id = 1, name = "Ann"})),
                Golden("r2", new { }));

            Assert.All(acks, a => Assert.Equal("", a.Error));
            Assert.Equal(new[] {"r1"}, (await ReadTableAsync(golden, "NaveegoReplicationRecordId")).Keys);
            Assert.Equal(new[] {"v1a"}, (await ReadTableAsync(version, "NaveegoReplicationVersionRecordId")).Keys);
        }

        [WritableFact]
        public async Task ShapeChangesTest()
        {
            var golden = NewTable("gr");
            var version = NewTable("vr");
            var job = $"job_{_suffix}";
            Connect();
            Prepare(golden, version, job);
            await WriteAsync(Golden("r1", new {id = 1, name = "Ann"}));

            // a new property adds a column and keeps the data
            Prepare(golden, version, job, 1, ShapeSchema(true));
            Assert.Contains("tier", await ColumnsAsync(golden));
            Assert.Single(await ReadTableAsync(golden, "NaveegoReplicationRecordId"));
            var acks = await WriteAsync(Golden("r2", new {id = 2, name = "Bo", tier = "gold"}));
            Assert.Equal("", acks.Single().Error);
            Assert.Equal(2, (await ReadTableAsync(golden, "NaveegoReplicationRecordId")).Count);

            // a new job data version drops and recreates the tables
            Prepare(golden, version, job, 2, ShapeSchema(true));
            Assert.Empty(await ReadTableAsync(golden, "NaveegoReplicationRecordId"));

            // a new golden table name drops the old table
            var renamed = NewTable("gr2");
            Prepare(renamed, version, job, 2, ShapeSchema(true));
            var tables = await (await _api.ExecuteStatementAsync(
                    $"SELECT table_name FROM {Utility.GetSafeName(Catalog)}.information_schema.tables WHERE table_schema = :s",
                    new[] {new StatementParameter("s", SchemaName)}))
                .ReadRowsAsync().Select(r => (string) r[0]).ToListAsync();
            Assert.DoesNotContain(golden, tables);
            Assert.Contains(renamed, tables);
        }

        [WritableFact]
        public async Task SmallBatchesTest()
        {
            var golden = NewTable("gr");
            var version = NewTable("vr");
            Connect(batchSize: 3);
            Prepare(golden, version, $"job_{_suffix}");

            var records = Enumerable.Range(1, 8)
                .Select(i => Golden($"r{i}", new {id = i, name = $"n{i}"}, ($"v{i}", new {id = i})))
                .ToArray();
            var acks = await WriteAsync(records);

            Assert.Equal(8, acks.Count);
            Assert.All(acks, a => Assert.Equal("", a.Error));
            Assert.Equal(8, (await ReadTableAsync(golden, "NaveegoReplicationRecordId")).Count);
            Assert.Equal(8, (await ReadTableAsync(version, "NaveegoReplicationVersionRecordId")).Count);
        }

        [WritableFact]
        public async Task TimerFlushesBeforeStreamEndsTest()
        {
            var golden = NewTable("gr");
            var version = NewTable("vr");
            Connect();
            Prepare(golden, version, $"job_{_suffix}", commitSla: 2);

            using var call = _client.WriteStream();
            await call.RequestStream.WriteAsync(Golden("r1", new {id = 1, name = "Ann"}));

            // the ack arrives while the stream is still open: the timer flushed it after the 2 second SLA
            var next = call.ResponseStream.MoveNext();
            var finished = await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(60)));
            Assert.Same(next, finished);
            Assert.True(await next);
            Assert.Equal("", call.ResponseStream.Current.Error);

            await call.RequestStream.CompleteAsync();
            Assert.False(await call.ResponseStream.MoveNext());
        }

        [WritableFact]
        public async Task RelatedEntitiesTest()
        {
            var parent = NewTable("parent");
            var child = NewTable("child");
            await _api.ExecuteStatementAsync(
                $"CREATE TABLE {Fqn(parent)} (region STRING NOT NULL, code STRING NOT NULL, CONSTRAINT {parent}_pk PRIMARY KEY (region, code))");
            await _api.ExecuteStatementAsync(
                $"CREATE TABLE {Fqn(child)} (id BIGINT NOT NULL, p_region STRING, p_code STRING, " +
                $"CONSTRAINT {child}_pk PRIMARY KEY (id), " +
                $"CONSTRAINT {child}_fk FOREIGN KEY (p_region, p_code) REFERENCES {Fqn(parent)} (region, code))");
            Connect();

            var response = _client.DiscoverRelatedEntities(new DiscoverRelatedEntitiesRequest
            {
                ToRelate =
                {
                    new Schema {Id = Fqn(child), Name = child},
                    new Schema {Id = Fqn(parent), Name = parent}
                }
            });

            Assert.Equal(2, response.RelatedEntities.Count);
            var outgoing = response.RelatedEntities[0];
            Assert.Equal(Fqn(child), outgoing.SourceResource);
            Assert.Equal("`p_region`, `p_code`", outgoing.SourceColumn);
            Assert.Equal(Fqn(parent), outgoing.ForeignResource);
            Assert.Equal("`region`, `code`", outgoing.ForeignColumn);
            Assert.Equal("MULTIPART FOREIGN KEY", outgoing.RelationshipName);

            var incoming = response.RelatedEntities[1];
            Assert.Equal(Fqn(parent), incoming.SourceResource);
            Assert.Equal("`region`, `code`", incoming.SourceColumn);
            Assert.Equal(Fqn(child), incoming.ForeignResource);
            Assert.Equal("`p_region`, `p_code`", incoming.ForeignColumn);
            Assert.Equal("REFERENCED BY MULTIPART FOREIGN KEY", incoming.RelationshipName);

            // discovery marks the key columns
            var discovered = _client.DiscoverSchemas(new DiscoverSchemasRequest
            {
                Mode = DiscoverSchemasRequest.Types.Mode.Refresh,
                ToRefresh = {new Schema {Id = Fqn(parent), Name = parent}}
            }).Schemas.Single();
            Assert.All(discovered.Properties, p => Assert.True(p.IsKey));
            Assert.All(discovered.Properties, p => Assert.False(p.IsNullable));
        }
    }
}
