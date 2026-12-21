using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Google.Protobuf;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Replication
{
    public static partial class Replication
    {
        private static readonly JsonParser RequestParser =
            new JsonParser(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

        /// <summary>
        /// Reads the metadata saved by the last PrepareWrite of the job, or null if there is none
        /// (or it cannot be read, in which case the tables are treated as new)
        /// </summary>
        public static async Task<ReplicationMetaData> GetPreviousReplicationMetaDataAsync(IApiClient client,
            ReplicationTable metaDataTable, string jobId, CancellationToken cancellationToken = default)
        {
            var sql =
                $"SELECT {Utility.Utility.GetSafeName(Constants.ReplicationMetaDataRequest)}, " +
                $"{Utility.Utility.GetSafeName(Constants.ReplicationMetaDataReplicatedShapeId)}, " +
                $"{Utility.Utility.GetSafeName(Constants.ReplicationMetaDataReplicatedShapeName)}, " +
                $"{Utility.Utility.GetSafeName(Constants.ReplicationMetaDataTimestamp)} " +
                $"FROM {metaDataTable.GetSafeName()} WHERE {Utility.Utility.GetSafeName(Constants.ReplicationMetaDataJobId)} = :job";

            var result = await client.ExecuteStatementAsync(sql, new[] {new StatementParameter("job", jobId)}, null,
                cancellationToken);

            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                try
                {
                    return new ReplicationMetaData
                    {
                        Request = RequestParser.Parse<PrepareWriteRequest>((string) row[0]),
                        ReplicatedShapeId = row[1] as string,
                        ReplicatedShapeName = row[2] as string,
                        Timestamp = DateTime.TryParse(row[3] as string, CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out var timestamp)
                            ? timestamp
                            : DateTime.MinValue
                    };
                }
                catch (Exception e) when (e is InvalidProtocolBufferException || e is InvalidCastException ||
                                          e is ArgumentNullException)
                {
                    Logger.Error(e, $"Could not read the replication metadata of job {jobId}, treating the tables as new: {e.Message}");
                    return null;
                }
            }

            return null;
        }

        public static async Task UpsertReplicationMetaDataAsync(IApiClient client, ReplicationTable metaDataTable,
            ReplicationMetaData metaData, CancellationToken cancellationToken = default)
        {
            var row = new Dictionary<string, object>
            {
                {Constants.ReplicationMetaDataJobId, metaData.Request.DataVersions.JobId},
                {Constants.ReplicationMetaDataRequest, JsonFormatter.Default.Format(metaData.Request)},
                {Constants.ReplicationMetaDataReplicatedShapeId, metaData.ReplicatedShapeId},
                {Constants.ReplicationMetaDataReplicatedShapeName, metaData.ReplicatedShapeName},
                {Constants.ReplicationMetaDataTimestamp, metaData.Timestamp.ToString("O", CultureInfo.InvariantCulture)}
            };

            foreach (var statement in StatementBuilder.BuildMerge(metaDataTable, new[] {row}))
            {
                await client.ExecuteStatementAsync(statement.Sql, statement.Parameters,
                    new StatementOptions {RetryOnConflict = true}, cancellationToken);
            }
        }
    }
}
