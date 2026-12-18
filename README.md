# plugin-databricks

AUGR publisher plugin for Databricks SQL warehouses (Unity Catalog). It discovers, reads and replicates data, and writes back through stored procedures. It talks to Databricks only over HTTPS: the SQL Warehouses API and the SQL Statement Execution API. No ODBC driver is needed.

> Status: phase 3 (discovery and read). `Connect`, schema discovery (all tables and views in scope, or a refresh with sample and count), query-based schemas, related entities (informational foreign keys) and `ReadStream` work. Write and replication are still to come.

## Requirements

- .NET Core 3.1 SDK (`netcoreapp3.1`)
- A Databricks workspace with Unity Catalog and a SQL warehouse

## Network

The agent host needs outbound HTTPS (443) to:

- the workspace host, for the REST APIs and the OAuth token endpoint;
- the workspace's cloud storage, which serves large query results through short-lived pre-signed URLs. On AWS this is `<region>.storage.cloud.databricks.com`; on Azure it is Azure storage.

## Build, test, publish

```sh
dotnet build PluginDatabricks.sln
dotnet test PluginDatabricks.sln

# Release zip, e.g. PluginDatabricks/bin/Release/netcoreapp3.1/linux-x64/plugin-databricks_1.0.0_linux_amd64.zip
dotnet publish PluginDatabricks/PluginDatabricks.csproj -c Release -r linux-x64   # or win-x64 / osx-x64
```

### Integration tests

Tests in `PluginIntegrationTest` and `DiscoverReadIntegrationTest` run against a real workspace. Each one is skipped unless its environment variables are set. They only read the built-in `samples` catalog.

```sh
export DATABRICKS_HOST=https://<workspace-host>
export DATABRICKS_WAREHOUSE_ID=<warehouse-id>
export DATABRICKS_TOKEN=<personal-access-token>               # PAT tests
export DATABRICKS_CLIENT_ID=<sp-application-id>               # OAuth M2M tests
export DATABRICKS_CLIENT_SECRET=<sp-oauth-secret>
dotnet test PluginDatabricks.sln --filter "FullyQualifiedName~IntegrationTest"
```

The zip version comes from `<Version>` in `PluginDatabricks.csproj`. Keep it in step with `version` in `manifest.json`.

## Settings

| Setting | Required | Description |
|---|---|---|
| `WorkspaceUrl` | yes | e.g. `https://adb-1234567890123456.7.azuredatabricks.net`. A bare hostname or a URL copied from the browser is accepted. |
| `WarehouseId` | yes | The last part of the warehouse's HTTP path (`/sql/1.0/warehouses/<id>`). |
| `AuthType` | yes | `OAuth M2M` (service principal, the default) or `Personal Access Token`. |
| `ClientId`, `ClientSecret` | for `OAuth M2M` | Service principal application ID and OAuth secret. |
| `AccessToken` | for `Personal Access Token` | A personal access token. |
| `DiscoveryScope` | no | Entries of `catalog` or `catalog.schema`. Use backticks for names containing dots. Empty means every catalog the credentials can see. |
| `DisableDiscovery` | no | Skip automatic discovery. |
| `WarehouseStartTimeoutSeconds` | no | How long to wait for a stopped warehouse to start. Default 600. |
| `ReplicationBatchSize` | no | Records per replication batch. Default 500. |

Only the credentials for the selected `AuthType` are used. Any others are ignored.

## Project layout

- `PluginDatabricks/`: the plugin (gRPC `Publisher` service from `Aunalytics.Sdk`)
- `PluginDatabricksTest/`: xunit tests. They run without a Databricks workspace.
- `manifest.json`: plugin metadata and the connection settings form
- `icon.png`: placeholder icon
