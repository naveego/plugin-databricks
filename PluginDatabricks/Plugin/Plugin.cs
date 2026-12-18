using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using PluginDatabricks.API.Discover;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Read;
using PluginDatabricks.Helper;

namespace PluginDatabricks.Plugin
{
    public class Plugin : Publisher.PublisherBase
    {
        private readonly ServerStatus _server;
        private readonly IApiClientFactory _apiClientFactory;
        private IApiClient _apiClient;
        private TaskCompletionSource<bool> _tcs;

        public Plugin() : this(null)
        {
        }

        /// <summary>
        /// </summary>
        /// <param name="apiClientFactory">Factory for the Databricks client; tests pass one with a mocked HTTP handler</param>
        public Plugin(IApiClientFactory apiClientFactory)
        {
            _apiClientFactory = apiClientFactory ?? new ApiClientFactory();
            _server = new ServerStatus
            {
                Connected = false,
                WriteConfigured = false
            };
        }

        /// <summary>
        /// Configures the plugin
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override Task<ConfigureResponse> Configure(ConfigureRequest request, ServerCallContext context)
        {
            Logger.Debug("Got configure request");
            Logger.Debug(JsonConvert.SerializeObject(request, Formatting.Indented));

            // ensure all directories are created
            Directory.CreateDirectory(request.TemporaryDirectory);
            Directory.CreateDirectory(request.PermanentDirectory);
            Directory.CreateDirectory(request.LogDirectory);

            // configure logger
            Logger.SetLogLevel(request.LogLevel);
            Logger.Init(request.LogDirectory);

            _server.Config = request;

            return Task.FromResult(new ConfigureResponse());
        }

        /// <summary>
        /// Establishes a connection with Databricks: validates the settings, gets a token, makes sure
        /// the SQL warehouse is running (starting it if needed) and runs a test query.
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns>A message indicating connection success</returns>
        public override async Task<ConnectResponse> Connect(ConnectRequest request, ServerCallContext context)
        {
            Logger.SetLogPrefix("connect");
            Logger.Info("Connecting...");

            // validate settings passed in
            // settings contain secrets, so they are never logged
            try
            {
                var settings = JsonConvert.DeserializeObject<Settings>(request.SettingsJson ?? "") ??
                               throw new Exception("Settings are empty");
                settings.Validate();
                _server.Settings = settings;
            }
            catch (Exception e)
            {
                // the error is returned in the response, so the call status is left OK
                Logger.Error(e, e.Message);
                _server.Connected = false;
                _apiClient = null;
                return new ConnectResponse
                {
                    OauthStateJson = request.OauthStateJson,
                    ConnectionError = "",
                    OauthError = "",
                    SettingsError = e.Message
                };
            }

            Logger.Info($"Settings validated (auth type: {_server.Settings.AuthType})");

            // test the credentials and warehouse
            try
            {
                var apiClient = _apiClientFactory.CreateApiClient(_server.Settings);
                await apiClient.TestConnectionAsync(context?.CancellationToken ?? default);
                _apiClient = apiClient;
            }
            catch (Exception e)
            {
                Logger.Error(e, e.Message);
                _server.Connected = false;
                _apiClient = null;
                return new ConnectResponse
                {
                    OauthStateJson = request.OauthStateJson,
                    ConnectionError =
                        $"Could not connect to Databricks using {_server.Settings.AuthType}: {e.Message}",
                    OauthError = "",
                    SettingsError = ""
                };
            }

            _server.Connected = true;

            Logger.Info("Connected");

            return new ConnectResponse
            {
                OauthStateJson = request.OauthStateJson,
                ConnectionError = "",
                OauthError = "",
                SettingsError = ""
            };
        }

        public override async Task ConnectSession(ConnectRequest request,
            IServerStreamWriter<ConnectResponse> responseStream, ServerCallContext context)
        {
            Logger.SetLogPrefix("connect_session");
            Logger.Info("Connecting session...");

            // create task to wait for disconnect to be called
            _tcs?.TrySetResult(true);
            _tcs = new TaskCompletionSource<bool>();
            var tcs = _tcs;

            // call connect method
            var response = await Connect(request, context);

            await responseStream.WriteAsync(response);

            Logger.Info("Session connected.");

            // wait for disconnect to be called
            await tcs.Task;
        }

