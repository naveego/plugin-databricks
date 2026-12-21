using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PluginDatabricks.Helper;

namespace PluginDatabricks.API.Factory
{
    public class ApiClientFactory : IApiClientFactory
    {
        /// <summary>
        /// Long enough for a statement submit that waits 50s, or slow response headers on a large download
        /// </summary>
        public static readonly TimeSpan HttpTimeout = TimeSpan.FromMinutes(5);

        private static readonly Lazy<HttpClient> SharedClient =
            new Lazy<HttpClient>(() => new HttpClient {Timeout = HttpTimeout});

        private readonly HttpClient _client;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<DateTime> _utcNow;

        public ApiClientFactory() : this(null)
        {
        }

        /// <summary>
        /// </summary>
        /// <param name="handler">HTTP handler to use instead of the network, for tests</param>
        /// <param name="delay">Replaces Task.Delay for polling and retries, for tests</param>
        /// <param name="utcNow">Replaces the clock, for tests</param>
        public ApiClientFactory(HttpMessageHandler handler, Func<TimeSpan, CancellationToken, Task> delay = null,
            Func<DateTime> utcNow = null)
        {
            _client = handler == null
                ? SharedClient.Value
                : new HttpClient(handler, false) {Timeout = HttpTimeout};
            _delay = delay;
            _utcNow = utcNow;
        }

        public IApiClient CreateApiClient(Settings settings)
        {
            ITokenProvider tokenProvider = settings.IsOAuthM2M()
                ? (ITokenProvider) new OAuthM2MTokenProvider(_client, settings.GetWorkspaceUrl(), settings.ClientId,
                    settings.ClientSecret, _utcNow)
                : new PatTokenProvider(settings.AccessToken);

            return new ApiClient(_client, settings, tokenProvider, _delay, _utcNow);
        }
    }
}
