using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Google.Protobuf;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Replication;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;
using PluginDatabricksTest.TestHelpers;
using Xunit;
using Record = Aunalytics.Sdk.Plugins.Record;

namespace PluginDatabricksTest.API
{
    public class ReplicationTest
    {
        private static readonly ConfigureReplicationFormData Form = new ConfigureReplicationFormData
        {
            CatalogName = "main", SchemaName = "repl", GoldenTableName = "golden", VersionTableName = "versions"
        };

        private static Schema Shape()
        {
            return new Schema
            {
                Id = "shape1",
                Name = "Customers",
                Properties =
                {
                    new Property {Id = "id", Name = "id", Type = PropertyType.Integer},
                    new Property {Id = "name", Name = "Customer Name", Type = PropertyType.String},
                    new Property {Id = "amount", Name = "amount", Type = PropertyType.Decimal},
                    new Property {Id = "active", Name = "active", Type = PropertyType.Bool}
                }
            };
        }

        #region Form

        [Fact]
        public void ValidFormTest()
        {
            Assert.Empty(Form.ValidateReplicationFormData());
        }

        [Fact]
        public void InvalidFormTest()
        {
            var errors = new ConfigureReplicationFormData
            {
                CatalogName = "", SchemaName = "a.b", GoldenTableName = "my`table", VersionTableName = null
            }.ValidateReplicationFormData();

            Assert.Equal(new[]
            {
                "Catalog name is empty.",
                "Schema name cannot contain a backtick or a dot.",
                "Golden Record table name cannot contain a backtick or a dot.",
                "Version Record table name is empty."
            }, errors);
        }

        [Fact]
        public void SameTableNamesTest()
        {
            var errors = new ConfigureReplicationFormData
                {CatalogName = "c", SchemaName = "s", GoldenTableName = "Records", VersionTableName = "records"}
                .ValidateReplicationFormData();

            Assert.Equal("The Golden Record and Version Record tables must have different names.", errors.Single());
        }

        [Fact]
        public void ReservedTableNameTest()
        {
            var errors = new ConfigureReplicationFormData
                    {CatalogName = "c", SchemaName = "s", GoldenTableName = "naveegoreplicationmetadata", VersionTableName = "v"}
                .ValidateReplicationFormData();

            Assert.Equal("NaveegoReplicationMetaData is reserved for replication metadata.", errors.Single());
        }

        [Fact]
        public void FormJsonTest()
        {
            var schema = JObject.Parse(Replication.GetSchemaJson());
            var ui = JObject.Parse(Replication.GetUIJson());

            Assert.Equal(new[] {"CatalogName", "SchemaName", "GoldenTableName", "VersionTableName"},
                schema["required"].Select(t => (string) t));
            Assert.Equal(new[] {"CatalogName", "SchemaName", "GoldenTableName", "VersionTableName"},
                ui["ui:order"].Select(t => (string) t));
        }

        #endregion

        #region Tables

        [Theory]
        [InlineData(PropertyType.Integer, "bigint")]
        [InlineData(PropertyType.Float, "double")]
        [InlineData(PropertyType.Bool, "boolean")]
        [InlineData(PropertyType.Decimal, "decimal(38,18)")]
        [InlineData(PropertyType.Date, "string")]
        [InlineData(PropertyType.Datetime, "string")]
        [InlineData(PropertyType.Json, "string")]
        [InlineData(PropertyType.Blob, "string")]
        public void ColumnTypeTest(PropertyType type, string expected)
        {
            Assert.Equal(expected, Replication.GetColumnType(type));
        }

        [Fact]
        public void GoldenTableTest()
        {
            var table = Replication.GetGoldenReplicationTable(Shape(), Form);

            Assert.Equal("`main`.`repl`.`golden`", table.GetSafeName());
            Assert.Equal(new[] {"id", "Customer Name", "amount", "active", "NaveegoReplicationRecordId", "NaveegoVersionIds"},
                table.Columns.Select(c => c.ColumnName));
            Assert.Equal(new[] {"bigint", "string", "decimal(38,18)", "boolean", "string", "string"},
                table.Columns.Select(c => c.DataType));
            Assert.Equal("NaveegoReplicationRecordId", table.GetKeyColumn().ColumnName);
            Assert.True(table.FindColumn("naveegoversionids").Serialize);
            Assert.Equal("name", table.FindColumn("Customer Name").PropertyId);
        }

