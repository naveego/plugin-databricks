using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using PluginDatabricks.API.Utility;
using Xunit;

namespace PluginDatabricksTest.API
{
    public class JsonRowReaderTest
    {
        private static Stream ToStream(string json)
        {
            return new MemoryStream(Encoding.UTF8.GetBytes(json));
        }

        [Fact]
        public async Task ReadsRowsTest()
        {
            var rows = await JsonRowReader.ReadRowsAsync(ToStream(
                "[[\"1\",\"a\",null],[\"2\",\"2024-02-29T13:45:01.123Z\",\"[\\\"x\\\"]\"]]")).ToListAsync();

            Assert.Equal(2, rows.Count);
            Assert.Equal(new[] {"1", "a", null}, rows[0]);
            Assert.Equal(new[] {"2", "2024-02-29T13:45:01.123Z", "[\"x\"]"}, rows[1]);
        }

        [Fact]
        public async Task ReadsEmptyTest()
        {
            Assert.Empty(await JsonRowReader.ReadRowsAsync(ToStream("[]")).ToListAsync());
            Assert.Empty(await JsonRowReader.ReadRowsAsync(ToStream("")).ToListAsync());
        }

        [Fact]
        public async Task KeepsUnexpectedTokensAsTextTest()
        {
            var rows = await JsonRowReader.ReadRowsAsync(ToStream("[[1, 2.50, true, {\"a\":[1]}, [1,2]]]"))
                .ToListAsync();

            Assert.Equal(new[] {"1", "2.50", "True", "{\"a\":[1]}", "[1,2]"}, rows.Single());
        }

        [Theory]
        [InlineData("{\"rows\":[]}")]
        [InlineData("[\"not a row\"]")]
        public async Task RejectsOtherShapesTest(string json)
        {
            await Assert.ThrowsAsync<FormatException>(() => JsonRowReader.ReadRowsAsync(ToStream(json)).ToListAsync().AsTask());
        }
    }
}
