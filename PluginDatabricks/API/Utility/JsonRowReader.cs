using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PluginDatabricks.API.Utility
{
    public static class JsonRowReader
    {
        /// <summary>
        /// Streams the rows of a JSON_ARRAY result body, [[v, v, ...], [v, v, ...], ...], one row at
        /// a time, so a large external chunk is never held in memory at once. Values are strings or null.
        /// </summary>
        /// <param name="stream"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public static async IAsyncEnumerable<List<string>> ReadRowsAsync(Stream stream,
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            using var textReader = new StreamReader(stream);
            using var reader = new JsonTextReader(textReader)
            {
                // keep values exactly as sent, e.g. timestamps stay strings
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Decimal
            };

            if (!await reader.ReadAsync(cancellationToken))
            {
                yield break;
            }

            if (reader.TokenType != JsonToken.StartArray)
            {
                throw new FormatException($"Expected a JSON array of rows but found {reader.TokenType}.");
            }

            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.TokenType == JsonToken.EndArray)
                {
                    yield break;
                }

                if (reader.TokenType != JsonToken.StartArray)
                {
                    throw new FormatException($"Expected a row array but found {reader.TokenType}.");
                }

                var row = new List<string>();
                while (await reader.ReadAsync(cancellationToken) && reader.TokenType != JsonToken.EndArray)
                {
                    switch (reader.TokenType)
                    {
                        case JsonToken.Null:
                        case JsonToken.Undefined:
                            row.Add(null);
                            break;
                        case JsonToken.String:
                            row.Add((string) reader.Value);
                            break;
                        case JsonToken.StartArray:
                        case JsonToken.StartObject:
                            // not expected (complex values arrive as JSON text), but keep them as JSON
                            row.Add((await JToken.LoadAsync(reader, cancellationToken)).ToString(Formatting.None));
                            break;
                        default:
                            row.Add(Convert.ToString(reader.Value, System.Globalization.CultureInfo.InvariantCulture));
                            break;
                    }
                }

                yield return row;
            }
        }
    }
}