        [Fact]
        public void VersionTableTest()
        {
            var table = Replication.GetVersionReplicationTable(Shape(), Form);

            Assert.Equal("`main`.`repl`.`versions`", table.GetSafeName());
            Assert.Equal("NaveegoReplicationVersionRecordId", table.GetKeyColumn().ColumnName);
            Assert.NotNull(table.FindColumn("NaveegoReplicationRecordId"));
        }

        [Fact]
        public void ColumnNamesAreUniqueTest()
        {
            var schema = new Schema
            {
                Properties =
                {
                    new Property {Id = "a", Name = "Name"},
                    new Property {Id = "b", Name = "name"},
                    new Property {Id = "c", Name = "NaveegoReplicationRecordId"},
                    new Property {Id = "d", Name = ""}
                }
            };

            var table = Replication.GetGoldenReplicationTable(schema, Form);

            Assert.Equal(new[] {"Name", "name_1", "NaveegoReplicationRecordId_1", "UNKNOWN_0", "NaveegoReplicationRecordId", "NaveegoVersionIds"},
                table.Columns.Select(c => c.ColumnName));
        }

        [Fact]
        public void CreateTableStatementTest()
        {
            var table = Replication.GetGoldenReplicationTable(Shape(), Form);

            Assert.Equal(
                "CREATE TABLE IF NOT EXISTS `main`.`repl`.`golden` (`id` bigint, `Customer Name` string, `amount` decimal(38,18), " +
                "`active` boolean, `NaveegoReplicationRecordId` string NOT NULL, `NaveegoVersionIds` string, " +
                "CONSTRAINT `golden_pk` PRIMARY KEY (`NaveegoReplicationRecordId`)) TBLPROPERTIES ('delta.columnMapping.mode' = 'name')",
                Replication.GetCreateTableStatement(table));
        }

        [Fact]
        public async Task EnsureTableAddsMissingColumnsTest()
        {
            // the table exists with an older shape: no `active`, and `amount` as a string
            var client = new FakeApiClient()
                .On("CREATE", new (string, string)[0])
                .On("LIMIT 0", new[]
                {
                    ("id", "BIGINT"), ("Customer Name", "STRING"), ("amount", "STRING"), ("old column", "INT"),
                    ("NaveegoReplicationRecordId", "STRING"), ("NaveegoVersionIds", "STRING")
                })
                .On("ALTER TABLE", new (string, string)[0]);

            var table = await Replication.EnsureTableAsync(client, Replication.GetGoldenReplicationTable(Shape(), Form));

            Assert.Equal(new[]
            {
                "CREATE SCHEMA IF NOT EXISTS `main`.`repl`",
                Replication.GetCreateTableStatement(Replication.GetGoldenReplicationTable(Shape(), Form)),
                "SELECT * FROM `main`.`repl`.`golden` LIMIT 0",
                "ALTER TABLE `main`.`repl`.`golden` ADD COLUMNS (`active` boolean)"
            }, client.Calls.Select(c => c.Sql));

            // existing columns keep their actual type, so values are cast to it
            Assert.Equal("string", table.FindColumn("amount").DataType);
            Assert.Equal("boolean", table.FindColumn("active").DataType);
            Assert.Null(table.FindColumn("old column"));
        }

        [Fact]
        public async Task EnsureTableNoChangesTest()
        {
            var client = new FakeApiClient()
                .On("CREATE", new (string, string)[0])
                .On("LIMIT 0", new[]
                {
                    ("ID", "BIGINT"), ("customer name", "STRING"), ("amount", "DECIMAL(38,18)"), ("active", "BOOLEAN"),
                    ("NaveegoReplicationRecordId", "STRING"), ("NaveegoVersionIds", "STRING")
                });

            await Replication.EnsureTableAsync(client, Replication.GetGoldenReplicationTable(Shape(), Form));

            Assert.DoesNotContain(client.Calls, c => c.Sql.StartsWith("ALTER"));
        }

