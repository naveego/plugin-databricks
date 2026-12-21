using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Plugins;
using PluginDatabricks.API.Factory;

namespace PluginDatabricks.API.Discover
{
    public static partial class Discover
    {
        /// <summary>
        /// Counts the records of a table or query. Counts above int.MaxValue (the field's limit)
        /// are reported as an estimate of int.MaxValue.
        /// </summary>
        public static async Task<Count> GetCountOfRecords(IApiClient client, Schema schema,
            CancellationToken cancellationToken = default)
        {
            var source = string.IsNullOrWhiteSpace(schema.Query)
                ? Utility.Utility.ParseTableName(schema.Id).GetSafeName()
                : $"({Utility.Utility.CleanQuery(schema.Query)}) AS q";

            var result = await client.ExecuteStatementAsync($"SELECT COUNT(*) AS c FROM {source}", null, null,
                cancellationToken);

            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                if (row.Length > 0 && row[0] is long count)
                {
                    return count > int.MaxValue
                        ? new Count {Kind = Count.Types.Kind.Estimate, Value = int.MaxValue}
                        : new Count {Kind = Count.Types.Kind.Exact, Value = (int) count};
                }
            }

            return new Count {Kind = Count.Types.Kind.Unavailable};
        }
    }
}
