using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Utility;
using PluginDatabricks.DataContracts;
using PluginDatabricks.Helper;

namespace PluginDatabricks.API.Factory
{
    /// <summary>
    /// Client for the Databricks SQL Warehouses API and SQL Statement Execution API
    /// </summary>
    public class ApiClient : IApiClient
    {
        public const string WarehousesPath = "/api/2.0/sql/warehouses";
        public const string StatementsPath = "/api/2.0/sql/statements";

        /// <summary>
        /// Retries for transient failures (HTTP 429/503, transient statement errors, conflicts)
        /// </summary>
        public const int MaxRetries = 3;

        public static readonly TimeSpan WarehousePollInterval = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan FirstStatementPollInterval = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan MaxStatementPollInterval = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Statement error codes that mean the statement did not run and can be submitted again
        /// </summary>
        private static readonly HashSet<string> TransientStatementErrors = new HashSet<string>
        {
            "TEMPORARILY_UNAVAILABLE",
            "RESOURCE_EXHAUSTED"
        };

        private readonly HttpClient _client;
        private readonly Settings _settings;
        private readonly string _workspaceUrl;
        private readonly ITokenProvider _tokenProvider;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<DateTime> _utcNow;

        public ApiClient(HttpClient client, Settings settings, ITokenProvider tokenProvider,
            Func<TimeSpan, CancellationToken, Task> delay = null, Func<DateTime> utcNow = null)
        {
            _client = client;
            _settings = settings;
            _workspaceUrl = settings.GetWorkspaceUrl();
            _tokenProvider = tokenProvider;
            _delay = delay ?? Task.Delay;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        #region Warehouse

        public async Task<Warehouse> GetWarehouseAsync(CancellationToken cancellationToken = default)
        {
            return await SendApiAsync<Warehouse>(HttpMethod.Get, WarehousePath(), null, cancellationToken);
        }

        public async Task<Warehouse> EnsureWarehouseRunningAsync(CancellationToken cancellationToken = default)
        {
            var deadline = _utcNow() + TimeSpan.FromSeconds(_settings.WarehouseStartTimeoutSeconds);

            while (true)
            {
                var warehouse = await GetWarehouseAsync(cancellationToken);
                var label = $"SQL warehouse '{warehouse.Name}' ({_settings.WarehouseId})";

                switch (warehouse.State)
                {
                    case Warehouse.StateRunning:
                        if (warehouse.Health?.Status != null && warehouse.Health.Status != "HEALTHY")
                        {
                            Logger.Info($"{label} is running with health {warehouse.Health.Status}: {warehouse.Health.Summary}");
                        }

                        return warehouse;
                    case Warehouse.StateDeleting:
                    case Warehouse.StateDeleted:
                        throw new DatabricksException($"{label} has been deleted.");
                    case Warehouse.StateStopped:
                        Logger.Info($"{label} is stopped, starting it...");
                        await SendApiRawAsync(HttpMethod.Post, $"{WarehousePath()}/start", new { },
                            cancellationToken);
                        break;
                    default:
                        // STARTING, STOPPING (it is started once it reaches STOPPED), or an unknown state
                        Logger.Info($"Waiting for {label}, state {warehouse.State}...");
                        break;
                }

                if (_utcNow() >= deadline)
                {
                    throw new DatabricksException(
                        $"{label} did not start within {_settings.WarehouseStartTimeoutSeconds} seconds (last state: {warehouse.State}).");
                }

                await _delay(WarehousePollInterval, cancellationToken);
            }
        }

        private string WarehousePath()
        {
            return $"{WarehousesPath}/{Uri.EscapeDataString(_settings.WarehouseId)}";
        }

        #endregion

        #region Statements

        public async Task<StatementResult> ExecuteStatementAsync(string statement,
            IEnumerable<StatementParameter> parameters = null, StatementOptions options = null,
            CancellationToken cancellationToken = default)
        {
            options ??= new StatementOptions();

            var request = new StatementRequest
            {
                WarehouseId = _settings.WarehouseId,
                Statement = statement,
                Parameters = parameters?.ToList(),
                Catalog = options.Catalog,
                Schema = options.Schema,
                Disposition = options.Disposition == Disposition.ExternalLinks ? "EXTERNAL_LINKS" : "INLINE",
                RowLimit = options.RowLimit
            };

            for (var attempt = 0;; attempt++)
            {
                var response = await SubmitAndWaitAsync(request, cancellationToken);

                if (response.Status?.State == StatementStatus.StateSucceeded)
                {
                    return new StatementResult(response.StatementId, response.Manifest,
                        ct => ReadRowsAsync(response, ct));
                }

                var exception = CreateStatementException(response);

                if (attempt < MaxRetries && ShouldRetryStatement(exception, options))
                {
                    var wait = Backoff(attempt);
                    Logger.Info(
                        $"Statement {response.StatementId} failed with {exception.ErrorCode}, retrying in {wait.TotalSeconds}s: {exception.Message}");
                    await _delay(wait, cancellationToken);
                    continue;
                }

                throw exception;
            }
        }

        public async Task TestConnectionAsync(CancellationToken cancellationToken = default)
        {
            await EnsureWarehouseRunningAsync(cancellationToken);

            var result = await ExecuteStatementAsync("SELECT 1 AS ok", null, null, cancellationToken);
            await foreach (var row in result.ReadRowsAsync(cancellationToken))
            {
                if (row.Length > 0 && row[0] is long value && value == 1)
                {
                    return;
                }
            }

            throw new DatabricksException("The test query SELECT 1 returned an unexpected result.");
        }

        /// <summary>
        /// Submits a statement and polls until it leaves PENDING/RUNNING. Cancelling the token cancels
        /// the statement in Databricks.
        /// </summary>
        private async Task<StatementResponse> SubmitAndWaitAsync(StatementRequest request,
            CancellationToken cancellationToken)
        {
            Logger.Debug($"Executing statement: {request.Statement}");

            var response = await SendApiAsync<StatementResponse>(HttpMethod.Post, StatementsPath, request,
                cancellationToken);
            var interval = FirstStatementPollInterval;

            try
            {
                while (response.Status?.State == StatementStatus.StatePending ||
                       response.Status?.State == StatementStatus.StateRunning)
                {
                    await _delay(interval, cancellationToken);
                    interval = TimeSpan.FromTicks(Math.Min(MaxStatementPollInterval.Ticks,
                        (long) (interval.Ticks * 1.5)));

                    response = await SendApiAsync<StatementResponse>(HttpMethod.Get,
                        $"{StatementsPath}/{Uri.EscapeDataString(response.StatementId)}", null, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await CancelStatementAsync(response.StatementId);
                throw;
            }

            Logger.Debug($"Statement {response.StatementId} finished: {response.Status?.State}");

            return response;
        }

        private async Task CancelStatementAsync(string statementId)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await SendApiRawAsync(HttpMethod.Post,
                    $"{StatementsPath}/{Uri.EscapeDataString(statementId)}/cancel", new { }, cts.Token);
                Logger.Info($"Canceled statement {statementId}");
            }
            catch (Exception e)
            {
                Logger.Error(e, $"Could not cancel statement {statementId}: {e.Message}");
            }
        }

        private static DatabricksStatementException CreateStatementException(StatementResponse response)
        {
            var state = response.Status?.State ?? "UNKNOWN";
            var error = response.Status?.Error;
            var message = error?.Message ?? $"The statement ended in state {state}.";

            return new DatabricksStatementException(message, response.StatementId, state,
                error?.ErrorCode, response.Status?.SqlState ?? error?.SqlState);
        }

        private static bool ShouldRetryStatement(DatabricksStatementException exception, StatementOptions options)
        {
            if (exception.State != StatementStatus.StateFailed)
            {
                return false;
            }

            if (exception.ErrorCode != null && TransientStatementErrors.Contains(exception.ErrorCode))
            {
                return true;
            }

            return options.RetryOnConflict && IsConcurrencyConflict(exception.Message);
        }

        /// <summary>
        /// True for Delta write conflicts, e.g. ConcurrentAppendException or DELTA_CONCURRENT_APPEND
        /// </summary>
        public static bool IsConcurrencyConflict(string message)
        {
            return message != null &&
                   (message.IndexOf("DELTA_CONCURRENT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf("ConcurrentAppendException", StringComparison.Ordinal) >= 0 ||
                    message.IndexOf("ConcurrentDeleteReadException", StringComparison.Ordinal) >= 0 ||
                    message.IndexOf("ConcurrentDeleteDeleteException", StringComparison.Ordinal) >= 0 ||
                    message.IndexOf("ConcurrentTransactionException", StringComparison.Ordinal) >= 0 ||
                    message.IndexOf("MetadataChangedException", StringComparison.Ordinal) >= 0);
        }

        #endregion

        #region Results

        /// <summary>
        /// Yields the rows of a successful statement, following chunk links and downloading external links
        /// </summary>
        private async IAsyncEnumerable<object[]> ReadRowsAsync(StatementResponse response,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var columns = response.Manifest?.Schema?.Columns ?? new List<ColumnInfo>();
            var chunk = response.Result;

            while (chunk != null)
            {
                var next = chunk.NextChunkInternalLink;

                if (chunk.DataArray != null)
                {
                    foreach (var row in chunk.DataArray)
                    {
                        yield return ConvertRow(row, columns);
                    }
                }

                if (chunk.ExternalLinks != null)
                {
                    foreach (var link in chunk.ExternalLinks)
                    {
                        await foreach (var row in DownloadExternalLinkAsync(response.StatementId, link,
                            cancellationToken))
                        {
                            yield return ConvertRow(row, columns);
                        }

                        next ??= link.NextChunkInternalLink;
                    }
                }

                if (string.IsNullOrEmpty(next))
                {
                    yield break;
                }

                chunk = await SendApiAsync<ResultChunk>(HttpMethod.Get, next, null, cancellationToken);
            }
        }

        /// <summary>
        /// Streams the rows of one external link. The download never sends the Databricks token.
        /// If the link has expired before any data is read, a fresh link is fetched once.
        /// </summary>
        private async IAsyncEnumerable<List<string>> DownloadExternalLinkAsync(string statementId, ExternalLink link,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var response = await GetExternalLinkResponseAsync(link, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                Logger.Info(
                    $"Download of chunk {link.ChunkIndex} of statement {statementId} failed with HTTP {(int) response.StatusCode}, getting a new link");
                response.Dispose();

                var refreshed = await SendApiAsync<ResultChunk>(HttpMethod.Get,
                    $"{StatementsPath}/{Uri.EscapeDataString(statementId)}/result/chunks/{link.ChunkIndex}", null,
                    cancellationToken);
                var freshLink = refreshed.ExternalLinks?.FirstOrDefault(l => l.ChunkIndex == link.ChunkIndex) ??
                                throw new DatabricksException(
                                    $"Databricks did not return a new link for chunk {link.ChunkIndex} of statement {statementId}.");

                response = await GetExternalLinkResponseAsync(freshLink, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    var status = response.StatusCode;
                    response.Dispose();
                    throw new DatabricksException(
                        $"Could not download chunk {link.ChunkIndex} of statement {statementId} (HTTP {(int) status}). Check that this host can reach the workspace's cloud storage.",
                        status);
                }
            }

            using (response)
            {
                if (response.Content == null)
                {
                    yield break;
                }

                var stream = await response.Content.ReadAsStreamAsync();
                await foreach (var row in JsonRowReader.ReadRowsAsync(stream, cancellationToken))
                {
                    yield return row;
                }
            }
        }

        private async Task<HttpResponseMessage> GetExternalLinkResponseAsync(ExternalLink link,
            CancellationToken cancellationToken)
        {
            // a new request without the Authorization header: the URL is pre-signed
            var request = new HttpRequestMessage(HttpMethod.Get, link.Url);
            if (link.HttpHeaders != null)
            {
                foreach (var header in link.HttpHeaders)
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            try
            {
                return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
            }
            finally
            {
                request.Dispose();
            }
        }

        private static object[] ConvertRow(IReadOnlyList<string> row, IReadOnlyList<ColumnInfo> columns)
        {
            var values = new object[row.Count];
            for (var i = 0; i < row.Count; i++)
            {
                values[i] = TypeConversion.ConvertValue(row[i], i < columns.Count ? columns[i].TypeName : null);
            }

            return values;
        }

        #endregion

        #region HTTP

        private async Task<T> SendApiAsync<T>(HttpMethod method, string path, object body,
            CancellationToken cancellationToken)
        {
            var text = await SendApiRawAsync(method, path, body, cancellationToken);
            return JsonConvert.DeserializeObject<T>(text);
        }

        /// <summary>
        /// Sends an authenticated request to the workspace and returns the response body.
        /// Refreshes an OAuth token once on 401/403. Retries 429 and 503 (the request was not
        /// processed), and also 500/502/504 for GET requests.
        /// </summary>
        private async Task<string> SendApiRawAsync(HttpMethod method, string path, object body,
            CancellationToken cancellationToken)
        {
            var authRetried = false;
            var attempt = 0;

            while (true)
            {
                using var request = new HttpRequestMessage(method, $"{_workspaceUrl}{path}");
                if (body != null)
                {
                    request.Content = new StringContent(JsonConvert.SerializeObject(body), Encoding.UTF8,
                        "application/json");
                }

                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", await _tokenProvider.GetTokenAsync(cancellationToken));

                HttpResponseMessage response;
                try
                {
                    response = await _client.SendAsync(request, cancellationToken);
                }
                catch (HttpRequestException e) when (method == HttpMethod.Get && attempt < MaxRetries)
                {
                    var wait = Backoff(attempt++);
                    Logger.Info($"{method} {path} failed ({e.Message}), retrying in {wait.TotalSeconds}s");
                    await _delay(wait, cancellationToken);
                    continue;
                }

                using (response)
                {
                    // Content can be null on .NET Core 3.1 when the response has no body
                    var text = response.Content == null ? "" : await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                    {
                        return text;
                    }

                    if ((response.StatusCode == HttpStatusCode.Unauthorized ||
                         response.StatusCode == HttpStatusCode.Forbidden) &&
                        _tokenProvider.CanRefresh && !authRetried)
                    {
                        authRetried = true;
                        _tokenProvider.Invalidate();
                        Logger.Info($"{method} {path} returned HTTP {(int) response.StatusCode}, refreshing the OAuth token");
                        continue;
                    }

                    if (IsTransient(response.StatusCode, method) && attempt < MaxRetries)
                    {
                        var wait = response.Headers.RetryAfter?.Delta ?? Backoff(attempt);
                        attempt++;
                        Logger.Info($"{method} {path} returned HTTP {(int) response.StatusCode}, retrying in {wait.TotalSeconds}s");
                        await _delay(wait, cancellationToken);
                        continue;
                    }

                    throw CreateHttpException(response, text, method, path);
                }
            }
        }

        private static bool IsTransient(HttpStatusCode statusCode, HttpMethod method)
        {
            switch ((int) statusCode)
            {
                case 429:
                case 503:
                    return true;
                case 500:
                case 502:
                case 504:
                    return method == HttpMethod.Get;
                default:
                    return false;
            }
        }

        private static DatabricksException CreateHttpException(HttpResponseMessage response, string body,
            HttpMethod method, string path)
        {
            string errorCode = null;
            string message = null;

            try
            {
                var json = JObject.Parse(body);
                errorCode = json["error_code"]?.ToString();
                message = json["message"]?.ToString();
            }
            catch (JsonException)
            {
                // not JSON, use the body below
            }

            if (string.IsNullOrWhiteSpace(message))
            {
                message = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body;
            }

            // error_code is sometimes just the HTTP status number; only show it when it adds information
            var codeText = errorCode != null && !int.TryParse(errorCode, out _) ? $" {errorCode}" : "";

            // the path never contains secrets, but strip any query string anyway
            var pathText = path.Split('?')[0];

            return new DatabricksException(
                $"Databricks {method} {pathText} failed with HTTP {(int) response.StatusCode}{codeText}: {message}",
                response.StatusCode, errorCode);
        }

        private static TimeSpan Backoff(int attempt)
        {
            return TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
        }

        #endregion
    }
}
