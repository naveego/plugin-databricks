using System.Threading;
using System.Threading.Tasks;

namespace PluginDatabricks.API.Factory
{
    /// <summary>
    /// Personal access token: the token is used as-is
    /// </summary>
    public class PatTokenProvider : ITokenProvider
    {
        private readonly string _token;

        public PatTokenProvider(string token)
        {
            _token = token;
        }

        public Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_token);
        }

        public void Invalidate()
        {
        }

        public bool CanRefresh => false;
    }
}