        #endregion

        #region Statements

        private static ReplicationTable Table(params (string Name, string Type)[] columns)
        {
            var table = new ReplicationTable {CatalogName = "c", SchemaName = "s", TableName = "t"};
            table.Columns.AddRange(columns.Select(c => new ReplicationColumn {ColumnName = c.Name, DataType = c.Type}));
            table.Columns.Add(new ReplicationColumn {ColumnName = "key", DataType = "string", PrimaryKey = true});
            return table;
        }

        [Fact]
        public void MergeStatementTest()
        {
            var table = Table(("a b", "bigint"), ("n", "string"));
            var rows = new List<Dictionary<string, object>>
            {
                new Dictionary<string, object> {{"a b", 1L}, {"n", "x"}, {"key", "k1"}},
                new Dictionary<string, object> {{"key", "k2"}}
            };

            var statement = StatementBuilder.BuildMerge(table, rows).Single();

            Assert.Equal(
                "MERGE INTO `c`.`s`.`t` AS t USING (SELECT * FROM VALUES (CAST(:p0 AS bigint), :p1, :p2), (CAST(:p3 AS bigint), :p4, :p5) " +
                "AS s(`a b`, `n`, `key`)) AS s ON t.`key` = s.`key` " +
                "WHEN MATCHED THEN UPDATE SET t.`a b` = s.`a b`, t.`n` = s.`n` " +
                "WHEN NOT MATCHED THEN INSERT (`a b`, `n`, `key`) VALUES (s.`a b`, s.`n`, s.`key`)",
                statement.Sql);
            Assert.Equal(new[] {"1", "x", "k1", null, null, "k2"}, statement.Parameters.Select(p => p.Value));
        }

        [Fact]
        public void MergeSplitsByParameterLimitTest()
        {
            var table = Table(("a", "string"), ("b", "string"));
            var rows = Enumerable.Range(0, 10)
                .Select(i => new Dictionary<string, object> {{"a", "x"}, {"b", "y"}, {"key", $"k{i}"}})
                .ToList();

            var statements = StatementBuilder.BuildMerge(table, rows, 10);

            // 3 parameters per row, at most 10 per statement: 3 rows each
            Assert.Equal(new[] {9, 9, 9, 3}, statements.Select(s => s.Parameters.Count));
            Assert.All(statements, s => Assert.Equal("p0", s.Parameters[0].Name));
        }

        [Fact]
        public void MergeDefaultLimitTest()
        {
            var table = Table(("a", "string"), ("b", "string"), ("c", "string"), ("d", "string"));
            var rows = Enumerable.Range(0, 5000)
                .Select(i => new Dictionary<string, object> {{"key", $"k{i}"}})
                .ToList();

            var statements = StatementBuilder.BuildMerge(table, rows);

            Assert.All(statements, s => Assert.True(s.Parameters.Count <= Constants.MaxStatementParameters));
            Assert.Equal(5000 * 5, statements.Sum(s => s.Parameters.Count));
        }

        [Fact]
        public void MergeOnlyKeyColumnTest()
        {
            var table = Table();

            var statement = StatementBuilder.BuildMerge(table,
                new List<Dictionary<string, object>> {new Dictionary<string, object> {{"key", "k"}}}).Single();

            Assert.DoesNotContain("WHEN MATCHED", statement.Sql);
        }

        [Fact]
        public void DeleteInTest()
        {
            var statements = StatementBuilder.BuildDeleteIn(Table(), "key", new[] {"a", "b", "c"}, 2);

            Assert.Equal(new[]
            {
                "DELETE FROM `c`.`s`.`t` WHERE `key` IN (:p0, :p1)",
                "DELETE FROM `c`.`s`.`t` WHERE `key` IN (:p0)"
            }, statements.Select(s => s.Sql));
            Assert.Empty(StatementBuilder.BuildDeleteIn(Table(), "key", new string[0]));
        }

