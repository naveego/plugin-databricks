using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PluginDatabricks.API.Factory;
using PluginDatabricks.DataContracts;
using PluginDatabricks.Helper;

namespace PluginDatabricksTest.TestHelpers
{
    /// <summary>
    /// An IApiClient that answers statements from canned results and records every statement
    /// </summary>
    public class FakeApiClient : IApiClient, IApiClientFactory
    {
        public class Call
        {
            public string Sql { get; set; }
            public List<StatementParameter> Parameters { get; set; }
            public StatementOptions Options { get; set; }

            public string Parameter(string name)
            {
                return Parameters.Single(p => p.Name == name).Value;
            }

            public bool HasValue(string value)
            {
                return Parameters.Any(p => p.Value == value);
            }
        }

        private readonly List<(Func<Call, bool> Match, Func<StatementResult> Result)> _handlers =
            new List<(Func<Call, bool>, Func<StatementResult>)>();

        public List<Call> Calls { get; } = new List<Call>();

        /// <summary>
        /// Answers statements containing the text with the columns and rows (values as converted by the client)
        /// </summary>
        public FakeApiClient On(string contains, (string Name, string Type)[] columns, params object[][] rows)
        {
            return On(sql => sql.Contains(contains), columns, rows);
        }

        public FakeApiClient On(Func<string, bool> match, (string Name, string Type)[] columns, params object[][] rows)
        {
            _handlers.Add((call => match(call.Sql), () => Result(columns, rows)));
            return this;
        }

        public FakeApiClient Throw(string contains, Exception exception)
        {
            return Throw(call => call.Sql.Contains(contains), exception);
        }

        /// <summary>
        /// Fails statements matching the call, e.g. by a parameter value
        /// </summary>
        public FakeApiClient Throw(Func<Call, bool> match, Exception exception)
        {
            _handlers.Add((match, () => throw exception));
            return this;
        }

        public static StatementResult Result((string Name, string Type)[] columns, params object[][] rows)
        {
            var manifest = new ResultManifest
            {
                Schema = new ResultSchema
                {
                    ColumnCount = columns.Length,
                    Columns = columns.Select((c, i) => new ColumnInfo
                    {
                        Name = c.Name,
                        Position = i,
                        TypeName = c.Type.Split('(')[0].ToUpperInvariant(),
                        TypeText = c.Type.ToUpperInvariant()
                    }).ToList()
                },
                TotalRowCount = rows.Length
            };

            return new StatementResult("fake", manifest, ct => rows.ToAsyncEnumerable());
        }

        public Task<StatementResult> ExecuteStatementAsync(string statement,
            IEnumerable<StatementParameter> parameters = null, StatementOptions options = null,
            CancellationToken cancellationToken = default)
        {
            var call = new Call
            {
                Sql = statement,
                Parameters = parameters?.ToList() ?? new List<StatementParameter>(),
                Options = options ?? new StatementOptions()
            };
            lock (Calls)
            {
                Calls.Add(call);
            }

            foreach (var (match, result) in _handlers)
            {
                if (match(call))
                {
                    return Task.FromResult(result());
                }
            }

            throw new InvalidOperationException($"Unexpected statement: {statement}");
        }

        public Task<Warehouse> GetWarehouseAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new Warehouse {Id = "wh1", Name = "Fake", State = Warehouse.StateRunning});
        }

        public Task<Warehouse> EnsureWarehouseRunningAsync(CancellationToken cancellationToken = default)
        {
            return GetWarehouseAsync(cancellationToken);
        }

        public Task TestConnectionAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public IApiClient CreateApiClient(Settings settings)
        {
            return this;
        }
    }
}
