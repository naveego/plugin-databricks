using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Write;
using PluginDatabricks.DataContracts;
using PluginDatabricksTest.TestHelpers;
using Xunit;
using Record = Aunalytics.Sdk.Plugins.Record;

namespace PluginDatabricksTest.API
{
    public class WriteTest
    {
        private static readonly WriteStoredProcedure Procedure = new WriteStoredProcedure
            {Catalog = "workspace", Schema = "augr_test", Name = "upsert_customer", Comment = "Upsert a customer"};

        private static StoredProcedureParameter Param(int position, string name, string fullDataType,
            string defaultValue = null, string mode = "IN")
        {
            return new StoredProcedureParameter
            {
                Position = position, Name = name, Mode = mode, FullDataType = fullDataType,
                DataType = fullDataType.Split('(', '<')[0].ToUpperInvariant(), Default = defaultValue
            };
        }

        private static PreparedStoredProcedure Prepared(params StoredProcedureParameter[] parameters)
        {
            return new PreparedStoredProcedure {Procedure = Procedure, Parameters = parameters.ToList()};
        }

        private static PreparedStoredProcedure UpsertCustomer()
        {
            return Prepared(
                Param(0, "p_customer_id", "bigint"),
                Param(1, "p_name", "string"),
                Param(2, "p_balance", "decimal(18,2)"),
                Param(3, "p_active", "boolean"),
                Param(4, "p_signup_date", "date"),
                Param(5, "p_updated_at", "timestamp"));
        }

        [Fact]
        public void SqlWarehouseVersionTest()
        {
            var version = PlatformVersion.Parse(StoredProcedureData.SqlWarehouseVersion);

            Assert.Null(version.DbrMajorVersion);
            Assert.True(version.SupportsProcedures);
            Assert.Equal("Databricks SQL 2026.49", version.ToString());
        }

        [Theory]
        [InlineData("16.4.x-scala2.12", 16, false)]
        [InlineData("17.0", 17, true)]
        [InlineData("17.3.x-photon-scala2.13", 17, true)]
        public void RuntimeVersionTest(string dbrVersion, int major, bool supported)
        {
            var version = PlatformVersion.Parse($"{{\"dbr_version\":\"{dbrVersion}\",\"dbsql_version\":null}}");

            Assert.Equal(major, version.DbrMajorVersion);
            Assert.Equal(supported, version.SupportsProcedures);
            Assert.Equal($"Databricks Runtime {dbrVersion}", version.ToString());
        }

        [Fact]
        public void UnreadableVersionTest()
        {
            var version = PlatformVersion.Parse("not json");

            Assert.True(version.SupportsProcedures);
            Assert.Equal("an unknown version", version.ToString());
        }

        [Fact]
        public async Task ListProceduresUnscopedTest()
        {
            var fake = new FakeApiClient().WithUpsertCustomer();

            var procedures = await Write.GetAvailableStoredProceduresAsync(fake, TestData.PatSettings());

            Assert.Equal("`workspace`.`augr_test`.`upsert_customer`", procedures.Single().GetId());
            Assert.Equal("Upsert a customer", procedures.Single().Comment);
            var call = fake.Calls.Single(c => c.Sql.Contains("information_schema.routines"));
            Assert.Contains("FROM system.information_schema.routines", call.Sql);
            Assert.Contains("routine_type = 'PROCEDURE'", call.Sql);
            Assert.Contains("routine_catalog NOT IN ('system', 'hive_metastore', '__databricks_internal')", call.Sql);
            Assert.Empty(call.Parameters);
        }