        [Fact]
        public void VersionCleanupTest()
        {
            var versions = new List<KeyValuePair<string, List<string>>>
            {
                new KeyValuePair<string, List<string>>("r1", new List<string> {"v1", "v2"}),
                new KeyValuePair<string, List<string>>("r2", new List<string>()),
                new KeyValuePair<string, List<string>>("r3", new List<string> {"v3"})
            };

            var statements = StatementBuilder.BuildVersionCleanup(Table(), versions, 4);

            // a record and its versions are never split across statements
            Assert.Equal(new[]
            {
                "DELETE FROM `c`.`s`.`t` WHERE `NaveegoReplicationRecordId` IN (:p0, :p1) AND `NaveegoReplicationVersionRecordId` NOT IN (:p2, :p3)",
                "DELETE FROM `c`.`s`.`t` WHERE `NaveegoReplicationRecordId` IN (:p0) AND `NaveegoReplicationVersionRecordId` NOT IN (:p1)"
            }, statements.Select(s => s.Sql));
            Assert.Equal(new[] {"r1", "r2", "v1", "v2"}, statements[0].Parameters.Select(p => p.Value));
        }

        [Fact]
        public void VersionCleanupWithoutVersionsTest()
        {
            var statement = StatementBuilder.BuildVersionCleanup(Table(),
                new[] {new KeyValuePair<string, List<string>>("r1", new List<string>())}).Single();

            Assert.Equal("DELETE FROM `c`.`s`.`t` WHERE `NaveegoReplicationRecordId` IN (:p0)", statement.Sql);
        }

        public static IEnumerable<object[]> ParameterValueCases()
        {
            yield return new object[] {null, "string", null};
            yield return new object[] {"text", "string", "text"};
            yield return new object[] {true, "boolean", "true"};
            yield return new object[] {5L, "bigint", "5"};
            yield return new object[] {1.0m, "bigint", "1"};
            yield return new object[] {1.5m, "bigint", "1.5"};
            yield return new object[] {"1.0", "bigint", "1"};
            yield return new object[] {"1.5", "bigint", "1.5"};
            yield return new object[] {"007", "bigint", "007"};
            yield return new object[] {2.0, "bigint", "2"};
            yield return new object[] {12.50m, "decimal(38,18)", "12.50"};
            yield return new object[] {0.1, "double", "0.1"};
            yield return new object[] {"1.0", "string", "1.0"};
            yield return new object[] {new JValue(3L), "bigint", "3"};
            yield return new object[] {JObject.Parse("{\"a\": [1, 2]}"), "string", "{\"a\":[1,2]}"};
            yield return new object[] {new JArray("x"), "string", "[\"x\"]"};
        }

        [Theory]
        [MemberData(nameof(ParameterValueCases))]
        public void FormatParameterValueTest(object value, string type, string expected)
        {
            Assert.Equal(expected, StatementBuilder.FormatParameterValue(value, new ReplicationColumn {DataType = type}));
        }

        [Fact]
        public void FormatSerializedValueTest()
        {
            var column = new ReplicationColumn {DataType = "string", Serialize = true};

            Assert.Equal("[\"v1\",\"v2\"]", StatementBuilder.FormatParameterValue(new List<string> {"v1", "v2"}, column));
            Assert.Null(StatementBuilder.FormatParameterValue(null, column));
        }

        [Fact]
        public void NamedRecordDataTest()
        {
            var table = Replication.GetGoldenReplicationTable(Shape(), Form);

            var data = ReplicationBatchWriter.GetNamedRecordData(table,
                "{\"id\":1,\"name\":\"Ann\",\"amount\":12.50,\"other\":\"ignored\",\"active\":null,\"seen\":\"2024-02-29T13:45:01Z\"}");

            Assert.Equal(new[] {"id", "Customer Name", "amount", "active"}, data.Keys);
            Assert.Equal(1L, data["id"]);
            Assert.Equal(12.50m, data["amount"]);
            Assert.Equal("12.50", StatementBuilder.FormatParameterValue(data["amount"], table.FindColumn("amount")));
            Assert.Null(data["active"]);
            Assert.Empty(ReplicationBatchWriter.GetNamedRecordData(table, "{}"));
            Assert.Empty(ReplicationBatchWriter.GetNamedRecordData(table, ""));
        }

