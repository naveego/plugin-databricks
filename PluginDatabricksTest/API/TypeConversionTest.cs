using Aunalytics.Sdk.Plugins;
using PluginDatabricks.API.Utility;
using Xunit;

namespace PluginDatabricksTest.API
{
    public class TypeConversionTest
    {
        // raw values as the Statement Execution API returned them from a real warehouse
        [Theory]
        [InlineData("BOOLEAN", "true", true)]
        [InlineData("BOOLEAN", "false", false)]
        [InlineData("BYTE", "1", 1L)]
        [InlineData("SHORT", "2", 2L)]
        [InlineData("INT", "-3", -3L)]
        [InlineData("LONG", "9223372036854775807", long.MaxValue)]
        [InlineData("FLOAT", "1.5", 1.5)]
        [InlineData("DOUBLE", "2.25", 2.25)]
        [InlineData("DOUBLE", "1.0E-5", 0.00001)]
        [InlineData("DOUBLE", "NaN", double.NaN)]
        [InlineData("DECIMAL", "123.4500", "123.4500")]
        [InlineData("DATE", "2024-02-29", "2024-02-29")]
        [InlineData("TIMESTAMP", "2024-02-29T13:45:01.123Z", "2024-02-29T13:45:01.123Z")]
        [InlineData("TIMESTAMP_NTZ", "2024-02-29T13:45:01.123", "2024-02-29T13:45:01.123")]
        [InlineData("STRING", "héllo \"q\"", "héllo \"q\"")]
        [InlineData("BINARY", "AQL/", "AQL/")]
        [InlineData("ARRAY", "[\"1\",\"2\"]", "[\"1\",\"2\"]")]
        [InlineData("MAP", "{\"k\":\"1\"}", "{\"k\":\"1\"}")]
        [InlineData("STRUCT", "{\"a\":\"1\",\"b\":\"x\"}", "{\"a\":\"1\",\"b\":\"x\"}")]
        [InlineData("VARIANT", "{\"v\":[1,2]}", "{\"v\":[1,2]}")]
        [InlineData("INTERVAL", "INTERVAL '1' DAY", "INTERVAL '1' DAY")]
        [InlineData("int", "7", 7L)]
        [InlineData(null, "x", "x")]
        public void ConvertValueTest(string typeName, string raw, object expected)
        {
            Assert.Equal(expected, TypeConversion.ConvertValue(raw, typeName));
        }

        [Theory]
        [InlineData("BOOLEAN")]
        [InlineData("LONG")]
        [InlineData("STRING")]
        public void ConvertNullTest(string typeName)
        {
            Assert.Null(TypeConversion.ConvertValue(null, typeName));
        }

        [Theory]
        [InlineData("BOOLEAN", null, PropertyType.Bool)]
        [InlineData("BYTE", "tinyint", PropertyType.Integer)]
        [InlineData("SHORT", null, PropertyType.Integer)]
        [InlineData("INT", "int", PropertyType.Integer)]
        [InlineData("LONG", "bigint", PropertyType.Integer)]
        [InlineData("BIGINT", null, PropertyType.Integer)]
        [InlineData("FLOAT", null, PropertyType.Float)]
        [InlineData("DOUBLE", "double", PropertyType.Float)]
        [InlineData("DECIMAL", "decimal(18,2)", PropertyType.Decimal)]
        [InlineData("decimal(10,4)", null, PropertyType.Decimal)]
        [InlineData("DATE", "date", PropertyType.Date)]
        [InlineData("TIMESTAMP", "timestamp", PropertyType.Datetime)]
        [InlineData("TIMESTAMP_NTZ", null, PropertyType.Datetime)]
        [InlineData("STRING", "string", PropertyType.String)]
        [InlineData("STRING", "varchar(1024)", PropertyType.String)]
        [InlineData("STRING", "varchar(1025)", PropertyType.Text)]
        [InlineData("VARCHAR", "VARCHAR(5000)", PropertyType.Text)]
        [InlineData("CHAR", "char(10)", PropertyType.String)]
        [InlineData("BINARY", "binary", PropertyType.Blob)]
        [InlineData("ARRAY", "array<int>", PropertyType.Json)]
        [InlineData("MAP", "map<string,int>", PropertyType.Json)]
        [InlineData("STRUCT", "struct<a:int>", PropertyType.Json)]
        [InlineData("VARIANT", "variant", PropertyType.Json)]
        [InlineData("INTERVAL", "interval day", PropertyType.String)]
        [InlineData("GEOGRAPHY", null, PropertyType.String)]
        [InlineData(null, null, PropertyType.String)]
        public void GetPropertyTypeTest(string dataType, string fullDataType, PropertyType expected)
        {
            Assert.Equal(expected, TypeConversion.GetPropertyType(dataType, fullDataType));
        }

        [Theory]
        [InlineData(PropertyType.String, 5L, "5")]
        [InlineData(PropertyType.String, true, "true")]
        [InlineData(PropertyType.Text, 1.5, "1.5")]
        [InlineData(PropertyType.Decimal, "10.50", "10.50")]
        [InlineData(PropertyType.Integer, 5L, 5L)]
        [InlineData(PropertyType.Bool, true, true)]
        [InlineData(PropertyType.Json, "[1]", "[1]")]
        [InlineData(PropertyType.String, null, null)]
        public void FormatForPropertyTest(PropertyType type, object value, object expected)
        {
            Assert.Equal(expected, TypeConversion.FormatForProperty(value, type));
        }

        [Theory]
        [InlineData("BOOLEAN", "yes")]
        [InlineData("INT", "1.5")]
        [InlineData("LONG", "99999999999999999999")]
        [InlineData("DOUBLE", "abc")]
        public void ConvertUnparseableKeepsStringTest(string typeName, string raw)
        {
            Assert.Equal(raw, TypeConversion.ConvertValue(raw, typeName));
        }
    }
}