        [Fact]
        public async Task ListProceduresScopedTest()
        {
            var fake = new FakeApiClient().WithUpsertCustomer();
            var settings = TestData.PatSettings();
            settings.DiscoveryScope = new List<string> {"Workspace.Augr_Test", "workspace.other", "samples"};

            await Write.GetAvailableStoredProceduresAsync(fake, settings);

            var call = fake.Calls.Single(c => c.Sql.Contains("information_schema.routines"));
            Assert.Contains(
                "((routine_catalog = :c0 AND routine_schema IN (:c0s0, :c0s1)) OR routine_catalog = :c1)", call.Sql);
            Assert.Equal("workspace", call.Parameter("c0"));
            Assert.Equal("augr_test", call.Parameter("c0s0"));
            Assert.Equal("other", call.Parameter("c0s1"));
            Assert.Equal("samples", call.Parameter("c1"));
        }

        [Fact]
        public async Task OldRuntimeTest()
        {
            var fake = new FakeApiClient().WithUpsertCustomer("{\"dbr_version\":\"16.4.x-scala2.12\",\"dbsql_version\":null}");

            var e = await Assert.ThrowsAsync<Exception>(() =>
                Write.GetAvailableStoredProceduresAsync(fake, TestData.PatSettings()));

            Assert.Equal(
                "Writing needs stored procedures, which need Databricks Runtime 17.0 or later or Databricks SQL. The warehouse reports Databricks Runtime 16.4.x-scala2.12.",
                e.Message);
            Assert.DoesNotContain(fake.Calls, c => c.Sql.Contains("routines"));
        }

        [Fact]
        public async Task NoProceduresTest()
        {
            var fake = new FakeApiClient()
                .On("current_version()", StoredProcedureData.VersionColumns, new object[] {StoredProcedureData.SqlWarehouseVersion})
                .On("information_schema.routines", StoredProcedureData.RoutineColumns);
            var settings = TestData.PatSettings();
            settings.DiscoveryScope = new List<string> {"workspace.augr_test", "samples"};

            var e = await Assert.ThrowsAsync<Exception>(() => Write.GetAvailableStoredProceduresAsync(fake, settings));

            Assert.StartsWith("No stored procedures were found in the Discovery Scope (workspace.augr_test, samples).", e.Message);
            Assert.Contains("(the warehouse reports Databricks SQL 2026.49)", e.Message);
            Assert.Contains("USE CATALOG, USE SCHEMA and EXECUTE", e.Message);
        }

        [Fact]
        public async Task ListFailureTest()
        {
            var fake = new FakeApiClient()
                .Throw("current_version()", new DatabricksStatementException("boom", "s", "FAILED", null, null))
                .Throw("routines", new DatabricksStatementException("[TABLE_OR_VIEW_NOT_FOUND] routines", "s", "FAILED", null, null));

            var e = await Assert.ThrowsAsync<Exception>(() =>
                Write.GetAvailableStoredProceduresAsync(fake, TestData.PatSettings()));

            Assert.Equal(
                "Could not list stored procedures (the warehouse reports an unknown version): [TABLE_OR_VIEW_NOT_FOUND] routines",
                e.Message);
        }

        [Fact]
        public void ParseIdTest()
        {
            var procedure = Write.ParseStoredProcedureId("`workspace`.`augr_test`.`upsert_customer`");

            Assert.Equal("workspace", procedure.Catalog);
            Assert.Equal("augr_test", procedure.Schema);
            Assert.Equal("upsert_customer", procedure.Name);
            Assert.Throws<FormatException>(() => Write.ParseStoredProcedureId("augr_test.upsert_customer"));
            Assert.Throws<FormatException>(() => Write.ParseStoredProcedureId("`a`.`b"));
            Assert.Throws<FormatException>(() => Write.ParseStoredProcedureId(null));
        }

