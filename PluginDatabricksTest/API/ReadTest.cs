using System;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Read;
using PluginDatabricksTest.TestHelpers;
using Xunit;
using Record = Aunalytics.Sdk.Plugins.Record;

namespace PluginDatabricksTest.API
{
    public class ReadTest
    {
        private static Schema TableSchema()
        {
            return new Schema
            {
                Id = "`main`.`crm`.`customers`",
                Name = "main.crm.customers",
                Properties =
                {
                    new Property {Id = "`id`", Name = "id", Type = PropertyType.Integer},
                    new Property {Id = "`name`", Name = "name", Type = PropertyType.String},
                    new Property {Id = "`balance`", Name = "balance", Type = PropertyType.Decimal},
                    new Property {Id = "`active`", Name = "active", Type = PropertyType.Bool}
                }
            };
        }

        private static readonly (string, string)[] TableColumns =
            {("id", "LONG"), ("name", "STRING"), ("balance", "DECIMAL"), ("active", "BOOLEAN")};

        [Theory]
        [InlineData(0, "SELECT * FROM `main`.`crm`.`customers`")]
        [InlineData(10, "SELECT * FROM `main`.`crm`.`customers` LIMIT 10")]
        public void GetReadQueryTableTest(long limit, string expected)
        {
            Assert.Equal(expected, Read.GetReadQuery(TableSchema(), limit));
        }

        [Fact]
        public void GetReadQueryRequotesTableTest()
        {
            // an ID can only ever name a table
            var schema = new Schema {Id = "main.crm.`x; DROP TABLE y`"};

            Assert.Equal("SELECT * FROM `main`.`crm`.`x; DROP TABLE y`", Read.GetReadQuery(schema));
        }

        [Fact]
        public void GetReadQueryRejectsNonTableIdTest()
        {
            Assert.Throws<FormatException>(() => Read.GetReadQuery(new Schema {Id = "customers"}));
        }

        [Fact]
        public void GetReadQueryUserQueryTest()
        {
            var schema = new Schema {Id = "custom", Query = "  SELECT 1;\n"};

            Assert.Equal("SELECT 1", Read.GetReadQuery(schema, 10));
        }

        [Fact]
        public async Task ReadTableTest()
        {
            var client = new FakeApiClient().On("SELECT * FROM `main`.`crm`.`customers`", TableColumns,
                new object[] {1L, "Ann", "10.50", true},
                new object[] {2L, null, null, false});

            var records = await Read.ReadRecords(client, TableSchema(), 0).ToListAsync();

            Assert.Equal(2, records.Count);
            Assert.All(records, r => Assert.Equal(Record.Types.Action.Upsert, r.Action));
            Assert.Equal("{\"`id`\":1,\"`name`\":\"Ann\",\"`balance`\":\"10.50\",\"`active`\":true}", records[0].DataJson);
            Assert.Equal("{\"`id`\":2,\"`name`\":null,\"`balance`\":null,\"`active`\":false}", records[1].DataJson);

            var call = client.Calls.Single();
            Assert.Equal(Disposition.ExternalLinks, call.Options.Disposition);
            Assert.Null(call.Options.RowLimit);
        }

        [Theory]
        [InlineData(100, Disposition.Inline)]
        [InlineData(Read.MaxInlineRows, Disposition.Inline)]
        [InlineData(Read.MaxInlineRows + 1, Disposition.ExternalLinks)]
        public async Task ReadLimitTest(long limit, Disposition expected)
        {
            var client = new FakeApiClient().On("SELECT", TableColumns);

            await Read.ReadRecords(client, TableSchema(), limit).ToListAsync();

            var call = client.Calls.Single();
            Assert.Equal(expected, call.Options.Disposition);
            Assert.Equal(limit, call.Options.RowLimit);
        }

        [Fact]
        public async Task ReadMapsColumnsByNameTest()
        {
            // columns in a different order, an extra column, and a missing one
            var client = new FakeApiClient().On("SELECT", new[] {("active", "BOOLEAN"), ("extra", "INT"), ("id", "LONG"), ("name", "STRING")},
                new object[] {true, 9L, 1L, "Ann"});

            var record = (await Read.ReadRecords(client, TableSchema(), 0).ToListAsync()).Single();

            Assert.Equal("{\"`id`\":1,\"`name`\":\"Ann\",\"`balance`\":null,\"`active`\":true}", record.DataJson);
        }

        [Fact]
        public async Task ReadMatchesBareAndCaseDifferentIdsTest()
        {
            var schema = new Schema
            {
                Id = "custom", Query = "SELECT 1",
                Properties =
                {
                    new Property {Id = "ID", Name = "ID", Type = PropertyType.Integer},
                    new Property {Id = "label", Name = "Label", Type = PropertyType.String}
                }
            };
            var client = new FakeApiClient().On("SELECT", new[] {("id", "LONG"), ("Label", "STRING")},
                new object[] {1L, "x"});

            var record = (await Read.ReadRecords(client, schema, 0).ToListAsync()).Single();

            Assert.Equal("{\"ID\":1,\"label\":\"x\"}", record.DataJson);
        }

        [Fact]
        public async Task ReadDuplicateColumnsTest()
        {
            var schema = new Schema
            {
                Id = "custom", Query = "SELECT a, a",
                Properties =
                {
                    new Property {Id = "`a`", Name = "a", Type = PropertyType.Integer},
                    new Property {Id = "`a_1`", Name = "a_1", Type = PropertyType.Integer}
                }
            };
            var client = new FakeApiClient().On("SELECT", new[] {("a", "LONG"), ("a", "LONG")}, new object[] {1L, 2L});

            var record = (await Read.ReadRecords(client, schema, 0).ToListAsync()).Single();

            Assert.Equal("{\"`a`\":1,\"`a_1`\":2}", record.DataJson);
        }

        [Fact]
        public async Task ReadStringPropertiesFromOtherTypesTest()
        {
            // a property typed String gets a string even when the column type changed
            var schema = new Schema
            {
                Id = "`a`.`b`.`c`",
                Properties =
                {
                    new Property {Id = "`n`", Name = "n", Type = PropertyType.String},
                    new Property {Id = "`f`", Name = "f", Type = PropertyType.Text},
                    new Property {Id = "`b`", Name = "b", Type = PropertyType.String}
                }
            };
            var client = new FakeApiClient().On("SELECT", new[] {("n", "LONG"), ("f", "DOUBLE"), ("b", "BOOLEAN")},
                new object[] {5L, 1.5, true});

            var record = (await Read.ReadRecords(client, schema, 0).ToListAsync()).Single();

            Assert.Equal("{\"`n`\":\"5\",\"`f`\":\"1.5\",\"`b`\":\"true\"}", record.DataJson);
        }
    }
}