        #endregion

        #region Reconcile

        private static PrepareWriteRequest Request(uint jobVersion = 1, uint shapeVersion = 1,
            ConfigureReplicationFormData form = null)
        {
            return new PrepareWriteRequest
            {
                Schema = Shape(),
                CommitSlaSeconds = 30,
                Replication = new ReplicationWriteRequest {SettingsJson = JsonConvert.SerializeObject(form ?? Form)},
                DataVersions = new DataVersions
                    {JobId = "job1", JobDataVersion = jobVersion, ShapeId = "shape1", ShapeDataVersion = shapeVersion}
            };
        }

        private static FakeApiClient ReconcileClient(PrepareWriteRequest previous)
        {
            var client = new FakeApiClient()
                .On(sql => sql.StartsWith("CREATE") || sql.StartsWith("DROP") || sql.StartsWith("MERGE"), new (string, string)[0]);

            client.On(sql => sql.StartsWith("SELECT `Request`"),
                new[] {("Request", "STRING"), ("NaveegoShapeId", "STRING"), ("NaveegoShapeName", "STRING"), ("Timestamp", "STRING")},
                previous == null
                    ? new object[0][]
                    : new[] {new object[] {JsonFormatter.Default.Format(previous), "shape1", "Customers", "2026-01-01T00:00:00Z"}});

            // every table already has the columns it needs
            client.On(sql => sql.Contains("`NaveegoReplicationMetaData` LIMIT 0"), new[]
            {
                ("NaveegoJobId", "STRING"), ("Request", "STRING"), ("NaveegoShapeId", "STRING"),
                ("NaveegoShapeName", "STRING"), ("Timestamp", "STRING")
            });
            client.On(sql => sql.Contains("LIMIT 0"), new[]
            {
                ("id", "BIGINT"), ("Customer Name", "STRING"), ("amount", "DECIMAL(38,18)"), ("active", "BOOLEAN"),
                ("NaveegoReplicationRecordId", "STRING"), ("NaveegoVersionIds", "STRING"),
                ("NaveegoReplicationVersionRecordId", "STRING")
            });
            return client;
        }

        [Fact]
        public async Task ReconcileNewJobTest()
        {
            var client = ReconcileClient(null);

            var tables = await Replication.ReconcileReplicationJobAsync(client, Request());

            Assert.Equal("`main`.`repl`.`golden`", tables.Golden.GetSafeName());
            Assert.Equal("`main`.`repl`.`versions`", tables.Version.GetSafeName());
            Assert.DoesNotContain(client.Calls, c => c.Sql.StartsWith("DROP"));
            Assert.Contains(client.Calls, c => c.Sql.StartsWith("CREATE TABLE IF NOT EXISTS `main`.`repl`.`NaveegoReplicationMetaData`"));

            // the request is saved for the next comparison, and can be read back
            var save = client.Calls.Single(c => c.Sql.StartsWith("MERGE INTO `main`.`repl`.`NaveegoReplicationMetaData`"));
            Assert.Equal("job1", save.Parameters[0].Value);
            Assert.Equal("job1", JsonParser.Default.Parse<PrepareWriteRequest>(save.Parameters[1].Value).DataVersions.JobId);
            Assert.True(save.Options.RetryOnConflict);
        }

        [Fact]
        public async Task ReconcileUnchangedJobKeepsTablesTest()
        {
            var client = ReconcileClient(Request());

            await Replication.ReconcileReplicationJobAsync(client, Request());

            Assert.DoesNotContain(client.Calls, c => c.Sql.StartsWith("DROP"));
        }

        [Theory]
        [InlineData(2u, 1u)]
        [InlineData(1u, 2u)]
        public async Task ReconcileDataVersionDropsBothTablesTest(uint jobVersion, uint shapeVersion)
        {
            var client = ReconcileClient(Request());

            await Replication.ReconcileReplicationJobAsync(client, Request(jobVersion, shapeVersion));

            Assert.Equal(new[] {"DROP TABLE IF EXISTS `main`.`repl`.`golden`", "DROP TABLE IF EXISTS `main`.`repl`.`versions`"},
                client.Calls.Where(c => c.Sql.StartsWith("DROP")).Select(c => c.Sql));
        }

