using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using PluginDatabricks.API.Factory;
using PluginDatabricksTest.TestHelpers;
using RichardSzalay.MockHttp;
using Xunit;

namespace PluginDatabricksTest.API
{
    public class TokenProviderTest
    {
        private static OAuthM2MTokenProvider CreateProvider(MockHttpMessageHandler mock, FakeTime time)
        {
            return new OAuthM2MTokenProvider(new HttpClient(mock), TestData.Host, TestData.ClientId,
                TestData.ClientSecret, time.UtcNow);
        }

        [Fact]
        public async Task OAuthRequestShapeTest()
        {
            // setup
            var mock = new MockHttpMessageHandler();
            var expectedBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes("client-id:client-secret"));
            mock.Expect(HttpMethod.Post, TestData.TokenUrl)
                .WithHeaders("Authorization", $"Basic {expectedBasic}")
                .WithFormData("grant_type", "client_credentials")
                .WithFormData("scope", "sql")
                .Respond("application/json", TestData.Token("tok1"));
            var provider = CreateProvider(mock, new FakeTime());

            // act
            var token = await provider.GetTokenAsync();

            // assert
            Assert.Equal("tok1", token);
            Assert.True(provider.CanRefresh);
            mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task OAuthCachesTokenTest()
        {
            // setup
            var mock = new MockHttpMessageHandler();
            var request = mock.When(HttpMethod.Post, TestData.TokenUrl)
                .Respond("application/json", TestData.Token("tok1"));
            var provider = CreateProvider(mock, new FakeTime());

            // act
            await provider.GetTokenAsync();
            var token = await provider.GetTokenAsync();

            // assert
            Assert.Equal("tok1", token);
            Assert.Equal(1, mock.GetMatchCount(request));
        }

        [Fact]
        public async Task OAuthRefreshesBeforeExpiryTest()
        {
            // setup
            var mock = new MockHttpMessageHandler();
            mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("tok1"));
            mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("tok2"));
            var time = new FakeTime();
            var provider = CreateProvider(mock, time);

            // act + assert
            Assert.Equal("tok1", await provider.GetTokenAsync());

            // 54 minutes in: still more than 5 minutes left
            time.Now += TimeSpan.FromMinutes(54);
            Assert.Equal("tok1", await provider.GetTokenAsync());

            // 56 minutes in: inside the 5 minute refresh margin
            time.Now += TimeSpan.FromMinutes(2);
            Assert.Equal("tok2", await provider.GetTokenAsync());

            mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task OAuthShortLivedTokenRefreshesHalfwayTest()
        {
            // setup
            var mock = new MockHttpMessageHandler();
            mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("tok1", 300));
            mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("tok2", 300));
            var time = new FakeTime();
            var provider = CreateProvider(mock, time);

            // act + assert
            Assert.Equal("tok1", await provider.GetTokenAsync());
            time.Now += TimeSpan.FromSeconds(149);
            Assert.Equal("tok1", await provider.GetTokenAsync());
            time.Now += TimeSpan.FromSeconds(2);
            Assert.Equal("tok2", await provider.GetTokenAsync());
        }

        [Fact]
        public async Task OAuthInvalidateTest()
        {
            // setup
            var mock = new MockHttpMessageHandler();
            mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("tok1"));
            mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("tok2"));
            var provider = CreateProvider(mock, new FakeTime());

            // act
            await provider.GetTokenAsync();
            provider.Invalidate();
            var token = await provider.GetTokenAsync();

            // assert
            Assert.Equal("tok2", token);
            mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task OAuthInvalidClientTest()
        {
            // setup: the response Databricks sends for a wrong client ID or secret
            var mock = new MockHttpMessageHandler();
            mock.When(HttpMethod.Post, TestData.TokenUrl).Respond(HttpStatusCode.Unauthorized, "application/json",
                "{\"error\":\"invalid_client\",\"error_id\":\"x\",\"error_description\":\"Client authentication failed\"}");
            var provider = CreateProvider(mock, new FakeTime());

            // act
            var e = await Assert.ThrowsAsync<DatabricksAuthenticationException>(() => provider.GetTokenAsync());

            // assert
            Assert.Equal(HttpStatusCode.Unauthorized, e.StatusCode);
            Assert.Equal("invalid_client", e.ErrorCode);
            Assert.Contains("client ID client-id (HTTP 401): Client authentication failed", e.Message);
            Assert.DoesNotContain(TestData.ClientSecret, e.Message);
        }

        [Fact]
        public async Task OAuthConcurrentCallsShareOneRequestTest()
        {
            // setup
            var mock = new MockHttpMessageHandler();
            var request = mock.When(HttpMethod.Post, TestData.TokenUrl);
            request.Respond(async () =>
                {
                    await Task.Delay(50);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(TestData.Token("tok1"), Encoding.UTF8, "application/json")
                    };
                });
            var provider = CreateProvider(mock, new FakeTime());

            // act
            var tokens = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => provider.GetTokenAsync()));

            // assert
            Assert.All(tokens, t => Assert.Equal("tok1", t));
            Assert.Equal(1, mock.GetMatchCount(request));
        }

        [Fact]
        public async Task PatTokenProviderTest()
        {
            var provider = new PatTokenProvider("dapi-x");

            provider.Invalidate();

            Assert.Equal("dapi-x", await provider.GetTokenAsync());
            Assert.False(provider.CanRefresh);
        }

        [Fact]
        public async Task FactoryUsesPatForPatAuthTypeTest()
        {
            // setup: client credentials are present but must be ignored
            var mock = new MockHttpMessageHandler();
            mock.Expect(HttpMethod.Get, TestData.WarehouseUrl)
                .WithHeaders("Authorization", $"Bearer {TestData.Pat}")
                .Respond("application/json", TestData.Warehouse("RUNNING"));
            var settings = TestData.PatSettings();
            settings.ClientId = TestData.ClientId;
            settings.ClientSecret = TestData.ClientSecret;
            var client = new ApiClientFactory(mock).CreateApiClient(settings);

            // act
            await client.GetWarehouseAsync();

            // assert
            mock.VerifyNoOutstandingExpectation();
        }

        [Fact]
        public async Task FactoryUsesOAuthForOAuthAuthTypeTest()
        {
            // setup: an access token is present but must be ignored
            var mock = new MockHttpMessageHandler();
            mock.Expect(HttpMethod.Post, TestData.TokenUrl).Respond("application/json", TestData.Token("oauth-tok"));
            mock.Expect(HttpMethod.Get, TestData.WarehouseUrl)
                .WithHeaders("Authorization", "Bearer oauth-tok")
                .Respond("application/json", TestData.Warehouse("RUNNING"));
            var settings = TestData.OAuthSettings();
            settings.AccessToken = TestData.Pat;
            var client = new ApiClientFactory(mock).CreateApiClient(settings);

            // act
            await client.GetWarehouseAsync();

            // assert
            mock.VerifyNoOutstandingExpectation();
        }
    }
}
