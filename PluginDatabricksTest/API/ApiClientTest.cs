using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PluginDatabricks.API.Factory;
using PluginDatabricks.DataContracts;
using PluginDatabricks.Helper;
using PluginDatabricksTest.TestHelpers;
using RichardSzalay.MockHttp;
using Xunit;

namespace PluginDatabricksTest.API
{
    public class ApiClientTest
    {
        private static readonly (string, string)[] OneLongColumn = {("ok", "LONG")};

        private readonly MockHttpMessageHandler _mock = new MockHttpMessageHandler();
        private readonly FakeTime _time = new FakeTime();

        private IApiClient CreateClient(Settings settings = null)
        {
            return new ApiClientFactory(_mock, _time.Delay, _time.UtcNow)
                .CreateApiClient(settings ?? TestData.PatSettings());
        }

        private static string StatementUrl(string id = "st1")
        {
            return $"{TestData.StatementsUrl}/{id}";
        }

        #region Warehouse

        [Fact]
        public async Task GetWarehouseTest()
        {
            // setup
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl)
                .WithHeaders("Authorization", $"Bearer {TestData.Pat}")
                .Respond("application/json",
                    "{\"id\":\"wh1\",\"name\":\"Starter\",\"state\":\"RUNNING\",\"warehouse_type\":\"PRO\",\"enable_serverless_compute\":true,\"health\":{\"status\":\"HEALTHY\"}}");

            // act
            var warehouse = await CreateClient().GetWarehouseAsync();

            // assert
            Assert.Equal("wh1", warehouse.Id);
            Assert.Equal("Starter", warehouse.Name);
            Assert.Equal("RUNNING", warehouse.State);
            Assert.Equal("PRO", warehouse.WarehouseType);
            Assert.True(warehouse.EnableServerlessCompute);
            Assert.Equal("HEALTHY", warehouse.Health.Status);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task EnsureWarehouseRunningWhenRunningTest()
        {
            // setup
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));

            // act
            var warehouse = await CreateClient().EnsureWarehouseRunningAsync();

