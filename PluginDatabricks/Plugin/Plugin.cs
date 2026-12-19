using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Grpc.Core;
using Newtonsoft.Json;
using PluginDatabricks.API.Discover;
using PluginDatabricks.API.Factory;
using PluginDatabricks.API.Read;
using PluginDatabricks.API.Replication;
using PluginDatabricks.API.Write;
using PluginDatabricks.DataContracts;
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
        /// Builds the write-back form: a choice of the stored procedures in the Discovery Scope.
        /// Once one is chosen, returns a write schema with one property per procedure parameter.
        /// Problems (procedures not supported, none found, OUT parameters) are form errors.
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override async Task<ConfigureWriteResponse> ConfigureWrite(ConfigureWriteRequest request,
            ServerCallContext context)
        {
            Logger.SetLogPrefix("configure_write");
            Logger.Info("Configuring write...");

            var cancellationToken = context?.CancellationToken ?? default;
            var dataJson = request.Form?.DataJson ?? "";
            var stateJson = request.Form?.StateJson ?? "";
            var uiJson = Write.GetUIJson();

            ConfigureWriteResponse FormResponse(List<WriteStoredProcedure> procedures, IEnumerable<string> errors,
                Schema schema = null)
            {
                return new ConfigureWriteResponse
                {
                    Form = new ConfigurationFormResponse
                    {
                        DataJson = dataJson,
                        DataErrorsJson = "",
                        Errors = {errors},
                        SchemaJson = Write.GetSchemaJson(procedures),
                        UiJson = uiJson,
                        StateJson = stateJson
                    },
                    Schema = schema
                };
            }

            if (!IsConnected(context))
            {
                return new ConfigureWriteResponse();
            }

            List<WriteStoredProcedure> procedures;
            try
            {
                procedures = await Write.GetAvailableStoredProceduresAsync(_apiClient, _server.Settings,
                    cancellationToken);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                // shown on the form, so the call itself succeeds
                Logger.Error(e, e.Message);
                return FormResponse(new List<WriteStoredProcedure>(), new[] {e.Message});
            }

            if (string.IsNullOrWhiteSpace(dataJson) || dataJson == "{}")
            {
                return FormResponse(procedures, new string[0]);
            }

            try
            {
                var formData = JsonConvert.DeserializeObject<ConfigureWriteFormData>(dataJson);
                if (string.IsNullOrWhiteSpace(formData?.StoredProcedure))
                {
                    return FormResponse(procedures, new[] {"Choose a stored procedure."});
                }

                var procedure = procedures.Find(p =>
                    string.Equals(p.GetId(), formData.StoredProcedure, StringComparison.OrdinalIgnoreCase));
                if (procedure == null)
                {
                    return FormResponse(procedures, new[]
                    {
                        $"The stored procedure {formData.StoredProcedure} was not found in the Discovery Scope, or the credentials cannot see it."
                    });
                }

                var parameters = await Write.GetStoredProcedureParametersAsync(_apiClient, procedure,
                    cancellationToken);
                var (schema, errors) = Write.GetSchemaForStoredProcedure(procedure, parameters);

                Logger.Info(schema == null
                    ? $"Stored procedure {procedure.GetDisplayName()} cannot be written to: {string.Join(" ", errors)}"
                    : $"Configured write to {procedure.GetDisplayName()} with {schema.Properties.Count} parameters");

                return FormResponse(procedures, errors, schema);
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                Logger.Error(e, e.Message);
                return FormResponse(procedures, new[] {e.Message});
            }
        }

        /// <summary>
        /// Builds and validates the replication form (where the golden and version tables go)
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override Task<ConfigureReplicationResponse> ConfigureReplication(ConfigureReplicationRequest request,
            ServerCallContext context)
        {
            Logger.SetLogPrefix("configure_replication");
            Logger.Info($"Configuring replication for schema {request.Schema?.Name}...");

            var schemaJson = Replication.GetSchemaJson();
            var uiJson = Replication.GetUIJson();
            var dataJson = request.Form?.DataJson ?? "";
            var stateJson = request.Form?.StateJson ?? "";

            try
            {
                var errors = new List<string>();
                if (!string.IsNullOrWhiteSpace(dataJson) && dataJson != "{}")
                {
                    var formData = JsonConvert.DeserializeObject<ConfigureReplicationFormData>(dataJson);
                    errors = formData.ValidateReplicationFormData();
                }

                return Task.FromResult(new ConfigureReplicationResponse
                {
                    Form = new ConfigurationFormResponse
                    {
                        DataJson = dataJson,
                        Errors = {errors},
                        SchemaJson = schemaJson,
                        UiJson = uiJson,
                        StateJson = stateJson
                    }
                });
            }
            catch (Exception e)
            {
                Logger.Error(e, e.Message);
                return Task.FromResult(new ConfigureReplicationResponse
                {
                    Form = new ConfigurationFormResponse
                    {
                        DataJson = dataJson,
                        Errors = {e.Message},
                        SchemaJson = schemaJson,
                        UiJson = uiJson,
                        StateJson = stateJson
                    }
                });
            }
        }

        /// <summary>
        /// Prepares a write. For replication, creates or reconciles the golden and version tables.
        /// </summary>
        /// <param name="request"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override async Task<PrepareWriteResponse> PrepareWrite(PrepareWriteRequest request,
            ServerCallContext context)
        {
            Logger.SetLogPrefix(request.DataVersions?.JobId ?? "prepare_write");
            Logger.Info("Preparing write...");
            _server.WriteConfigured = false;

            if (!IsConnected(context))
            {
                return new PrepareWriteResponse();
            }

            var writeSettings = new WriteSettings
            {
                CommitSLA = request.CommitSlaSeconds,
                Schema = request.Schema,
                Replication = request.Replication,
                DataVersions = request.DataVersions
            };

            if (writeSettings.IsReplication())
            {
                Logger.Info($"Reconciling replication job {request.DataVersions?.JobId}");
                try
                {
                    writeSettings.ReplicationTables = await Replication.ReconcileReplicationJobAsync(_apiClient,
                        request, context?.CancellationToken ?? default);
                }
                catch (Exception e)
                {
                    Logger.Error(e, e.Message, context);
                    return new PrepareWriteResponse();
                }

                Logger.Info($"Reconciled replication job {request.DataVersions?.JobId}");
            }
            else
            {
                try
                {
                    writeSettings.StoredProcedure = await Write.PrepareStoredProcedureWriteAsync(_apiClient,
                        request.Schema, context?.CancellationToken ?? default);
                }
                catch (Exception e)
                {
                    Logger.Error(e, e.Message, context);
                    return new PrepareWriteResponse();
                }
            }

            _server.WriteSettings = writeSettings;
            _server.WriteConfigured = true;

            Logger.Info("Write prepared.");
            return new PrepareWriteResponse();
        }

        /// <summary>
        /// Writes records to Databricks and acknowledges each one
        /// </summary>
        /// <param name="requestStream"></param>
        /// <param name="responseStream"></param>
        /// <param name="context"></param>
        /// <returns></returns>
        public override async Task WriteStream(IAsyncStreamReader<Record> requestStream,
            IServerStreamWriter<RecordAck> responseStream, ServerCallContext context)
        {
            var cancellationToken = context?.CancellationToken ?? default;

            // gRPC allows one write at a time, and acks come from the stream and the batch timer
            var ackLock = new SemaphoreSlim(1, 1);

            async Task SendAck(RecordAck ack)
            {
                await ackLock.WaitAsync(cancellationToken);
                try
                {
                    await responseStream.WriteAsync(ack);
                }
                finally
                {
                    ackLock.Release();
                }
            }

            try
            {
                if (!IsConnected(context))
                {
                    return;
                }

                if (!_server.WriteConfigured || _server.WriteSettings == null)
                {
                    const string message = "The write is not prepared. Call PrepareWrite first.";
                    Logger.Error(null, message);
                    if (context != null)
                    {
                        context.Status = new Status(StatusCode.FailedPrecondition, message);
                    }

                    return;
                }

                var writeSettings = _server.WriteSettings;
                var inCount = 0;

                if (writeSettings.IsReplication())
                {
                    Logger.Info("Writing replication records to Databricks...");

                    var maxWait = writeSettings.CommitSLA > 0
                        ? TimeSpan.FromSeconds(Math.Max(0.1, writeSettings.CommitSLA / 2.0))
                        : TimeSpan.FromSeconds(10);
                    var writer = new ReplicationBatchWriter(_apiClient, writeSettings.ReplicationTables,
                        _server.Settings.ReplicationBatchSize, maxWait, SendAck, cancellationToken);
                    writer.Start();

                    try
                    {
                        while (await requestStream.MoveNext(cancellationToken) && _server.Connected &&
                               _server.WriteConfigured)
                        {
                            inCount++;
                            await writer.AddAsync(requestStream.Current);
                        }
                    }
                    finally
                    {
                        await writer.CompleteAsync();
                    }
                }
                else
                {
                    var prepared = writeSettings.StoredProcedure;
                    Logger.Info($"Writing records to stored procedure {prepared.Procedure.GetDisplayName()}...");

                    // one CALL per record, in order, each acked when it finishes
                    var failed = 0;
                    while (await requestStream.MoveNext(cancellationToken) && _server.Connected &&
                           _server.WriteConfigured)
                    {
                        var record = requestStream.Current;
                        inCount++;

                        var error = await Write.WriteRecordAsync(_apiClient, prepared, record, cancellationToken);
                        if (error != "")
                        {
                            failed++;
                        }

                        await SendAck(new RecordAck {CorrelationId = record.CorrelationId, Error = error});
                    }

                    Logger.Info($"Called {prepared.Procedure.GetDisplayName()} for {inCount} records: {inCount - failed} succeeded, {failed} failed.");
                }

                Logger.Info($"Received {inCount} records to write.");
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
            _server.WriteConfigured = false;
            _server.WriteSettings = null;
            _apiClient = null;

            // alert connection session to close
            _tcs?.TrySetResult(true);
            _tcs = null;

            Logger.Info("Disconnected");
            return Task.FromResult(new DisconnectResponse());
        }
    }
}