        [Fact]
        public void SchemaTest()
        {
            var parameters = UpsertCustomer().Parameters;
            parameters[1].Comment = "Customer name";
            parameters.Add(Param(6, "p_tags", "array<string>", "array()"));

            var (schema, errors) = Write.GetSchemaForStoredProcedure(Procedure, parameters);

            Assert.Empty(errors);
            Assert.Equal("`workspace`.`augr_test`.`upsert_customer`", schema.Id);
            Assert.Equal("`workspace`.`augr_test`.`upsert_customer`", schema.Query);
            Assert.Equal("workspace.augr_test.upsert_customer", schema.Name);
            Assert.Equal("Upsert a customer", schema.Description);
            Assert.Equal(Schema.Types.DataFlowDirection.Write, schema.DataFlowDirection);
            Assert.Equal(
                new[] {"p_customer_id", "p_name", "p_balance", "p_active", "p_signup_date", "p_updated_at", "p_tags"},
                schema.Properties.Select(p => p.Id));
            Assert.Equal(
                new[]
                {
                    PropertyType.Integer, PropertyType.String, PropertyType.Decimal, PropertyType.Bool,
                    PropertyType.Date, PropertyType.Datetime, PropertyType.Json
                },
                schema.Properties.Select(p => p.Type));
            Assert.Equal("decimal(18,2)", schema.Properties[2].TypeAtSource);
            Assert.Equal("Customer name", schema.Properties[1].Description);
            Assert.Equal("Optional; defaults to array().", schema.Properties[6].Description);
            Assert.Equal(2, (int) JObject.Parse(schema.Properties[2].PublisherMetaJson)["position"]);
        }

        [Fact]
        public void OutParameterTest()
        {
            var (schema, errors) = Write.GetSchemaForStoredProcedure(Procedure, new List<StoredProcedureParameter>
            {
                Param(0, "x", "int"),
                Param(1, "area", "int", mode: "OUT"),
                Param(2, "acc", "int", mode: "INOUT")
            });

            Assert.Null(schema);
            Assert.Equal(new[]
            {
                "Parameter area of workspace.augr_test.upsert_customer is an OUT parameter. Only procedures with IN parameters can be written to.",
                "Parameter acc of workspace.augr_test.upsert_customer is an INOUT parameter. Only procedures with IN parameters can be written to."
            }, errors);
        }

        [Fact]
        public void UnsupportedTypeTest()
        {
            var (schema, errors) = Write.GetSchemaForStoredProcedure(Procedure,
                new List<StoredProcedureParameter> {Param(0, "x", "int); DROP TABLE t; --")});

            Assert.Null(schema);
            Assert.Equal("Parameter x has type 'int); DROP TABLE t; --', which the plugin cannot pass a value to.",
                errors.Single());
        }

        [Theory]
        [InlineData("string", ":v0")]
        [InlineData("STRING", ":v0")]
        [InlineData("bigint", "CAST(:v0 AS bigint)")]
        [InlineData("decimal(18,2)", "CAST(:v0 AS decimal(18,2))")]
        [InlineData("varchar(10)", "CAST(:v0 AS varchar(10))")]
        [InlineData("timestamp", "CAST(:v0 AS timestamp)")]
        [InlineData("timestamp_ntz", "CAST(:v0 AS timestamp_ntz)")]
        [InlineData("interval day to second", "CAST(:v0 AS interval day to second)")]
        [InlineData("array<int>", "from_json(:v0, 'array<int>', map('mode', 'FAILFAST'))")]
        [InlineData("map<string,int>", "from_json(:v0, 'map<string,int>', map('mode', 'FAILFAST'))")]
        [InlineData("struct<x:int,`it's`:string>", "from_json(:v0, 'struct<x:int,`it\\'s`:string>', map('mode', 'FAILFAST'))")]
        [InlineData("variant", "parse_json(:v0)")]
        [InlineData("binary", "to_binary(:v0, 'base64')")]
        public void ArgumentExpressionTest(string type, string expected)
        {
            Assert.Equal(expected, Write.GetArgumentExpression(Param(0, "p", type), ":v0"));
        }

