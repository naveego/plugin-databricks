using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using Google.Protobuf.Collections;
using Newtonsoft.Json;
using PluginDatabricks.API.Discover;
using PluginDatabricks.API.Factory;
using PluginDatabricks.Helper;
using PluginDatabricksTest.TestHelpers;
using Xunit;

namespace PluginDatabricksTest.API
{
    public class DiscoverTest
    {
        private static readonly (string, string)[] MetadataColumns =
        {
            ("table_catalog", "STRING"), ("table_schema", "STRING"), ("table_name", "STRING"),
            ("table_comment", "STRING"), ("column_name", "STRING"), ("data_type", "STRING"),
            ("full_data_type", "STRING"), ("is_nullable", "STRING"), ("column_comment", "STRING"),
            ("is_key", "INT")
        };

        private static object[] Meta(string schema, string table, string column = null, string dataType = null,
            string fullDataType = null, string nullable = "YES", long isKey = 0, string tableComment = null,
            string columnComment = null, string catalog = "main")
        {
            return new object[]
            {
                catalog, schema, table, tableComment, column, dataType, fullDataType,
                column == null ? null : nullable, columnComment, isKey
            };
        }

        private static Settings Settings(params string[] scope)
        {
            var settings = TestData.PatSettings();
            settings.DiscoveryScope = scope.ToList();
            return settings;
        }

        #region Scope

        [Fact]
        public async Task UnscopedListsCatalogsTest()
        {
            var client = new FakeApiClient()
                .On("information_schema.catalogs", new[] {("catalog_name", "STRING")}, new object[] {"main"},
                    new object[] {"samples"});

            var scopes = await Discover.GetCatalogsInScopeAsync(client, Settings());

            Assert.Equal(new[] {"main", "samples"}, scopes.Select(s => s.Catalog));
            Assert.All(scopes, s => Assert.Null(s.Schemas));
            Assert.Contains("NOT IN ('system', 'hive_metastore', '__databricks_internal')", client.Calls.Single().Sql);
        }

        [Fact]
        public async Task ScopeGroupsByCatalogTest()
        {
            var client = new FakeApiClient();

            var scopes = await Discover.GetCatalogsInScopeAsync(client,
                Settings("Sales.CRM", "sales.finance", "sales.crm", "MAIN", "main.ignored", "`odd.cat`.x"));

            Assert.Empty(client.Calls);
            Assert.Equal(3, scopes.Count);
            Assert.Equal("sales", scopes[0].Catalog);
            Assert.Equal(new[] {"crm", "finance"}, scopes[0].Schemas);
            Assert.Equal("main", scopes[1].Catalog);
            Assert.Null(scopes[1].Schemas);
            Assert.Equal("odd.cat", scopes[2].Catalog);
            Assert.Equal(new[] {"x"}, scopes[2].Schemas);
        }

        #endregion

        #region Discover all

        [Fact]
        public async Task GetSchemasBuildsPropertiesTest()
        {
            var client = new FakeApiClient().On("information_schema.tables", MetadataColumns,
                Meta("crm", "customers", "id", "LONG", "bigint", "NO", 1, "All customers", "Customer key"),
                Meta("crm", "customers", "name", "STRING", "string"),
                Meta("crm", "customers", "notes", "STRING", "varchar(5000)"),
                Meta("crm", "customers", "balance", "DECIMAL", "decimal(18,2)"),
                Meta("crm", "customers", "tags", "ARRAY", "array<string>"),
                Meta("crm", "orders", "order id", "INT", "int"));

            var schemas = await Discover.GetSchemasAsync(client, "main", null, null, default);

            Assert.Equal(2, schemas.Count);
            var customers = schemas[0];
            Assert.Equal("`main`.`crm`.`customers`", customers.Id);
            Assert.Equal("main.crm.customers", customers.Name);
            Assert.Equal("All customers", customers.Description);
            Assert.Equal(Schema.Types.DataFlowDirection.Read, customers.DataFlowDirection);
            Assert.Equal(Count.Types.Kind.Unavailable, customers.Count.Kind);
            Assert.Equal("", customers.Query);

            var id = customers.Properties[0];
            Assert.Equal("`id`", id.Id);
            Assert.Equal("id", id.Name);
            Assert.Equal("Customer key", id.Description);
            Assert.Equal(PropertyType.Integer, id.Type);
            Assert.Equal("bigint", id.TypeAtSource);
            Assert.True(id.IsKey);
            Assert.False(id.IsNullable);

            Assert.Equal(
                new[] {PropertyType.Integer, PropertyType.String, PropertyType.Text, PropertyType.Decimal, PropertyType.Json},
                customers.Properties.Select(p => p.Type));
            Assert.All(customers.Properties.Skip(1), p => Assert.False(p.IsKey));
            Assert.All(customers.Properties.Skip(1), p => Assert.True(p.IsNullable));

            Assert.Equal("`order id`", schemas[1].Properties.Single().Id);
        }

