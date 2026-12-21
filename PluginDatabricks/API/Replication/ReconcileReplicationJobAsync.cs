using System;
using System.Threading;
using System.Threading.Tasks;
using Aunalytics.Sdk.Logging;
using Aunalytics.Sdk.Plugins;
using Newtonsoft.Json;
using PluginDatabricks.API.Factory;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Replication
{
    public static partial class Replication
    {
        public const string CatalogNameChange = "Catalog name changed";
        public const string SchemaNameChange = "Schema name changed";
        public const string GoldenNameChange = "Golden record name changed";
        public const string VersionNameChange = "Version name changed";
        public const string JobDataVersionChange = "Job data version changed";
        public const string ShapeDataVersionChange = "Shape data version changed";

        /// <summary>
        /// Prepares the golden and version tables for a replication job, the same way as the other
        /// database plugins: the tables are dropped and recreated when their names change or the
        /// job or shape data version goes up. Otherwise they are kept, and any new shape property
        /// gets a new column. The job's request is saved for the next comparison.
        /// </summary>
        /// <returns>The tables with their actual column types</returns>
        public static async Task<ReplicationTables> ReconcileReplicationJobAsync(IApiClient client,
            PrepareWriteRequest request, CancellationToken cancellationToken = default)
        {
            var form = JsonConvert.DeserializeObject<ConfigureReplicationFormData>(request.Replication.SettingsJson) ??
                       throw new Exception("The replication settings are empty.");
            var errors = form.ValidateReplicationFormData();
            if (errors.Count > 0)
            {
                throw new Exception($"The replication settings are not valid: {string.Join(" ", errors)}");
            }

            var jobId = request.DataVersions.JobId;
            var metaDataTable = GetMetaDataReplicationTable(form.CatalogName, form.SchemaName);
            var goldenTable = GetGoldenReplicationTable(request.Schema, form);
            var versionTable = GetVersionReplicationTable(request.Schema, form);

            Logger.Info(
                $"Replication job {jobId}: golden table {goldenTable.GetSafeName()}, version table {versionTable.GetSafeName()}");

            await EnsureTableAsync(client, metaDataTable, cancellationToken);
            var previous = await GetPreviousReplicationMetaDataAsync(client, metaDataTable, jobId, cancellationToken);

            var previousForm = previous?.Request?.Replication == null
                ? null
                : JsonConvert.DeserializeObject<ConfigureReplicationFormData>(previous.Request.Replication.SettingsJson);

            if (previous != null && previousForm != null)
            {

                var dropGoldenReason = "";
                var dropVersionReason = "";

                if (!SameName(previousForm.CatalogName, form.CatalogName))
                {
                    dropGoldenReason = CatalogNameChange;
                    dropVersionReason = CatalogNameChange;
                }

                if (!SameName(previousForm.SchemaName, form.SchemaName))
                {
                    dropGoldenReason = SchemaNameChange;
                    dropVersionReason = SchemaNameChange;
                }

                if (!SameName(previousForm.GoldenTableName, form.GoldenTableName))
                {
                    dropGoldenReason = GoldenNameChange;
                }

                if (!SameName(previousForm.VersionTableName, form.VersionTableName))
                {
                    dropVersionReason = VersionNameChange;
                }

                if (request.DataVersions.JobDataVersion > previous.Request.DataVersions.JobDataVersion)
                {
                    dropGoldenReason = JobDataVersionChange;
                    dropVersionReason = JobDataVersionChange;
                }

                if (request.DataVersions.ShapeDataVersion > previous.Request.DataVersions.ShapeDataVersion)
                {
                    dropGoldenReason = ShapeDataVersionChange;
                    dropVersionReason = ShapeDataVersionChange;
                }

                if (dropGoldenReason != "")
                {
                    Logger.Info($"Dropping previous golden table: {dropGoldenReason}");
                    await DropTableAsync(client, GetGoldenReplicationTable(previous.Request.Schema, previousForm),
                        cancellationToken);
                }

                if (dropVersionReason != "")
                {
                    Logger.Info($"Dropping previous version table: {dropVersionReason}");
                    await DropTableAsync(client, GetVersionReplicationTable(previous.Request.Schema, previousForm),
                        cancellationToken);
                }
            }

            var tables = new ReplicationTables
            {
                Golden = await EnsureTableAsync(client, goldenTable, cancellationToken),
                Version = await EnsureTableAsync(client, versionTable, cancellationToken)
            };

            await UpsertReplicationMetaDataAsync(client, metaDataTable, new ReplicationMetaData
            {
                Request = request,
                ReplicatedShapeId = request.Schema.Id,
                ReplicatedShapeName = request.Schema.Name,
                Timestamp = DateTime.UtcNow
            }, cancellationToken);

            return tables;
        }

        /// <summary>
        /// Unity Catalog names are case-insensitive
        /// </summary>
        private static bool SameName(string a, string b)
        {
            return string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
