using System;
using System.Collections.Generic;
using PluginDatabricks.API.Utility;
using Xunit;

namespace PluginDatabricksTest.API
{
    public class UtilityTest
    {
        [Theory]
        [InlineData("customers", "`customers`")]
        [InlineData("my table", "`my table`")]
        [InlineData("a`b", "`a``b`")]
        [InlineData("``", "``````")]
        public void GetSafeNameTest(string input, string expected)
        {
            Assert.Equal(expected, Utility.GetSafeName(input));
        }

        public static IEnumerable<object[]> SplitIdentifierCases()
        {
            yield return new object[] {"main", new[] {"main"}};
            yield return new object[] {"main.sales", new[] {"main", "sales"}};
            yield return new object[] {"main.sales.customers", new[] {"main", "sales", "customers"}};
            yield return new object[] {" main . sales ", new[] {"main", "sales"}};
            yield return new object[] {"`my.catalog`.`sch`", new[] {"my.catalog", "sch"}};
            yield return new object[] {"`a``b`.c", new[] {"a`b", "c"}};
            yield return new object[] {"`my table`", new[] {"my table"}};
            yield return new object[] {"` padded `", new[] {" padded "}};
            yield return new object[] {"`main` . `sales`", new[] {"main", "sales"}};
        }

        [Theory]
        [MemberData(nameof(SplitIdentifierCases))]
        public void SplitIdentifierTest(string input, string[] expected)
        {
            Assert.Equal(expected, Utility.SplitIdentifier(input));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        [InlineData("a..b")]
        [InlineData(".a")]
        [InlineData("a.")]
        [InlineData("``")]
        [InlineData("`unterminated")]
        [InlineData("`a`b")]
        [InlineData("a`b")]
        public void SplitIdentifierInvalidTest(string input)
        {
            Assert.Throws<FormatException>(() => Utility.SplitIdentifier(input));
        }

        [Fact]
        public void SafeNameRoundTripTest()
        {
            var names = new[] {"cat.with.dots", "sch`tick", "plain"};

            var joined = string.Join(".", Array.ConvertAll(names, Utility.GetSafeName));

            Assert.Equal(names, Utility.SplitIdentifier(joined));
        }

        [Fact]
        public void ParseTableNameTest()
        {
            var name = Utility.ParseTableName("`main`.`my schema`.`a``b`");

            Assert.Equal("main", name.Catalog);
            Assert.Equal("my schema", name.Schema);
            Assert.Equal("a`b", name.Table);
            Assert.Equal("`main`.`my schema`.`a``b`", name.GetSafeName());
            Assert.Equal("main.my schema.a`b", name.GetDisplayName());
        }

        [Theory]
        [InlineData("customers")]
        [InlineData("crm.customers")]
        [InlineData("a.b.c.d")]
        public void ParseTableNameInvalidTest(string id)
        {
            var e = Assert.Throws<FormatException>(() => Utility.ParseTableName(id));

            Assert.Equal($"'{id}' is not a table name in the form catalog.schema.table.", e.Message);
        }

        [Fact]
        public void GetUniqueColumnNamesTest()
        {
            var names = Utility.GetUniqueColumnNames(new[] {"a", "A", "a_1", "a", "", null, "b"});

            Assert.Equal(new[] {"a", "A_1", "a_1_1", "a_2", "UNKNOWN_0", "UNKNOWN_1", "b"}, names);
        }

        [Theory]
        [InlineData("SELECT 1", "SELECT 1")]
        [InlineData("  SELECT 1 ;  \n", "SELECT 1")]
        [InlineData("SELECT 1;;", "SELECT 1")]
        [InlineData("SELECT ';' AS x;", "SELECT ';' AS x")]
        [InlineData(null, "")]
        public void CleanQueryTest(string query, string expected)
        {
            Assert.Equal(expected, Utility.CleanQuery(query));
        }

        [Fact]
        public void DiscoveryScopeParseTest()
        {
            var scope = DiscoveryScope.Parse(new[] {"main", " ", null, "`sales.eu`.crm"});

            Assert.Equal(2, scope.Count);
            Assert.Equal("main", scope[0].Catalog);
            Assert.Null(scope[0].Schema);
            Assert.Equal("sales.eu", scope[1].Catalog);
            Assert.Equal("crm", scope[1].Schema);
        }

        [Fact]
        public void DiscoveryScopeParseNullTest()
        {
            Assert.Empty(DiscoveryScope.Parse(null));
        }

        [Fact]
        public void DiscoveryScopeParseInvalidTest()
        {
            var e = Assert.Throws<FormatException>(() => DiscoveryScope.Parse(new[] {"main..crm"}));

            Assert.Equal("Discovery Scope entry 'main..crm' is not valid: 'main..crm' has an empty part.", e.Message);
        }
    }
}