        /// <summary>
        /// Discovers tables and views in Unity Catalog (mode ALL), or refreshes the given schemas
        /// with current columns, a sample and a count (mode REFRESH)
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns>Discovered schemas</returns>
        public override async Task<DiscoverSchemasResponse> DiscoverSchemas(DiscoverSchemasRequest request,
            ServerCallContext context)
        {
            Logger.SetLogPrefix("discover");
            Logger.Info("Discovering Schemas...");

            var response = new DiscoverSchemasResponse();
            var cancellationToken = context?.CancellationToken ?? default;

            if (!IsConnected(context))
            {
                return response;
            }

            try
            {
                if (request.Mode == DiscoverSchemasRequest.Types.Mode.All)
                {
                    if (_server.Settings.DisableDiscovery)
                    {
                        Logger.Info("Discovery is disabled. Skipping.");
                        return response;
                    }

                    response.Schemas.AddRange(await Discover.GetAllSchemas(_apiClient, _server.Settings,
                        cancellationToken).ToListAsync(cancellationToken));
                }
                else
                {
                    Logger.Info($"Refresh schemas attempted: {request.ToRefresh.Count}");

                    var sampleSize = (int) Math.Min(request.SampleSize, int.MaxValue);
                    response.Schemas.AddRange(await Discover.GetRefreshSchemas(_apiClient, request.ToRefresh,
                        sampleSize, cancellationToken).ToListAsync(cancellationToken));
                }

                Logger.Info($"Schemas returned: {response.Schemas.Count}");
                return response;
            }
            catch (Exception e)
            {
                Logger.Error(e, e.Message, context);
                return new DiscoverSchemasResponse();
            }
        }

        /// <summary>
        /// Discovers the informational foreign keys of the given table schemas
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override async Task<DiscoverRelatedEntitiesResponse> DiscoverRelatedEntities(
            DiscoverRelatedEntitiesRequest request, ServerCallContext context)
        {
            Logger.SetLogPrefix("discover-related");
            Logger.Info("Discovering Related Entities...");

            var response = new DiscoverRelatedEntitiesResponse();
            var cancellationToken = context?.CancellationToken ?? default;

            if (!IsConnected(context))
            {
                return response;
            }

            try
            {
                Logger.Info($"Related entity schemas attempted: {request.ToRelate.Count}");

                response.RelatedEntities.AddRange(await Discover.GetAllRelatedEntities(_apiClient, request.ToRelate,
                    cancellationToken).ToListAsync(cancellationToken));

                Logger.Info($"Related entities returned: {response.RelatedEntities.Count}");
                return response;
            }
            catch (Exception e)
            {
                Logger.Error(e, e.Message, context);
                return new DiscoverRelatedEntitiesResponse();
            }
        }

        /// <summary>
        /// Publishes a stream of records for a schema
        /// </summary>
        /// <param name="request"></param>
        /// <param name="responseStream"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override async Task ReadStream(ReadRequest request, IServerStreamWriter<Record> responseStream,
            ServerCallContext context)
        {
            try
            {
                var schema = request.Schema;
                var limit = request.Limit;
                var limitFlag = limit != 0;
                long recordsCount = 0;

                Logger.SetLogPrefix(request.JobId);
                Logger.Info($"Publishing records for schema {schema.Name}...");

                if (!IsConnected(context))
                {
                    return;
                }

                var records = Read.ReadRecords(_apiClient, schema, limitFlag ? limit : 0,
                    context?.CancellationToken ?? default);

                await foreach (var record in records)
                {
                    // stop publishing if the limit has been reached or the plugin was disconnected
                    if (limitFlag && recordsCount == limit || !_server.Connected)
                    {
                        break;
                    }

                    await responseStream.WriteAsync(record);
                    recordsCount++;
                }

                Logger.Info($"Published {recordsCount} records");
            }
            catch (Exception e)
            {
                Logger.Error(e, e.Message, context);
            }
        }

        /// <summary>
        /// True when Connect succeeded. Otherwise sets an error status on the call.
        /// </summary>
        private bool IsConnected(ServerCallContext context)
        {
            if (_server.Connected && _apiClient != null && _server.Settings != null)
            {
                return true;
            }

            const string message = "The plugin is not connected. Call Connect first.";
            Logger.Error(null, message);
            if (context != null)
            {
                context.Status = new Status(StatusCode.FailedPrecondition, message);
            }

            return false;
        }

        /// <summary>
        /// Handles disconnect requests from the agent
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override Task<DisconnectResponse> Disconnect(DisconnectRequest request, ServerCallContext context)
        {
            // clear connection
            _server.Connected = false;
            _server.Settings = null;
            _apiClient = null;

            // alert connection session to close
            _tcs?.TrySetResult(true);
            _tcs = null;

            Logger.Info("Disconnected");
            return Task.FromResult(new DisconnectResponse());
        }
    }
}
