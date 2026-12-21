using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Replication
{
    /// <summary>
    /// Writes replication records in batches. Each Delta write is a transaction that takes seconds,
    /// so records are buffered and written with a few MERGE/DELETE statements per batch.
    /// A batch is flushed when it reaches the batch size, when its oldest record has waited
    /// maxWait (see GetMaxWait), or when the stream ends. Every record is acknowledged.
    /// </summary>
    public class ReplicationBatchWriter
    {
        /// <summary>
        /// Longest a record waits in the buffer when the job's commit SLA is longer, or not set
        /// </summary>
        public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long a record may wait in the buffer: the job's commit SLA or 30 seconds, whichever is smaller
        /// </summary>
        /// <param name="commitSlaSeconds">The job's commit SLA; 0 or less means none</param>
        /// <returns></returns>
        public static TimeSpan GetMaxWait(int commitSlaSeconds)
        {
            return commitSlaSeconds > 0 && commitSlaSeconds < DefaultMaxWait.TotalSeconds
                ? TimeSpan.FromSeconds(commitSlaSeconds)
                : DefaultMaxWait;
        }

        private static readonly JsonSerializerSettings ReadSettings = new JsonSerializerSettings
        {
            // keep values as sent: dates stay strings, decimals keep their digits
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Decimal
        };

        private readonly IApiClient _client;
        private readonly ReplicationTables _tables;
        private readonly int _batchSize;
        private readonly TimeSpan _maxWait;
        private readonly TimeSpan _checkInterval;
        private readonly Func<RecordAck, Task> _sendAck;
        private readonly Func<DateTime> _utcNow;
        private readonly CancellationToken _cancellationToken;

        private readonly object _bufferLock = new object();
        private readonly SemaphoreSlim _flushLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _timerCancellation = new CancellationTokenSource();
        private List<Record> _buffer = new List<Record>();
        private DateTime? _oldest;
        private Task _timer;

        public int Acknowledged { get; private set; }
        public int Failed { get; private set; }

        /// <summary>
        /// </summary>
        /// <param name="client"></param>
        /// <param name="tables">The prepared tables, from ReconcileReplicationJobAsync</param>
        /// <param name="batchSize">Most records per batch</param>
        /// <param name="maxWait">Longest a record waits in the buffer</param>
        /// <param name="sendAck">Sends an ack; must be safe to call from the timer and the stream</param>
        /// <param name="cancellationToken"></param>
        /// <param name="utcNow">Clock, for tests</param>
        /// <param name="checkInterval">How often the timer checks the buffer's age</param>
        public ReplicationBatchWriter(IApiClient client, ReplicationTables tables, int batchSize, TimeSpan maxWait,
            Func<RecordAck, Task> sendAck, CancellationToken cancellationToken = default,
            Func<DateTime> utcNow = null, TimeSpan? checkInterval = null)
        {
            _client = client;
            _tables = tables;
            _batchSize = Math.Max(1, batchSize);
            _maxWait = maxWait;
            _sendAck = sendAck;
            _cancellationToken = cancellationToken;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _checkInterval = checkInterval ??
                             TimeSpan.FromMilliseconds(Math.Max(50, Math.Min(1000, maxWait.TotalMilliseconds / 4)));
        }

        /// <summary>
        /// Starts the timer that flushes records which have waited too long
        /// </summary>
        public void Start()
        {
            _timer = Task.Run(TimerLoopAsync);
        }

        public async Task AddAsync(Record record)
        {
            bool full;
            lock (_bufferLock)
            {
                _buffer.Add(record);
                _oldest ??= _utcNow();
                full = _buffer.Count >= _batchSize;
            }

            if (full)
            {
                await FlushAsync();
            }
        }

        /// <summary>
        /// Stops the timer and writes whatever is left
        /// </summary>
        public async Task CompleteAsync()
        {
            _timerCancellation.Cancel();
            if (_timer != null)
            {
                await _timer;
            }

            await FlushAsync();
            Logger.Info($"Replication finished: {Acknowledged} records acknowledged, {Failed} with errors");
        }

        public async Task FlushAsync()
        {
            await _flushLock.WaitAsync(_cancellationToken);
            try
            {
                List<Record> batch;
                lock (_bufferLock)
                {
                    batch = _buffer;
                    _buffer = new List<Record>();
                    _oldest = null;
                }

                if (batch.Count > 0)
                {
                    await WriteBatchAsync(batch);
                }
            }
            finally
            {
                _flushLock.Release();
            }
        }

        private async Task TimerLoopAsync()
        {
            while (!_timerCancellation.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_checkInterval, _timerCancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                bool due;
                lock (_bufferLock)
                {
                    due = _oldest.HasValue && _utcNow() - _oldest.Value >= _maxWait;
                }

                if (!due)
                {
                    continue;
                }

                try
                {
                    await FlushAsync();
                }
                catch (Exception e)
                {
                    // the stream's next flush will report it; keep the timer alive
                    Logger.Error(e, $"Timed replication flush failed: {e.Message}");
                }
            }
        }

        /// <summary>
        /// Writes a batch and acknowledges each record. If the batch fails, its records are written
        /// one at a time so only the bad ones get an error.
        /// </summary>
        private async Task WriteBatchAsync(List<Record> batch)
        {
            // the last record wins for each record ID: duplicate keys would fail a MERGE
            var latest = new Dictionary<string, Record>();
            foreach (var record in batch)
            {
                latest[KeyOf(record)] = record;
            }

            var errors = new Dictionary<string, string>();
            var entries = latest.Values.ToList();

            try
            {
                await WriteEntriesAsync(entries);
                Logger.Debug($"Replicated a batch of {entries.Count} records");
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                if (entries.Count == 1)
                {
                    errors[KeyOf(entries[0])] = e.Message;
                }
                else
                {
                    Logger.Info($"Batch of {entries.Count} records failed ({e.Message}), writing them one at a time");
                    foreach (var entry in entries)
                    {
                        try
                        {
                            await WriteEntriesAsync(new List<Record> {entry});
                        }
                        catch (Exception recordError) when (!(recordError is OperationCanceledException))
                        {
                            Logger.Error(recordError, $"Error replicating record {entry.RecordId}: {recordError.Message}");
                            errors[KeyOf(entry)] = recordError.Message;
                        }
                    }
                }
            }

            foreach (var record in batch)
            {
                var error = errors.TryGetValue(KeyOf(record), out var message) ? message : "";
                if (error != "")
                {
                    Failed++;
                }

                Acknowledged++;
                await _sendAck(new RecordAck {CorrelationId = record.CorrelationId, Error = error});
            }
        }

        private async Task WriteEntriesAsync(List<Record> entries)
        {
            var golden = _tables.Golden;
            var version = _tables.Version;

            var goldenRows = new List<Dictionary<string, object>>();
            var goldenDeletes = new List<string>();
            var versionsByRecord = new List<KeyValuePair<string, List<string>>>();
            var versionRows = new Dictionary<string, Dictionary<string, object>>();

            foreach (var record in entries)
            {
                var data = GetNamedRecordData(golden, record.DataJson);

                if (data.Count == 0)
                {
                    // no shape data: the golden record was deleted, so remove it and all its versions
                    goldenDeletes.Add(record.RecordId);
                    versionsByRecord.Add(new KeyValuePair<string, List<string>>(record.RecordId, new List<string>()));
                    continue;
                }

                var versionIds = record.Versions.Select(v => v.RecordId).Distinct().ToList();
                data[Constants.ReplicationRecordId] = record.RecordId;
                data[Constants.ReplicationVersionIds] = versionIds;
                goldenRows.Add(data);

                foreach (var recordVersion in record.Versions)
                {
                    var versionData = GetNamedRecordData(version, recordVersion.DataJson);
                    versionData[Constants.ReplicationVersionRecordId] = recordVersion.RecordId;
                    versionData[Constants.ReplicationRecordId] = record.RecordId;
                    versionRows[recordVersion.RecordId] = versionData;
                }

                versionsByRecord.Add(new KeyValuePair<string, List<string>>(record.RecordId, versionIds));
            }

            var statements = new List<ParameterizedStatement>();
            statements.AddRange(StatementBuilder.BuildMerge(golden, goldenRows));
            statements.AddRange(StatementBuilder.BuildDeleteIn(golden, Constants.ReplicationRecordId, goldenDeletes));
            statements.AddRange(StatementBuilder.BuildVersionCleanup(version, versionsByRecord));
            statements.AddRange(StatementBuilder.BuildMerge(version, versionRows.Values.ToList()));

            foreach (var statement in statements)
            {
                // MERGE and DELETE are idempotent, so a write conflict can be retried
                await _client.ExecuteStatementAsync(statement.Sql, statement.Parameters,
                    new StatementOptions {RetryOnConflict = true}, _cancellationToken);
            }
        }

        /// <summary>
        /// Maps record data (keyed by property ID) to the table's column names. Properties not in
        /// the record are left out; an empty result means the record has no shape data.
        /// </summary>
        public static Dictionary<string, object> GetNamedRecordData(ReplicationTable table, string dataJson)
        {
            var data = new Dictionary<string, object>();
            if (string.IsNullOrWhiteSpace(dataJson))
            {
                return data;
            }

            var json = JsonConvert.DeserializeObject<JObject>(dataJson, ReadSettings) ?? new JObject();

            foreach (var column in table.Columns.Where(c => c.PropertyId != null))
            {
                if (json.TryGetValue(column.PropertyId, out var token))
                {
                    data[column.ColumnName] = token is JValue value ? value.Value : token;
                }
            }

            return data;
        }

        private static string KeyOf(Record record)
        {
            return string.IsNullOrEmpty(record.RecordId) ? $"correlation:{record.CorrelationId}" : record.RecordId;
        }
    }
}