        [Fact]
        public void CallStatementTest()
        {
            var statement = Write.BuildCallStatement(UpsertCustomer(),
                "{\"p_customer_id\":7.0,\"p_name\":\"O'Brien\",\"p_balance\":12.345,\"p_active\":true,\"p_signup_date\":\"2026-01-15\",\"p_updated_at\":\"2026-12-18T10:00:00Z\"}");

            Assert.Equal(
                "CALL `workspace`.`augr_test`.`upsert_customer`(CAST(:v0 AS bigint), :v1, CAST(:v2 AS decimal(18,2)), CAST(:v3 AS boolean), CAST(:v4 AS date), CAST(:v5 AS timestamp))",
                statement.Sql);
            Assert.Equal(new[] {"7", "O'Brien", "12.345", "true", "2026-01-15", "2026-12-18T10:00:00Z"},
                statement.Parameters.Select(p => p.Value));
            Assert.All(statement.Parameters, p => Assert.Null(p.Type));
        }

        [Fact]
        public void CallStatementOrderTest()
        {
            // parameters are passed by position, so they follow the signature, not the record or the list
            var prepared = Prepared(Param(1, "b", "string"), Param(0, "a", "int"));

            var statement = Write.BuildCallStatement(prepared, "{\"b\":\"x\",\"a\":1}");

            Assert.Equal("CALL `workspace`.`augr_test`.`upsert_customer`(CAST(:v0 AS int), :v1)", statement.Sql);
            Assert.Equal(new[] {"1", "x"}, statement.Parameters.Select(p => p.Value));
        }

        [Fact]
        public void CallStatementNullsTest()
        {
            var statement = Write.BuildCallStatement(UpsertCustomer(),
                "{\"p_customer_id\":1,\"p_name\":\"\",\"p_balance\":\"\",\"p_active\":null,\"p_signup_date\":\" \",\"p_updated_at\":null}");

            // an empty string stays empty for a string parameter and becomes NULL for any other type
            Assert.Equal(new[] {"1", "", null, null, null, null}, statement.Parameters.Select(p => p.Value));
        }

        [Fact]
        public void CallStatementDefaultsTest()
        {
            var prepared = Prepared(Param(0, "a", "int"), Param(1, "d", "int", "7"), Param(2, "e", "string", "'dflt'"));

            var statement = Write.BuildCallStatement(prepared, "{\"a\":1,\"e\":\"given\"}");

            Assert.Equal("CALL `workspace`.`augr_test`.`upsert_customer`(CAST(:v0 AS int), (7), :v1)", statement.Sql);
            Assert.Equal(new[] {"1", "given"}, statement.Parameters.Select(p => p.Value));
        }

        [Fact]
        public void CallStatementMissingTest()
        {
            var e = Assert.Throws<Exception>(() => Write.BuildCallStatement(UpsertCustomer(), "{\"p_customer_id\":1}"));

            Assert.Equal(
                "The stored procedure workspace.augr_test.upsert_customer requires p_name, p_balance, p_active, p_signup_date, p_updated_at, which are not mapped on the job.",
                e.Message);

            e = Assert.Throws<Exception>(() => Write.BuildCallStatement(Prepared(Param(0, "a", "int")), ""));
            Assert.Equal(
                "The stored procedure workspace.augr_test.upsert_customer requires a, which is not mapped on the job.",
                e.Message);
        }

        [Fact]
        public void CallStatementMatchesCaseTest()
        {
            var statement = Write.BuildCallStatement(Prepared(Param(0, "p_name", "string")), "{\"P_Name\":\"x\"}");

            Assert.Equal("x", statement.Parameters.Single().Value);
        }

        [Fact]
        public void CallStatementComplexValuesTest()
        {
            var prepared = Prepared(Param(0, "s", "struct<x:int,y:string>"), Param(1, "a", "array<int>"),
                Param(2, "t", "string"), Param(3, "j", "variant"));

            var statement = Write.BuildCallStatement(prepared,
                "{\"s\":{\"x\":1,\"y\":\"z\"},\"a\":\"[1,2]\",\"t\":{\"k\":1.50},\"j\":[1,{\"q\":null}]}");

            // JSON values are sent as JSON text, decimals keeping their digits
            Assert.Equal(new[] {"{\"x\":1,\"y\":\"z\"}", "[1,2]", "{\"k\":1.50}", "[1,{\"q\":null}]"},
                statement.Parameters.Select(p => p.Value));
        }