        [Fact]
        public async Task GetSchemasQueryTest()
        {
            var client = new FakeApiClient().On("information_schema.tables", MetadataColumns);

            await Discover.GetSchemasAsync(client, "my`cat", null, null, default);

            var call = client.Calls.Single();
            Assert.Contains("FROM `my``cat`.information_schema.tables t", call.Sql);
            Assert.Contains("WHERE t.table_schema <> 'information_schema'\nORDER BY", call.Sql.Replace("\r", ""));
            Assert.Empty(call.Parameters);
            Assert.Equal(Disposition.ExternalLinks, call.Options.Disposition);
        }

        [Fact]
        public async Task GetSchemasFiltersTest()
        {
            var client = new FakeApiClient().On("information_schema.tables", MetadataColumns);

            await Discover.GetSchemasAsync(client, "main", new[] {"crm", "finance"}, "orders", default);

            var call = client.Calls.Single();
            Assert.Contains("AND t.table_schema IN (:s0, :s1)", call.Sql);
            Assert.Contains("AND t.table_name = :t", call.Sql);
            Assert.Equal("crm", call.Parameter("s0"));
            Assert.Equal("finance", call.Parameter("s1"));
            Assert.Equal("orders", call.Parameter("t"));
            Assert.Equal(Disposition.Inline, call.Options.Disposition);
        }

        [Fact]
        public async Task TablesWithoutColumnsUseLimitZeroTest()
        {
            var client = new FakeApiClient()
                .On("information_schema.tables", MetadataColumns,
                    Meta("tpch", "nation", "n_nationkey", "LONG", "bigint"),
                    Meta("tpch", "customer"),
                    Meta("tpch", "broken"))
                .On("SELECT * FROM `main`.`tpch`.`customer` LIMIT 0",
                    new[] {("c_custkey", "LONG"), ("c_acctbal", "decimal(18,2)"), ("c_custkey", "LONG")})
                .Throw("`broken` LIMIT 0", new DatabricksStatementException("no access", "x", "FAILED", "PERMISSION_DENIED", null));

            var schemas = await Discover.GetSchemasAsync(client, "main", null, null, default);

            Assert.Single(schemas[0].Properties);

            var customer = schemas[1];
            Assert.Equal(new[] {"`c_custkey`", "`c_acctbal`", "`c_custkey_1`"}, customer.Properties.Select(p => p.Id));
            Assert.Equal(new[] {PropertyType.Integer, PropertyType.Decimal, PropertyType.Integer},
                customer.Properties.Select(p => p.Type));
            Assert.Equal("decimal(18,2)", customer.Properties[1].TypeAtSource);
            Assert.All(customer.Properties, p => Assert.True(p.IsNullable));
            Assert.Empty(customer.Errors);

            var broken = schemas[2];
            Assert.Empty(broken.Properties);
            Assert.Equal("Could not read the columns of main.tpch.broken: no access", broken.Errors.Single());
        }

        [Fact]
        public async Task GetAllSchemasSkipsFailingCatalogTest()
        {
            var client = new FakeApiClient()
                .On("information_schema.catalogs", new[] {("catalog_name", "STRING")},
                    new object[] {"broken"}, new object[] {"main"})
                .Throw("FROM `broken`.information_schema.tables",
                    new DatabricksStatementException("catalog unavailable", "x", "FAILED", "BAD_REQUEST", null))
                .On("FROM `main`.information_schema.tables", MetadataColumns, Meta("crm", "customers", "id", "LONG", "bigint"));

            var schemas = await Discover.GetAllSchemas(client, Settings()).ToListAsync();

            Assert.Equal("`main`.`crm`.`customers`", schemas.Single().Id);
        }

