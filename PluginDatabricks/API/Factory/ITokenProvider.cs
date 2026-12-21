using System.Threading;
using System.Threading.Tasks;

namespace PluginDatabricks.API.Factory
{
    public interface ITokenProvider
    {
        /// <summary>
        /// Gets a bearer token for Databricks REST calls
        /// </summary>
        Task<string> GetTokenAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Drops any cached token, so the next GetTokenAsync fetches a new one
        /// </summary>
        void Invalidate();

        /// <summary>
        /// True when Invalidate can produce a different token (OAuth), false for a fixed token (PAT)
        /// </summary>
        bool CanRefresh { get; }
    }
}