        [Fact]
        public async Task PrepareTest()
        {
            var fake = new FakeApiClient().WithUpsertCustomer();
            var schema = new Schema
            {
                Id = "`Workspace`.`augr_test`.`upsert_customer`",
                Query = "`Workspace`.`augr_test`.`upsert_customer`",
                Properties = {new Property {Id = "p_name"}, new Property {Id = "gone"}}
            };

            var prepared = await Write.PrepareStoredProcedureWriteAsync(fake, schema);

            Assert.Equal("workspace.augr_test.upsert_customer", prepared.Procedure.GetDisplayName());
            Assert.Equal(6, prepared.Parameters.Count);
            Assert.Equal(5, prepared.Parameters[5].Position);
            Assert.Null(prepared.Parameters[0].Default);
            var routineCall = fake.Calls.Single(c => c.Sql.Contains("routines"));
            Assert.Equal("workspace", routineCall.Parameter("catalog"));
            Assert.Equal("upsert_customer", routineCall.Parameter("name"));
        }

        [Fact]
        public async Task PrepareNotFoundTest()
        {
            var fake = new FakeApiClient().On("information_schema.routines", StoredProcedureData.RoutineColumns);

            var e = await Assert.ThrowsAsync<Exception>(() =>
                Write.PrepareStoredProcedureWriteAsync(fake, new Schema {Id = "`a`.`b`.`c`"}));

            Assert.Equal(
                "The stored procedure a.b.c was not found. Check that it exists and that the credentials have USE CATALOG, USE SCHEMA and EXECUTE on it.",
                e.Message);
        }

        [Fact]
        public async Task PrepareOutParameterTest()
        {
            var fake = new FakeApiClient()
                .On("information_schema.routines", StoredProcedureData.RoutineColumns, StoredProcedureData.Routine())
                .On("information_schema.parameters", StoredProcedureData.ParameterColumns,
                    StoredProcedureData.Parameter(0, "area", "INT", "int", "OUT"));

            var e = await Assert.ThrowsAsync<Exception>(() =>
                Write.PrepareStoredProcedureWriteAsync(fake, new Schema {Id = "`workspace`.`augr_test`.`upsert_customer`"}));

            Assert.Equal(
                "Parameter area of workspace.augr_test.upsert_customer is an OUT parameter. Only procedures with IN parameters can be written to.",
                e.Message);
        }

        [Fact]
        public async Task WriteRecordTest()
        {
            var fake = new FakeApiClient()
                .Throw(c => c.HasValue("bad"),
                    new DatabricksStatementException("[CAST_INVALID_INPUT] The value 'bad' cannot be cast", "s", "FAILED", "22018", null))
                .On(sql => sql.StartsWith("CALL"), new (string, string)[0]);
            var prepared = Prepared(Param(0, "a", "int"));

            var ok = await Write.WriteRecordAsync(fake, prepared, new Record {RecordId = "r1", DataJson = "{\"a\":1}"});
            var bad = await Write.WriteRecordAsync(fake, prepared, new Record {RecordId = "r2", DataJson = "{\"a\":\"bad\"}"});
            var missing = await Write.WriteRecordAsync(fake, prepared, new Record {RecordId = "r3", DataJson = "{}"});

            Assert.Equal("", ok);
            Assert.Equal("[CAST_INVALID_INPUT] The value 'bad' cannot be cast", bad);
            Assert.Equal("The stored procedure workspace.augr_test.upsert_customer requires a, which is not mapped on the job.", missing);
            Assert.Equal(2, fake.Calls.Count);
            Assert.All(fake.Calls, c => Assert.False(c.Options.RetryOnConflict));
        }
    }
}