        [Fact]
        public async Task ReconcileRenamedGoldenTableDropsOldOneTest()
        {
            var client = ReconcileClient(Request());
            var renamed = new ConfigureReplicationFormData
                {CatalogName = "main", SchemaName = "repl", GoldenTableName = "golden2", VersionTableName = "versions"};

            var tables = await Replication.ReconcileReplicationJobAsync(client, Request(form: renamed));

            Assert.Equal("DROP TABLE IF EXISTS `main`.`repl`.`golden`",
                client.Calls.Single(c => c.Sql.StartsWith("DROP")).Sql);
            Assert.Equal("golden2", tables.Golden.TableName);
        }

        [Fact]
        public async Task ReconcileNameCaseChangeKeepsTablesTest()
        {
            var client = ReconcileClient(Request());
            var recased = new ConfigureReplicationFormData
                {CatalogName = "MAIN", SchemaName = "Repl", GoldenTableName = "Golden", VersionTableName = "versions"};

            await Replication.ReconcileReplicationJobAsync(client, Request(form: recased));

            Assert.DoesNotContain(client.Calls, c => c.Sql.StartsWith("DROP"));
        }

        [Fact]
        public async Task ReconcileInvalidFormTest()
        {
            var client = new FakeApiClient();

            var e = await Assert.ThrowsAsync<Exception>(() => Replication.ReconcileReplicationJobAsync(client,
                Request(form: new ConfigureReplicationFormData {CatalogName = "main"})));

            Assert.StartsWith("The replication settings are not valid:", e.Message);
            Assert.Empty(client.Calls);
        }

        #endregion

        #region Batch writer

        private static ReplicationTables Tables()
        {
            return new ReplicationTables
            {
                Golden = Replication.GetGoldenReplicationTable(Shape(), Form),
                Version = Replication.GetVersionReplicationTable(Shape(), Form)
            };
        }

        private static Record Golden(string recordId, string dataJson, params string[] versionIds)
        {
            var record = new Record {RecordId = recordId, CorrelationId = $"c-{recordId}-{Guid.NewGuid():N}", DataJson = dataJson};
            foreach (var versionId in versionIds)
            {
                record.Versions.Add(new RecordVersion {RecordId = versionId, DataJson = "{\"id\":1}"});
            }

            return record;
        }

        private static (ReplicationBatchWriter, List<RecordAck>) Writer(FakeApiClient client, int batchSize = 100,
            Func<DateTime> utcNow = null, TimeSpan? maxWait = null)
        {
            var acks = new List<RecordAck>();
            var writer = new ReplicationBatchWriter(client, Tables(), batchSize, maxWait ?? TimeSpan.FromSeconds(10),
                ack =>
                {
                    lock (acks)
                    {
                        acks.Add(ack);
                    }

                    return Task.CompletedTask;
                }, default, utcNow, TimeSpan.FromMilliseconds(20));
            return (writer, acks);
        }