            // assert
            Assert.Equal("RUNNING", warehouse.State);
            Assert.Empty(_time.Delays);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task EnsureWarehouseRunningStartsStoppedWarehouseTest()
        {
            // setup
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("STOPPED"));
            _mock.Expect(HttpMethod.Post, $"{TestData.WarehouseUrl}/start")
                .WithHeaders("Authorization", $"Bearer {TestData.Pat}")
                .Respond("application/json", "{}");
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("STARTING"));
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));

            // act
            var warehouse = await CreateClient().EnsureWarehouseRunningAsync();

            // assert
            Assert.Equal("RUNNING", warehouse.State);
            Assert.Equal(new[] {ApiClient.WarehousePollInterval, ApiClient.WarehousePollInterval}, _time.Delays);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task EnsureWarehouseRunningWaitsForStoppingWarehouseTest()
        {
            // setup: a stopping warehouse is started once it reaches STOPPED
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("STOPPING"));
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("STOPPED"));
            _mock.Expect(HttpMethod.Post, $"{TestData.WarehouseUrl}/start").Respond("application/json", "{}");
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));

            // act
            await CreateClient().EnsureWarehouseRunningAsync();

            // assert
            _mock.VerifyNoOutstandingExpectation();
        }

        [Theory]
        [InlineData("DELETED")]
        [InlineData("DELETING")]
        public async Task EnsureWarehouseRunningDeletedTest(string state)
        {
            // setup
            _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse(state, "Old"));

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() => CreateClient().EnsureWarehouseRunningAsync());

            // assert
            Assert.Equal("SQL warehouse 'Old' (wh1) has been deleted.", e.Message);
        }

        [Fact]
        public async Task EnsureWarehouseRunningTimeoutTest()
        {
            // setup
            _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("STARTING"));
            var settings = TestData.PatSettings();
            settings.WarehouseStartTimeoutSeconds = 25;

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() =>
                CreateClient(settings).EnsureWarehouseRunningAsync());

            // assert: checks at 0s, 10s, 20s and 30s, then gives up
            Assert.Equal("SQL warehouse 'Test Warehouse' (wh1) did not start within 25 seconds (last state: STARTING).",
                e.Message);
            Assert.Equal(3, _time.Delays.Count);
        }

        [Fact]
        public async Task WarehouseNotFoundTest()
        {
            // setup: the response Databricks sends for an unknown warehouse ID
            _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond(HttpStatusCode.BadRequest, "application/json",
                "{\"error_code\":\"INVALID_PARAMETER_VALUE\",\"message\":\"wh1 is not a valid endpoint id.\",\"details\":[]}");

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() => CreateClient().GetWarehouseAsync());

            // assert
            Assert.Equal(
                "Databricks GET /api/2.0/sql/warehouses/wh1 failed with HTTP 400 INVALID_PARAMETER_VALUE: wh1 is not a valid endpoint id.",
                e.Message);
            Assert.Equal(HttpStatusCode.BadRequest, e.StatusCode);
            Assert.Equal("INVALID_PARAMETER_VALUE", e.ErrorCode);
        }

        #endregion

        #region Statements

        [Fact]
        public async Task ExecuteStatementRequestTest()
        {
            // setup
            JObject body = null;
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .WithHeaders("Authorization", $"Bearer {TestData.Pat}")
                .With(r =>
                {
                    body = JObject.Parse(r.Content.ReadAsStringAsync().Result);
                    return true;
                })
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            await CreateClient().ExecuteStatementAsync("SELECT :p AS ok",
                new[] {new StatementParameter("p", "1", "INT"), new StatementParameter("n", null)},
                new StatementOptions {Catalog = "main", Schema = "sales"});

            // assert
            Assert.Equal("wh1", (string) body["warehouse_id"]);
            Assert.Equal("SELECT :p AS ok", (string) body["statement"]);
            Assert.Equal("JSON_ARRAY", (string) body["format"]);
            Assert.Equal("INLINE", (string) body["disposition"]);
            Assert.Equal("50s", (string) body["wait_timeout"]);
            Assert.Equal("CONTINUE", (string) body["on_wait_timeout"]);
            Assert.Equal("main", (string) body["catalog"]);
            Assert.Equal("sales", (string) body["schema"]);
            Assert.False(body.ContainsKey("row_limit"));
            Assert.Equal(
                "[{\"name\":\"p\",\"value\":\"1\",\"type\":\"INT\"},{\"name\":\"n\",\"value\":null}]",
                body["parameters"].ToString(Formatting.None));
        }

        [Fact]
        public async Task ExecuteStatementMinimalRequestTest()
        {
            // setup
            JObject body = null;
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .With(r =>
                {
                    body = JObject.Parse(r.Content.ReadAsStringAsync().Result);
                    return true;
                })
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new string[0][]));

            // act
            await CreateClient().ExecuteStatementAsync("SELECT 1", null,
                new StatementOptions {Disposition = Disposition.ExternalLinks, RowLimit = 10});

            // assert
            Assert.Equal("EXTERNAL_LINKS", (string) body["disposition"]);
            Assert.Equal(10, (long) body["row_limit"]);
            Assert.False(body.ContainsKey("parameters"));
            Assert.False(body.ContainsKey("catalog"));
            Assert.False(body.ContainsKey("schema"));
        }

        [Fact]
        public async Task ExecuteStatementConvertsValuesTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", TestData.Succeeded(
                new[] {("b", "BOOLEAN"), ("i", "INT"), ("d", "DOUBLE"), ("dec", "DECIMAL"), ("s", "STRING")},
                new[]
                {
                    new[] {"true", "3", "2.25", "123.4500", "x"},
                    new string[] {null, null, null, null, null}
                }));

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT ...");
            var rows = await result.ReadRowsAsync().ToListAsync();

            // assert
            Assert.Equal("st1", result.StatementId);
            Assert.Equal(new[] {"b", "i", "d", "dec", "s"}, result.Columns.Select(c => c.Name));
            Assert.Equal(2, result.TotalRowCount);
            Assert.False(result.Truncated);
            Assert.Equal(new object[] {true, 3L, 2.25, "123.4500", "x"}, rows[0]);
            Assert.Equal(new object[] {null, null, null, null, null}, rows[1]);
        }

        [Fact]
        public async Task ExecuteStatementPollsUntilDoneTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", TestData.Pending());
            _mock.Expect(HttpMethod.Get, StatementUrl()).Respond("application/json", TestData.Pending(state: "RUNNING"));
            _mock.Expect(HttpMethod.Get, StatementUrl()).Respond("application/json", TestData.Pending(state: "RUNNING"));
            _mock.Expect(HttpMethod.Get, StatementUrl())
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT 1");
            var rows = await result.ReadRowsAsync().ToListAsync();

            // assert
            Assert.Equal(1L, rows.Single()[0]);
            Assert.Equal(new[] {TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(2.25)},
                _time.Delays);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task ExecuteStatementPollIntervalCapsAtFiveSecondsTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", TestData.Pending());
            for (var i = 0; i < 7; i++)
            {
                _mock.Expect(HttpMethod.Get, StatementUrl()).Respond("application/json", TestData.Pending(state: "RUNNING"));
            }

            _mock.Expect(HttpMethod.Get, StatementUrl())
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            await CreateClient().ExecuteStatementAsync("SELECT 1");

            // assert
            Assert.Equal(ApiClient.MaxStatementPollInterval, _time.Delays.Max());
            Assert.Equal(ApiClient.MaxStatementPollInterval, _time.Delays.Last());
        }

        [Fact]
        public async Task ExecuteStatementFailedTest()
        {
            // setup: the response Databricks sends for a missing table
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json",
                TestData.Failed("BAD_REQUEST", "[TABLE_OR_VIEW_NOT_FOUND] The table or view `a`.`b`.`c` cannot be found.",
                    "42P01"));

            // act
            var e = await Assert.ThrowsAsync<DatabricksStatementException>(() =>
                CreateClient().ExecuteStatementAsync("SELECT * FROM a.b.c"));

            // assert
            Assert.Equal("[TABLE_OR_VIEW_NOT_FOUND] The table or view `a`.`b`.`c` cannot be found.", e.Message);
            Assert.Equal("BAD_REQUEST", e.ErrorCode);
            Assert.Equal("42P01", e.SqlState);
            Assert.Equal("FAILED", e.State);
            Assert.Equal("st1", e.StatementId);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task ExecuteStatementCanceledTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", "{\"statement_id\":\"st1\",\"status\":{\"state\":\"CANCELED\"}}");

            // act
            var e = await Assert.ThrowsAsync<DatabricksStatementException>(() =>
                CreateClient().ExecuteStatementAsync("SELECT 1"));

            // assert
            Assert.Equal("The statement ended in state CANCELED.", e.Message);
            Assert.Equal("CANCELED", e.State);
        }

        [Fact]
        public async Task ExecuteStatementInvalidTokenTest()
        {
            // setup: Databricks answers an invalid PAT with 403 and a numeric error_code
            var request = _mock.When(HttpMethod.Post, TestData.StatementsUrl).Respond(HttpStatusCode.Forbidden,
                "application/json", "{\"error_code\":403,\"message\":\"Invalid access token. [ReqId: x]\"}");

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() =>
                CreateClient().ExecuteStatementAsync("SELECT 1"));

            // assert: a PAT cannot be refreshed, so there is no retry
            Assert.Equal(
                "Databricks POST /api/2.0/sql/statements failed with HTTP 403: Invalid access token. [ReqId: x]",
                e.Message);
            Assert.Equal(1, _mock.GetMatchCount(request));
        }

        [Fact]
        public async Task ExecuteStatementNonJsonErrorTest()
        {
            // setup
            _mock.When(HttpMethod.Post, TestData.StatementsUrl).Respond(HttpStatusCode.NotFound, "text/html", "<html>nope</html>");

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() =>
                CreateClient().ExecuteStatementAsync("SELECT 1"));

            // assert
            Assert.Equal("Databricks POST /api/2.0/sql/statements failed with HTTP 404: <html>nope</html>", e.Message);
        }

        [Fact]
        public async Task ExecuteStatementCancellationCancelsInDatabricksTest()
        {
            // setup
            using var cts = new CancellationTokenSource();
            _time.OnDelay = () => cts.Cancel();
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", TestData.Pending());
            _mock.Expect(HttpMethod.Post, $"{StatementUrl()}/cancel").Respond("application/json", "{}");

            // act
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CreateClient().ExecuteStatementAsync("SELECT 1", null, null, cts.Token));

            // assert
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task ReadRowsOnlyOnceTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));
            var result = await CreateClient().ExecuteStatementAsync("SELECT 1");
            result.ReadRowsAsync();

            // act + assert
            Assert.Throws<InvalidOperationException>(() => result.ReadRowsAsync());
        }

        [Fact]
        public async Task TestConnectionTest()
        {
            // setup
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .WithPartialContent("SELECT 1 AS ok")
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            await CreateClient().TestConnectionAsync();

            // assert
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task TestConnectionUnexpectedResultTest()
        {
            // setup
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new string[0][]));

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() => CreateClient().TestConnectionAsync());

            // assert
            Assert.Equal("The test query SELECT 1 returned an unexpected result.", e.Message);
        }

        #endregion

        #region Chunks

        [Fact]
        public async Task InlineChunksTest()
        {
            // setup
            const string chunk1 = "/api/2.0/sql/statements/st1/result/chunks/1";
            const string chunk2 = "/api/2.0/sql/statements/st1/result/chunks/2";
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json",
                TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}, new[] {"2"}}, chunk1));
            _mock.Expect(HttpMethod.Get, TestData.Host + chunk1)
                .WithHeaders("Authorization", $"Bearer {TestData.Pat}")
                .Respond("application/json",
                    $"{{\"chunk_index\":1,\"row_offset\":2,\"row_count\":1,\"next_chunk_index\":2,\"next_chunk_internal_link\":\"{chunk2}\",\"data_array\":[[\"3\"]]}}");
            _mock.Expect(HttpMethod.Get, TestData.Host + chunk2).Respond("application/json",
                "{\"chunk_index\":2,\"row_offset\":3,\"row_count\":1,\"data_array\":[[\"4\"]]}");

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT ...");
            var rows = await result.ReadRowsAsync().ToListAsync();

            // assert
            Assert.Equal(new object[] {1L, 2L, 3L, 4L}, rows.Select(r => r[0]));
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task InlineChunksAreFetchedLazilyTest()
        {
            // setup: only the first chunk is needed when the caller stops early
            const string chunk1 = "/api/2.0/sql/statements/st1/result/chunks/1";
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json",
                TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}, new[] {"2"}}, chunk1));
            var chunkRequest = _mock.When(HttpMethod.Get, TestData.Host + chunk1).Respond("application/json", "{}");

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT ...");
            var rows = await result.ReadRowsAsync().Take(2).ToListAsync();

            // assert
            Assert.Equal(2, rows.Count);
            Assert.Equal(0, _mock.GetMatchCount(chunkRequest));
        }

        private static string ExternalResult(params object[] links)
        {
            return JsonConvert.SerializeObject(new
            {
                statement_id = "st1",
                status = new {state = "SUCCEEDED"},
                manifest = TestData.Manifest(new[] {("id", "LONG"), ("name", "STRING")}, 3),
                result = new {external_links = links}
            });
        }

        [Fact]
        public async Task ExternalLinksTest()
        {
            // setup
            const string url0 = "https://storage.example.com/chunk0?X-Amz-Signature=abc";
            const string url1 = "https://storage.example.com/chunk1?X-Amz-Signature=def";
            const string chunk1 = "/api/2.0/sql/statements/st1/result/chunks/1";

            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", ExternalResult(new
            {
                chunk_index = 0, row_offset = 0, row_count = 2, external_link = url0,
                next_chunk_index = 1, next_chunk_internal_link = chunk1
            }));
            _mock.Expect(HttpMethod.Get, url0)
                .With(r => r.Headers.Authorization == null)
                .Respond("binary/octet-stream", "[[\"1\",\"a\"],[\"2\",null]]");
            _mock.Expect(HttpMethod.Get, TestData.Host + chunk1)
                .WithHeaders("Authorization", $"Bearer {TestData.Pat}")
                .Respond("application/json",
                    JsonConvert.SerializeObject(new {external_links = new[] {new {chunk_index = 1, row_offset = 2, row_count = 1, external_link = url1}}}));
            _mock.Expect(HttpMethod.Get, url1)
                .With(r => r.Headers.Authorization == null)
                .Respond("binary/octet-stream", "[[\"3\",\"c\"]]");

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT ...", null,
                new StatementOptions {Disposition = Disposition.ExternalLinks});
            var rows = await result.ReadRowsAsync().ToListAsync();

            // assert
            Assert.Equal(new object[] {1L, "a"}, rows[0]);
            Assert.Equal(new object[] {2L, null}, rows[1]);
            Assert.Equal(new object[] {3L, "c"}, rows[2]);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task ExternalLinkHeadersTest()
        {
            // setup
            const string url0 = "https://storage.example.com/chunk0";
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", ExternalResult(new
            {
                chunk_index = 0, row_offset = 0, row_count = 1, external_link = url0,
                http_headers = new {x_ms_test = "1"}
            }));
            _mock.Expect(HttpMethod.Get, url0)
                .WithHeaders("x_ms_test", "1")
                .With(r => r.Headers.Authorization == null)
                .Respond("binary/octet-stream", "[[\"1\",\"a\"]]");

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT ...", null,
                new StatementOptions {Disposition = Disposition.ExternalLinks});
            var rows = await result.ReadRowsAsync().ToListAsync();

            // assert
            Assert.Single(rows);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task ExpiredExternalLinkIsRefreshedTest()
        {
            // setup
            const string expired = "https://storage.example.com/chunk0?old";
            const string fresh = "https://storage.example.com/chunk0?new";
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", ExternalResult(new
            {
                chunk_index = 0, row_offset = 0, row_count = 1, external_link = expired
            }));
            _mock.Expect(HttpMethod.Get, expired).Respond(HttpStatusCode.Forbidden);
            _mock.Expect(HttpMethod.Get, TestData.Host + "/api/2.0/sql/statements/st1/result/chunks/0")
                .WithHeaders("Authorization", $"Bearer {TestData.Pat}")
                .Respond("application/json",
                    JsonConvert.SerializeObject(new {external_links = new[] {new {chunk_index = 0, row_offset = 0, row_count = 1, external_link = fresh}}}));
            _mock.Expect(HttpMethod.Get, fresh).Respond("binary/octet-stream", "[[\"1\",\"a\"]]");

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT ...", null,
                new StatementOptions {Disposition = Disposition.ExternalLinks});
            var rows = await result.ReadRowsAsync().ToListAsync();

            // assert
            Assert.Single(rows);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task ExternalLinkDownloadFailsTest()
        {
            // setup
            const string url = "https://storage.example.com/chunk0";
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json", ExternalResult(new
            {
                chunk_index = 0, row_offset = 0, row_count = 1, external_link = url
            }));
            _mock.When(HttpMethod.Get, url).Respond(HttpStatusCode.Forbidden);
            _mock.When(HttpMethod.Get, TestData.Host + "/api/2.0/sql/statements/st1/result/chunks/0")
                .Respond("application/json",
                    JsonConvert.SerializeObject(new {external_links = new[] {new {chunk_index = 0, external_link = url}}}));

            // act
            var result = await CreateClient().ExecuteStatementAsync("SELECT ...", null,
                new StatementOptions {Disposition = Disposition.ExternalLinks});
            var e = await Assert.ThrowsAsync<DatabricksException>(() => result.ReadRowsAsync().ToListAsync().AsTask());

            // assert
            Assert.Equal(
                "Could not download chunk 0 of statement st1 (HTTP 403). Check that this host can reach the workspace's cloud storage.",
                e.Message);
        }

        #endregion

        #region Retries

        [Theory]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.TooManyRequests)]
        public async Task RetriesUnprocessedPostTest(HttpStatusCode status)
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond(status);
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            await CreateClient().ExecuteStatementAsync("SELECT 1");

            // assert
            Assert.Equal(new[] {TimeSpan.FromSeconds(2)}, _time.Delays);
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task HonorsRetryAfterTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return response;
            });
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            await CreateClient().ExecuteStatementAsync("SELECT 1");

            // assert
            Assert.Equal(new[] {TimeSpan.FromSeconds(7)}, _time.Delays);
        }

        [Fact]
        public async Task DoesNotRetryPostServerErrorTest()
        {
            // setup: a 500 on submit may mean the statement ran, so it is not resubmitted
            var request = _mock.When(HttpMethod.Post, TestData.StatementsUrl).Respond(HttpStatusCode.InternalServerError);

            // act
            await Assert.ThrowsAsync<DatabricksException>(() => CreateClient().ExecuteStatementAsync("SELECT 1"));

            // assert
            Assert.Equal(1, _mock.GetMatchCount(request));
        }

        [Theory]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.GatewayTimeout)]
        public async Task RetriesGetServerErrorTest(HttpStatusCode status)
        {
            // setup
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond(status);
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl).Respond("application/json", TestData.Warehouse("RUNNING"));

            // act
            await CreateClient().GetWarehouseAsync();

            // assert
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task GivesUpAfterMaxRetriesTest()
        {
            // setup
            var request = _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond(HttpStatusCode.ServiceUnavailable);

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() => CreateClient().GetWarehouseAsync());

            // assert
            Assert.Equal(HttpStatusCode.ServiceUnavailable, e.StatusCode);
            Assert.Equal(ApiClient.MaxRetries + 1, _mock.GetMatchCount(request));
            Assert.Equal(new[] {TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)},
                _time.Delays);
        }

        [Theory]
        [InlineData("TEMPORARILY_UNAVAILABLE")]
        [InlineData("RESOURCE_EXHAUSTED")]
        public async Task ResubmitsTransientStatementFailureTest(string errorCode)
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Failed(errorCode, "try again"));
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            await CreateClient().ExecuteStatementAsync("SELECT 1");

            // assert
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task ConflictIsNotRetriedByDefaultTest()
        {
            // setup
            var request = _mock.When(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json",
                TestData.Failed("BAD_REQUEST", "[DELTA_CONCURRENT_APPEND] ConcurrentAppendException: Files were added"));

            // act
            await Assert.ThrowsAsync<DatabricksStatementException>(() =>
                CreateClient().ExecuteStatementAsync("CALL p()"));

            // assert
            Assert.Equal(1, _mock.GetMatchCount(request));
        }

        [Fact]
        public async Task ConflictIsRetriedWhenAllowedTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl).Respond("application/json",
                TestData.Failed("BAD_REQUEST", "[DELTA_CONCURRENT_APPEND] ConcurrentAppendException: Files were added"));
            _mock.Expect(HttpMethod.Post, TestData.StatementsUrl)
                .Respond("application/json", TestData.Succeeded(OneLongColumn, new[] {new[] {"1"}}));

            // act
            await CreateClient().ExecuteStatementAsync("MERGE ...", null,
                new StatementOptions {RetryOnConflict = true});

            // assert
            _mock.VerifyNoOutstandingExpectation();
        }

        [Theory]
        [InlineData("[DELTA_CONCURRENT_APPEND] Files were added", true)]
        [InlineData("io.delta.exceptions.ConcurrentDeleteReadException: ...", true)]
        [InlineData("MetadataChangedException", true)]
        [InlineData("[TABLE_OR_VIEW_NOT_FOUND] ...", false)]
        [InlineData(null, false)]
        public void IsConcurrencyConflictTest(string message, bool expected)
        {
            Assert.Equal(expected, ApiClient.IsConcurrencyConflict(message));
        }

        [Fact]
        public async Task OAuthTokenIsRefreshedOnceOnRejectionTest()
        {
            // setup
            _mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("old"));
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl)
                .WithHeaders("Authorization", "Bearer old")
                .Respond(HttpStatusCode.Forbidden, "application/json", "{\"error_code\":403,\"message\":\"Invalid access token.\"}");
            _mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("new"));
            _mock.Expect(HttpMethod.Get, TestData.WarehouseUrl)
                .WithHeaders("Authorization", "Bearer new")
                .Respond("application/json", TestData.Warehouse("RUNNING"));

            // act
            await CreateClient(TestData.OAuthSettings()).GetWarehouseAsync();

            // assert
            _mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task OAuthRejectedTwiceFailsTest()
        {
            // setup: a principal without permission keeps getting 403 after a refresh
            var tokenRequest = _mock.When(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("tok"));
            var request = _mock.When(HttpMethod.Get, TestData.WarehouseUrl).Respond(HttpStatusCode.Forbidden,
                "application/json", "{\"error_code\":\"PERMISSION_DENIED\",\"message\":\"No access to warehouse.\"}");

            // act
            var e = await Assert.ThrowsAsync<DatabricksException>(() =>
                CreateClient(TestData.OAuthSettings()).GetWarehouseAsync());

            // assert
            Assert.Equal(
                "Databricks GET /api/2.0/sql/warehouses/wh1 failed with HTTP 403 PERMISSION_DENIED: No access to warehouse.",
                e.Message);
            Assert.Equal(2, _mock.GetMatchCount(request));
            Assert.Equal(2, _mock.GetMatchCount(tokenRequest));
        }

        #endregion
    }
}