        [Fact]
        public async Task GetAllSchemasUsesScopeTest()
        {
            var client = new FakeApiClient()
                .On("FROM `sales`.information_schema.tables", MetadataColumns, Meta("crm", "customers", "id", "LONG", "bigint", catalog: "sales"));

            var schemas = await Discover.GetAllSchemas(client, Settings("sales.crm")).ToListAsync();

            Assert.Single(schemas);
            var call = client.Calls.Single();
            Assert.Equal("crm", call.Parameter("s0"));
        }

        #endregion

        #region Refresh

        private static RepeatedField<Schema> ToRefresh(params Schema[] schemas)
        {
            var field = new RepeatedField<Schema>();
            field.AddRange(schemas);
            return field;
        }

        [Fact]
        public async Task RefreshTableTest()
        {
            var client = new FakeApiClient()
                .On("information_schema.tables", MetadataColumns,
                    Meta("crm", "customers", "id", "LONG", "bigint", tableComment: "Customers"),
                    Meta("crm", "customers", "name", "STRING", "string"))
                .On("SELECT * FROM `main`.`CRM`.`Customers` LIMIT 2", new[] {("id", "LONG"), ("name", "STRING")},
                    new object[] {1L, "a"}, new object[] {2L, "b"})
                .On("SELECT COUNT(*) AS c FROM `main`.`CRM`.`Customers`", new[] {("c", "LONG")}, new object[] {42L});
            var schema = new Schema
            {
                Id = "`main`.`CRM`.`Customers`", Name = "customers",
                Properties = {new Property {Id = "`old`", Name = "old"}},
                Errors = {"old error"}
            };

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 2).ToListAsync()).Single();

            Assert.Same(schema, refreshed);
            Assert.Equal("customers", refreshed.Name);
            Assert.Equal("Customers", refreshed.Description);
            Assert.Equal(new[] {"`id`", "`name`"}, refreshed.Properties.Select(p => p.Id));
            Assert.Empty(refreshed.Errors);
            Assert.Equal(2, refreshed.Sample.Count);
            Assert.Equal("{\"`id`\":1,\"`name`\":\"a\"}", refreshed.Sample[0].DataJson);
            Assert.Equal(Count.Types.Kind.Exact, refreshed.Count.Kind);
            Assert.Equal(42, refreshed.Count.Value);