        [Fact]
        public async Task WriterBatchTest()
        {
            var client = new FakeApiClient().On(sql => true, new (string, string)[0]);
            var (writer, acks) = Writer(client);
            var records = new[]
            {
                Golden("r1", "{\"id\":1,\"name\":\"a\"}", "v1", "v2"),
                Golden("r2", "{\"id\":2}", "v3"),
                Golden("r1", "{\"id\":1,\"name\":\"newer\"}", "v1"),
                Golden("r3", "{}")
            };

            foreach (var record in records)
            {
                await writer.AddAsync(record);
            }

            await writer.CompleteAsync();

            // every record is acknowledged, duplicates included
            Assert.Equal(records.Select(r => r.CorrelationId), acks.Select(a => a.CorrelationId));
            Assert.All(acks, a => Assert.Equal("", a.Error));

            Assert.Equal(new[]
            {
                "MERGE INTO `main`.`repl`.`golden`",
                "DELETE FROM `main`.`repl`.`golden`",
                "DELETE FROM `main`.`repl`.`versions`",
                "MERGE INTO `main`.`repl`.`versions`"
            }, client.Calls.Select(c => string.Join(" ", c.Sql.Split(' ').Take(3))));
            Assert.All(client.Calls, c => Assert.True(c.Options.RetryOnConflict));

            // r1's latest data wins, and only once
            var goldenMerge = client.Calls[0];
            Assert.True(goldenMerge.HasValue("newer"));
            Assert.False(goldenMerge.HasValue("a"));
            Assert.True(goldenMerge.HasValue("[\"v1\"]"));

            // r3 has no shape data, so it is deleted
            Assert.Equal("r3", client.Calls[1].Parameters.Single().Value);

            // cleanup keeps r1's v1 and r2's v3, and removes all of r3's versions
            Assert.Equal(new[] {"r1", "r2", "r3", "v1", "v3"}, client.Calls[2].Parameters.Select(p => p.Value));
        }

        [Fact]
        public async Task WriterFlushesAtBatchSizeTest()
        {
            var client = new FakeApiClient().On(sql => true, new (string, string)[0]);
            var (writer, acks) = Writer(client, batchSize: 2);

            await writer.AddAsync(Golden("r1", "{\"id\":1}"));
            Assert.Empty(acks);
            await writer.AddAsync(Golden("r2", "{\"id\":2}"));
            Assert.Equal(2, acks.Count);
            await writer.AddAsync(Golden("r3", "{\"id\":3}"));
            await writer.CompleteAsync();

            Assert.Equal(3, acks.Count);
            Assert.Equal(2, client.Calls.Count(c => c.Sql.StartsWith("MERGE INTO `main`.`repl`.`golden`")));
        }

        [Fact]
        public async Task WriterIsolatesBadRecordsTest()
        {
            var client = new FakeApiClient()
                .Throw(call => call.Sql.StartsWith("MERGE INTO `main`.`repl`.`golden`") && call.HasValue("bad"),
                    new DatabricksStatementException("[CAST_INVALID_INPUT] bad value", "x", "FAILED", "BAD_REQUEST", "22018"))
                .On(sql => true, new (string, string)[0]);
            var (writer, acks) = Writer(client);
            var records = new[]
            {
                Golden("r1", "{\"id\":1}"),
                Golden("r2", "{\"id\":2,\"amount\":\"bad\"}"),
                Golden("r3", "{\"id\":3}")
            };

            foreach (var record in records)
            {
                await writer.AddAsync(record);
            }

            await writer.CompleteAsync();

            Assert.Equal(new[] {"", "[CAST_INVALID_INPUT] bad value", ""}, acks.Select(a => a.Error));
            Assert.Equal(1, writer.Failed);
            Assert.Equal(3, writer.Acknowledged);
        }

        [Theory]
        [InlineData(0, 30)]
        [InlineData(-5, 30)]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(9, 9)]
        [InlineData(10, 10)]
        [InlineData(29, 29)]
        [InlineData(30, 30)]
        [InlineData(31, 30)]
        [InlineData(3600, 30)]
        public void WriterMaxWaitTest(int commitSlaSeconds, int expectedSeconds)
        {
            Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), ReplicationBatchWriter.GetMaxWait(commitSlaSeconds));
        }

        [Fact]
        public async Task WriterTimerFlushTest()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var client = new FakeApiClient().On(sql => true, new (string, string)[0]);
            var (writer, acks) = Writer(client, utcNow: () => now, maxWait: TimeSpan.FromSeconds(5));
            writer.Start();

            await writer.AddAsync(Golden("r1", "{\"id\":1}"));
            await Task.Delay(100);
            Assert.Empty(acks);

            now = now.AddSeconds(6);
            for (var i = 0; i < 100 && acks.Count == 0; i++)
            {
                await Task.Delay(20);
            }

            Assert.Single(acks);
            await writer.CompleteAsync();
            Assert.Single(acks);
        }

        #endregion
    }
}
