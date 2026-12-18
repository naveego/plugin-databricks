using PluginDatabricks.Helper;

namespace PluginDatabricks.API.Factory
{
    public interface IApiClientFactory
    {
        IApiClient CreateApiClient(Settings settings);
    }
}