            // information_schema is searched in lowercase, as Unity Catalog stores names; the
            // sample and count keep the ID's casing, which Databricks matches case-insensitively
            var metadataCall = client.Calls[0];
            Assert.Equal("crm", metadataCall.Parameter("s0"));
            Assert.Equal("customers", metadataCall.Parameter("t"));
        }

        [Fact]
        public async Task RefreshTableNotFoundTest()
        {
            var client = new FakeApiClient().On("information_schema.tables", MetadataColumns);
            var schema = new Schema {Id = "`main`.`crm`.`gone`", Name = "gone"};

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 5).ToListAsync()).Single();

            Assert.Equal("Table main.crm.gone was not found, or the credentials cannot access it.", refreshed.Errors.Single());
            Assert.Equal(Count.Types.Kind.Unavailable, refreshed.Count.Kind);
        }

        [Fact]
        public async Task RefreshInvalidIdTest()
        {
            var client = new FakeApiClient();
            var schema = new Schema {Id = "customers", Name = "customers"};

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 5).ToListAsync()).Single();

            Assert.Equal("'customers' is not a table name in the form catalog.schema.table.", refreshed.Errors.Single());
            Assert.Empty(client.Calls);
        }

        [Fact]
        public async Task RefreshTableSampleAndCountFailuresTest()
        {
            var client = new FakeApiClient()
                .On("information_schema.tables", MetadataColumns, Meta("crm", "customers", "id", "LONG", "bigint"))
                .Throw("LIMIT 5", new DatabricksStatementException("no SELECT", "x", "FAILED", "PERMISSION_DENIED", null))
                .Throw("COUNT(*)", new DatabricksStatementException("no SELECT", "x", "FAILED", "PERMISSION_DENIED", null));
            var schema = new Schema {Id = "`main`.`crm`.`customers`", Name = "customers"};

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 5).ToListAsync()).Single();

            Assert.Single(refreshed.Properties);
            Assert.Equal("Could not read a sample: no SELECT", refreshed.Errors.Single());
            Assert.Equal(Count.Types.Kind.Unavailable, refreshed.Count.Kind);
        }

        [Fact]
        public async Task RefreshTableNoSampleTest()
        {
            var client = new FakeApiClient()
                .On("information_schema.tables", MetadataColumns, Meta("crm", "customers", "id", "LONG", "bigint"))
                .On("COUNT(*)", new[] {("c", "LONG")}, new object[] {3L});
            var schema = new Schema {Id = "`main`.`crm`.`customers`", Name = "customers"};

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 0).ToListAsync()).Single();

            Assert.Empty(refreshed.Sample);
            Assert.Equal(3, refreshed.Count.Value);
            Assert.DoesNotContain(client.Calls, c => c.Sql.Contains("LIMIT"));
        }

        [Fact]
        public async Task RefreshQueryTest()
        {
            var client = new FakeApiClient()
                .On("SELECT * FROM (SELECT a, a, b FROM t) AS q LIMIT 2",
                    new[] {("a", "INT"), ("a", "INT"), ("b", "decimal(10,2)")},
                    new object[] {1L, 1L, "1.50"}, new object[] {2L, 2L, "2.50"})
                .On("SELECT COUNT(*) AS c FROM (SELECT a, a, b FROM t) AS q", new[] {("c", "LONG")}, new object[] {10L});
            var schema = new Schema {Id = "custom", Name = "custom", Query = "SELECT a, a, b FROM t ; "};

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 2).ToListAsync()).Single();

            Assert.Equal(new[] {"`a`", "`a_1`", "`b`"}, refreshed.Properties.Select(p => p.Id));
            Assert.Equal(new[] {PropertyType.Integer, PropertyType.Integer, PropertyType.Decimal},
                refreshed.Properties.Select(p => p.Type));
            Assert.Equal("decimal(10,2)", refreshed.Properties[2].TypeAtSource);
            Assert.Equal(2, refreshed.Sample.Count);
            Assert.Equal("{\"`a`\":1,\"`a_1`\":1,\"`b`\":\"1.50\"}", refreshed.Sample[0].DataJson);
            Assert.Equal(10, refreshed.Count.Value);
            Assert.Equal("SELECT a, a, b FROM t ; ", refreshed.Query);
        }

        [Fact]
        public async Task RefreshUnwrappableQueryTest()
        {
            var client = new FakeApiClient()
                .Throw("SELECT * FROM (SHOW TABLES) AS q", new DatabricksStatementException("PARSE_SYNTAX_ERROR", "x", "FAILED", "BAD_REQUEST", "42601"))
                .On(sql => sql == "SHOW TABLES", new[] {("tableName", "STRING")},
                    new object[] {"a"}, new object[] {"b"})
                .Throw("COUNT(*)", new DatabricksStatementException("PARSE_SYNTAX_ERROR", "x", "FAILED", "BAD_REQUEST", "42601"));
            var schema = new Schema {Id = "tables", Name = "tables", Query = "SHOW TABLES"};

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 5).ToListAsync()).Single();

            Assert.Empty(refreshed.Errors);
            Assert.Equal("`tableName`", refreshed.Properties.Single().Id);
            Assert.Equal(2, refreshed.Sample.Count);
            Assert.Equal(Count.Types.Kind.Unavailable, refreshed.Count.Kind);
            Assert.Equal(5, client.Calls.Single(c => c.Sql == "SHOW TABLES").Options.RowLimit);
        }

        [Fact]
        public async Task RefreshFailedQueryTest()
        {
            var client = new FakeApiClient()
                .Throw("FROM missing", new DatabricksStatementException("[TABLE_OR_VIEW_NOT_FOUND] missing", "x", "FAILED", "BAD_REQUEST", "42P01"));
            var schema = new Schema {Id = "custom", Name = "custom", Query = "SELECT * FROM missing"};

            var refreshed = (await Discover.GetRefreshSchemas(client, ToRefresh(schema), 5).ToListAsync()).Single();

            Assert.Equal("[TABLE_OR_VIEW_NOT_FOUND] missing", refreshed.Errors.Single());
            Assert.Equal(Count.Types.Kind.Unavailable, refreshed.Count.Kind);
        }

        #endregion

        #region Count

        [Fact]
        public async Task CountOverflowIsEstimateTest()
        {
            var client = new FakeApiClient().On("COUNT(*)", new[] {("c", "LONG")}, new object[] {3_000_000_000L});

            var count = await Discover.GetCountOfRecords(client, new Schema {Id = "`a`.`b`.`c`"});

            Assert.Equal(Count.Types.Kind.Estimate, count.Kind);
            Assert.Equal(int.MaxValue, count.Value);
        }

        [Fact]
        public async Task CountRequotesTableNameTest()
        {
            var client = new FakeApiClient().On("COUNT(*)", new[] {("c", "LONG")}, new object[] {1L});

            await Discover.GetCountOfRecords(client, new Schema {Id = "main . crm . `odd``name`"});

            Assert.Equal("SELECT COUNT(*) AS c FROM `main`.`crm`.`odd``name`", client.Calls.Single().Sql);
        }

        #endregion

        #region Related entities

        private static readonly (string, string)[] RelatedColumns =
        {
            ("direction", "STRING"), ("constraint_catalog", "STRING"), ("constraint_schema", "STRING"),
            ("constraint_name", "STRING"), ("source_column", "STRING"), ("foreign_catalog", "STRING"),
            ("foreign_schema", "STRING"), ("foreign_table", "STRING"), ("foreign_column", "STRING"),
            ("position", "INT")
        };

        [Fact]
        public async Task RelatedEntitiesTest()
        {
            var client = new FakeApiClient().On("referential_constraints", RelatedColumns,
                new object[] {"IN", "main", "crm", "fk_lines_order", "order_id", "main", "crm", "order_lines", "order_id", 1L},
                new object[] {"OUT", "main", "crm", "fk_orders_customer", "customer_id", "main", "crm", "customers", "id", 1L},
                new object[] {"OUT", "main", "crm", "fk_orders_region", "region", "other", "geo", "regions", "region", 1L},
                new object[] {"OUT", "main", "crm", "fk_orders_region", "country", "other", "geo", "regions", "country", 2L});
            var schemas = new RepeatedField<Schema>
            {
                new Schema {Id = "`main`.`crm`.`orders`", Name = "orders"},
                new Schema {Id = "custom", Name = "custom", Query = "SELECT 1"}
            };

            var entities = await Discover.GetAllRelatedEntities(client, schemas).ToListAsync();

            Assert.Equal(3, entities.Count);
            Assert.All(entities, e => Assert.Equal("`main`.`crm`.`orders`", e.SchemaId));
            Assert.All(entities, e => Assert.Equal("`main`.`crm`.`orders`", e.SourceResource));

            Assert.Equal("`order_id`", entities[0].SourceColumn);
            Assert.Equal("`main`.`crm`.`order_lines`", entities[0].ForeignResource);
            Assert.Equal("`order_id`", entities[0].ForeignColumn);
            Assert.Equal(Discover.RelationshipReferencedBy, entities[0].RelationshipName);

            Assert.Equal("`customer_id`", entities[1].SourceColumn);
            Assert.Equal("`main`.`crm`.`customers`", entities[1].ForeignResource);
            Assert.Equal(Discover.RelationshipForeignKey, entities[1].RelationshipName);

            Assert.Equal("`region`, `country`", entities[2].SourceColumn);
            Assert.Equal("`other`.`geo`.`regions`", entities[2].ForeignResource);
            Assert.Equal("`region`, `country`", entities[2].ForeignColumn);
            Assert.Equal(Discover.RelationshipMultipartForeignKey, entities[2].RelationshipName);

            // only the table schema is looked up
            var call = client.Calls.Single();
            Assert.Equal("main", call.Parameter("c"));
            Assert.Equal("crm", call.Parameter("s"));
            Assert.Equal("orders", call.Parameter("t"));
        }

        [Fact]
        public async Task RelatedEntitiesSkipsFailuresTest()
        {
            var client = new FakeApiClient().Throw("referential_constraints",
                new DatabricksStatementException("no access", "x", "FAILED", "PERMISSION_DENIED", null));
            var schemas = new RepeatedField<Schema> {new Schema {Id = "`main`.`crm`.`orders`", Name = "orders"}};

            Assert.Empty(await Discover.GetAllRelatedEntities(client, schemas).ToListAsync());
        }

        #endregion
    }
}
