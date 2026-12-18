using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Newtonsoft.Json;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Factory
{
    /// <summary>
    /// OAuth machine-to-machine: exchanges a service principal's client ID and secret for an
    /// access token (client credentials grant), caches it, and fetches a new one before it expires
    /// </summary>
    public class OAuthM2MTokenProvider : ITokenProvider
    {
        /// <summary>
        /// The sql scope covers the Statement Execution and SQL Warehouses APIs
        /// </summary>
        public const string Scope = "sql";

        /// <summary>
        /// Fetch a new token this long before the current one expires
        /// </summary>
        public static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

        private readonly HttpClient _client;
        private readonly string _tokenUrl;
        private readonly string _clientId;
        private readonly string _clientSecret;
        private readonly Func<DateTime> _utcNow;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        private string _token;
        private DateTime _refreshAt = DateTime.MinValue;

        public OAuthM2MTokenProvider(HttpClient client, string workspaceUrl, string clientId, string clientSecret,
            Func<DateTime> utcNow = null)
        {
            _client = client;
            _tokenUrl = $"{workspaceUrl}/oidc/v1/token";
            _clientId = clientId;
            _clientSecret = clientSecret;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public bool CanRefresh => true;

        public async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken);
            try
            {
                if (_token != null && _utcNow() < _refreshAt)
                {
                    return _token;
                }

                var response = await RequestTokenAsync(cancellationToken);
                _token = response.AccessToken;

                // refresh ahead of expiry, but never sooner than halfway through a short-lived token
                var lifetime = TimeSpan.FromSeconds(response.ExpiresIn > 0 ? response.ExpiresIn : 3600);
                var margin = lifetime > RefreshMargin + RefreshMargin ? RefreshMargin : TimeSpan.FromTicks(lifetime.Ticks / 2);
                _refreshAt = _utcNow() + lifetime - margin;

                Logger.Debug($"Got OAuth access token, refreshing after {_refreshAt:O}");

                return _token;
            }
            finally
            {
                _lock.Release();
            }
        }

        public void Invalidate()
        {
            _refreshAt = DateTime.MinValue;
        }

        private async Task<TokenResponse> RequestTokenAsync(CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _tokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    {"grant_type", "client_credentials"},
                    {"scope", Scope}
                })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_clientId}:{_clientSecret}")));

            using var response = await _client.SendAsync(request, cancellationToken);
            // Content can be null on .NET Core 3.1 when the response has no body
            var body = response.Content == null ? "" : await response.Content.ReadAsStringAsync();

            TokenResponse tokenResponse = null;
            try
            {
                tokenResponse = JsonConvert.DeserializeObject<TokenResponse>(body);
            }
            catch (JsonException)
            {
                // reported below
            }

            if (!response.IsSuccessStatusCode || string.IsNullOrWhiteSpace(tokenResponse?.AccessToken))
            {
                var detail = tokenResponse?.ErrorDescription ?? tokenResponse?.Error ??
                             (string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body);
                throw new DatabricksAuthenticationException(
                    $"Could not get an OAuth access token for client ID {_clientId} (HTTP {(int) response.StatusCode}): {detail}. Check the client ID and secret, and that the secret has not expired.",
                    response.StatusCode, tokenResponse?.Error);
            }

            return tokenResponse;
        }
    }
}
