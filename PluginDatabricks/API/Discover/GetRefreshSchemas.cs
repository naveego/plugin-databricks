using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Google.Protobuf.Collections;
using PluginDatabricks.API.Factory;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Discover
{
    public static partial class Discover
    {
        /// <summary>
        /// Refreshes schemas: table schemas get their current columns, query schemas get columns
        /// from the query's result. Both get a sample and a count. A schema that cannot be
        /// refreshed is returned with an error.
        /// </summary>
        public static async IAsyncEnumerable<Schema> GetRefreshSchemas(IApiClient client,
            RepeatedField<Schema> refreshSchemas, int sampleSize,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var schema in refreshSchemas)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(schema.Query))
                    {
                        await RefreshTableSchemaAsync(client, schema, sampleSize, cancellationToken);
                    }
                    else
                    {
                        await RefreshQuerySchemaAsync(client, schema, sampleSize, cancellationToken);
                    }
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    Logger.Error(e, $"Could not refresh schema {schema.Name}: {e.Message}");
                    schema.Errors.Add(e.Message);
                    schema.Count = new Count {Kind = Count.Types.Kind.Unavailable};
                }

                yield return schema;
            }
        }

        private static async Task RefreshTableSchemaAsync(IApiClient client, Schema schema, int sampleSize,
            CancellationToken cancellationToken)
        {
            var name = Utility.Utility.ParseTableName(schema.Id);

            var found = await GetSchemasAsync(client, name.Catalog.ToLowerInvariant(),
                new[] {name.Schema.ToLowerInvariant()}, name.Table.ToLowerInvariant(), cancellationToken);
            var current = found.FirstOrDefault() ?? throw new Exception(
                $"Table {name.GetDisplayName()} was not found, or the credentials cannot access it.");

            schema.Properties.Clear();
            schema.Properties.AddRange(current.Properties);
            schema.Errors.Clear();
            schema.Errors.AddRange(current.Errors);
            if (string.IsNullOrEmpty(schema.Description))
            {
                schema.Description = current.Description;
            }

            schema.DataFlowDirection = Schema.Types.DataFlowDirection.Read;

            await AddSampleAndCountAsync(client, schema, sampleSize, cancellationToken);
        }

        private static async Task RefreshQuerySchemaAsync(IApiClient client, Schema schema, int sampleSize,
            CancellationToken cancellationToken)
        {
            var query = Utility.Utility.CleanQuery(schema.Query);
            var limit = Math.Max(sampleSize, 0);

            StatementResult result;
            try
            {
                // LIMIT inside the statement keeps the warehouse from computing the full result
                result = await client.ExecuteStatementAsync($"SELECT * FROM ({query}) AS q LIMIT {limit}", null,
                    null, cancellationToken);
            }
            catch (DatabricksStatementException e)
            {
                // statements that cannot be a subquery (e.g. SHOW or DESCRIBE) run as written
                Logger.Info($"Query of schema {schema.Name} cannot be wrapped ({e.Message}), running it as written");
                result = await client.ExecuteStatementAsync(query, null, new StatementOptions {RowLimit = limit},
                    cancellationToken);
            }

            schema.Properties.Clear();
            schema.Properties.AddRange(GetPropertiesFromColumns(result.Columns));
            schema.Errors.Clear();
            schema.DataFlowDirection = Schema.Types.DataFlowDirection.Read;

            var mapping = Read.Read.MapProperties(schema, result.Columns);
            schema.Sample.Clear();
            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                if (schema.Sample.Count < limit)
                {
                    schema.Sample.Add(Read.Read.ToRecord(row, mapping));
                }
            }

            schema.Count = await GetCountOrUnavailableAsync(client, schema, cancellationToken);
        }

        /// <summary>
        /// Adds a sample and a count to a table schema. Failures are recorded on the schema, which
        /// is still returned.
        /// </summary>
        private static async Task AddSampleAndCountAsync(IApiClient client, Schema schema, int sampleSize,
            CancellationToken cancellationToken)
        {
            schema.Sample.Clear();
            if (sampleSize > 0 && schema.Properties.Count > 0)
            {
                try
                {
                    schema.Sample.AddRange(await Read.Read.ReadRecords(client, schema, sampleSize, cancellationToken)
                        .ToListAsync(cancellationToken));
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    Logger.Error(e, $"Could not read a sample of {schema.Name}: {e.Message}");
                    schema.Errors.Add($"Could not read a sample: {e.Message}");
                }
            }

            schema.Count = await GetCountOrUnavailableAsync(client, schema, cancellationToken);
        }

        private static async Task<Count> GetCountOrUnavailableAsync(IApiClient client, Schema schema,
            CancellationToken cancellationToken)
        {
            try
            {
                return await GetCountOfRecords(client, schema, cancellationToken);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                Logger.Error(e, $"Could not count the records of {schema.Name}: {e.Message}");
                return new Count {Kind = Count.Types.Kind.Unavailable};
            }
        }
    }
}
