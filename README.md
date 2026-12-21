# plugin-databricks

An AUGR publisher plugin for Databricks SQL warehouses on Unity Catalog. It discovers, reads and replicates data, and it writes data back through stored procedures.

The plugin reaches Databricks only over HTTPS, using the [SQL Warehouses API](https://docs.databricks.com/api/workspace/warehouses) and the [SQL Statement Execution API](https://docs.databricks.com/api/workspace/statementexecution). No ODBC or JDBC driver is needed.

Version 1.0.0. It was tested against an AWS-hosted workspace with a serverless SQL warehouse, using both kinds of authentication.

## Features

| Capability | How it works |
|---|---|
| Discover schemas | Lists every table and view in Unity Catalog, with their columns, comments and informational primary keys. A refresh adds a sample and a row count. |
| Query-based schemas | Any SQL the warehouse can run, read as written. |
| Related entities | Informational foreign keys, in both directions, including keys that point to another catalog. |
| Read | Streams rows. Large results are downloaded from cloud storage. |
| Replication | Writes golden and version records to Delta tables that the plugin creates and maintains. |
| Write-back | Calls a Unity Catalog stored procedure once per record. |

## Requirements

- A Databricks workspace with Unity Catalog. The legacy Hive metastore isn't supported.
- A SQL warehouse: serverless, pro or classic. The plugin starts the warehouse if it is stopped.
- Write-back needs stored procedures, which need Databricks SQL or Databricks Runtime 17.0 or later.
- Building needs the .NET SDK. The project targets `netcoreapp3.1`, and newer SDKs build it with an end-of-support warning. The published zips include the runtime, so the agent host needs no .NET install.

## Authentication

Choose one with the `AuthType` setting. Setting it up on the customer's side is described in the setup guide (see [Customer setup](#customer-setup)).

- **OAuth M2M** (the default and recommended option): a Databricks service principal with an OAuth secret.
  - The plugin gets a token from `https://<workspace>/oidc/v1/token` with the `sql` scope.
  - Tokens last an hour. The plugin refreshes them five minutes before they expire, and once more after a 401 or 403.
- **Personal Access Token:** a token for a user or a service principal.
  - Scoped tokens need the `sql` scope with Full access.
  - A token scoped to "BI Tools" (`sql:restricted-query`) can run queries but fails the warehouse check.

## Settings

| Setting | Required | Description |
|---|---|---|
| `WorkspaceUrl` | yes | For example `https://adb-1234567890123456.7.azuredatabricks.net` or `https://dbc-xxxxxxxx-xxxx.cloud.databricks.com`. A bare hostname, or a URL copied from the browser with a path or `?o=`, also works. Only `https` is allowed. |
| `WarehouseId` | yes | The last part of the warehouse's HTTP path (`/sql/1.0/warehouses/<id>`). |
| `AuthType` | yes | `OAuth M2M` (the default) or `Personal Access Token`. |
| `ClientId`, `ClientSecret` | for `OAuth M2M` | The service principal's application ID and OAuth secret. |
| `AccessToken` | for `Personal Access Token` | A personal access token. |
| `DiscoveryScope` | no | Entries of `catalog` or `catalog.schema`. Use backticks for names that contain dots. Empty means every catalog the credentials can see, except `system`, `hive_metastore` and `__databricks_internal`. Write-back lists procedures from the same scope. |
| `DisableDiscovery` | no | Skips automatic discovery of all schemas. Refreshing chosen schemas still works. |
| `WarehouseStartTimeoutSeconds` | no | How long to wait for a stopped warehouse to start. The default is 600. |
| `ReplicationBatchSize` | no | The most records written in one replication batch. The default is 500. |

Only the credentials for the chosen `AuthType` are used. Any others are ignored. Settings are never logged.

## Permissions

`<principal>` is the service principal's application ID, or the user's email address for a user's token. Keep the backticks.

| Needed for | Grant |
|---|---|
| Connecting | **Can use** on the SQL warehouse, and the **Databricks SQL access** entitlement |
| Discovery and reads | `USE CATALOG` on the catalog, and `USE SCHEMA` and `SELECT` on the schemas or tables |
| Replication | `USE CATALOG`, plus `USE SCHEMA`, `CREATE TABLE`, `MODIFY` and `SELECT` on the target schema. Also `CREATE SCHEMA` on the catalog if the schema doesn't exist yet. |
| Write-back | `USE CATALOG`, `USE SCHEMA`, and `EXECUTE` on the procedure. A `SQL SECURITY INVOKER` procedure also needs rights on every table it touches. |

```sql
GRANT USE CATALOG ON CATALOG sales TO `<principal>`;
GRANT USE SCHEMA, SELECT ON SCHEMA sales.crm TO `<principal>`;
GRANT USE SCHEMA, CREATE TABLE, MODIFY, SELECT ON SCHEMA sales.augr TO `<principal>`;
GRANT EXECUTE ON PROCEDURE sales.app.upsert_customer TO `<principal>`;
```

Discovery shows only what the principal can see, so the grants also decide what AUGR can see.

## Network

The agent host needs outbound HTTPS (port 443) to:

- **the workspace host**, for the REST APIs and the OAuth token endpoint.
- **the workspace's cloud storage.** Databricks serves large query results through short-lived pre-signed URLs:
  - AWS: `<region>.storage.cloud.databricks.com` and S3;
  - Azure: `*.blob.core.windows.net` and `*.dfs.core.windows.net`;
  - GCP: `storage.googleapis.com`.

  If this is blocked, small reads work but large ones fail.

If the workspace uses IP access lists, add the agent's outbound IP addresses to them.

## How it works

### Connection

Connect validates the settings, gets a token, and makes sure the warehouse is running.

- If the warehouse is stopped, Connect starts it and waits up to `WarehouseStartTimeoutSeconds`.
- It fails at once if the warehouse is being deleted.
- It then runs `SELECT 1`.

Every query runs through the Statement Execution API:
- The plugin waits up to 50 s for the first answer and then polls. Cancelling a call cancels the statement.
- Retries happen when:
  - the HTTP status is 429 or 503, for any request;
  - the HTTP status is 500, 502 or 504, for a GET;
  - Databricks reports `TEMPORARILY_UNAVAILABLE` or `RESOURCE_EXHAUSTED`.
- Each request gets up to three retries, waiting for `Retry-After` or backing off exponentially.

### Discovery

- **Listing:** tables and views come from each catalog's `information_schema`. Columns are joined from `information_schema.columns`.
  - In some catalogs that view is missing rows until a table is first queried. When a table comes back with no columns, the plugin reads them from a `SELECT * ... LIMIT 0` query instead, four tables at a time.
  - A catalog that can't be read is logged and skipped.
- **Schema IDs** are quoted three-part names, e.g. `` `sales`.`crm`.`customers` ``.
- **Descriptions:** table comments become schema descriptions, and column comments become property descriptions.
- **Keys:** informational primary keys mark key properties.
- **Refresh** adds a sample and a `COUNT(*)`. Counts larger than the 32-bit limit are reported as an estimate.
- **Query-based schemas:**
  - The sample comes from wrapping the query as `SELECT * FROM (<query>) LIMIT n`.
  - Statements that can't be wrapped, such as `SHOW TABLES`, run as written with a row limit.
  - A read sends the query unchanged.

### Type mapping

| Databricks | Property type | Published as |
|---|---|---|
| BOOLEAN | Bool | bool |
| TINYINT, SMALLINT, INT, BIGINT | Integer | integer |
| FLOAT, DOUBLE | Float | number |
| DECIMAL(p,s) | Decimal | string, keeping full precision |
| DATE | Date | string, e.g. `2026-01-15` |
| TIMESTAMP, TIMESTAMP_NTZ | Datetime | string; TIMESTAMP ends in `Z`, TIMESTAMP_NTZ doesn't |
| STRING, CHAR, VARCHAR(n ≤ 1024) | String | string |
| VARCHAR(n > 1024) | Text | string |
| BINARY | Blob | base64 string |
| ARRAY, MAP, STRUCT, VARIANT | Json | JSON text |
| INTERVAL, GEOGRAPHY, GEOMETRY and anything else | String | string |

### Read

- **Table reads:** a table schema's ID is parsed and quoted again before use, so it can only name a table.
- **Delivery:** reads of up to 10,000 rows come back inline. Larger reads, and reads with no limit, are downloaded from cloud storage in chunks.
- **Column matching:** columns are matched to properties by name, falling back to position.

### Replication

The replication form asks for a catalog, a schema, and a golden table name and a version table name. These are created, if needed, when the write is prepared:

- **The golden table** holds one row per golden record. It is keyed by `NaveegoReplicationRecordId`, and `NaveegoVersionIds` holds that record's version IDs as JSON.
- **The version table** holds one row per version. It is keyed by `NaveegoReplicationVersionRecordId`, with the golden record's ID alongside.
- **`NaveegoReplicationMetaData`** holds one row per job: the job's settings and the names of its tables.

Column types follow the shape's property types:

| Property type | Column type |
|---|---|
| Integer | BIGINT |
| Float | DOUBLE |
| Bool | BOOLEAN |
| Decimal | DECIMAL(38,18) |
| everything else | STRING |

Tables use Delta column mapping, so property names may contain spaces and punctuation. Each key column is `NOT NULL` and has an informational primary key.

When the write is prepared:
- **Rebuild:** both tables are dropped and recreated when a table name, the catalog or the schema changes, or when the job's or shape's data version goes up.
- **New properties:** a property added to the shape becomes a new column, and existing rows are kept. Columns for removed properties stay in the table.

Writing:
- **Batches:** records are buffered and written as one MERGE per table.
  - A batch is written when it reaches `ReplicationBatchSize`, when its oldest record has waited the job's commit SLA or 30 s, whichever is smaller (30 s if the job has none), or when the stream ends.
  - Statements are split to stay under Databricks' limit of 10,000 parameters.
  - A record repeated within a batch counts once, using its last copy.
- **Deletes:** a golden record with no data is deleted along with its versions. Versions that a record no longer lists are deleted too.
- **Values:** each value is cast to its column type. Whole numbers bound for integer columns lose any `.0`, which Databricks' strict casts would otherwise reject.
- **Errors:** if a batch fails, the plugin rewrites it one record at a time, so only the bad records' acks carry the error.
- **Write conflicts:** MERGE and DELETE are safe to repeat, so they are retried after a Delta write conflict.

### Write-back

Write-back calls a Unity Catalog stored procedure once per record, and the record is acked when its call finishes.

- **Form:** the write form lists the procedures in the Discovery Scope. Choosing one returns a write schema with one property per parameter, typed from the parameter's SQL type.
  - Comments and default values appear in the property descriptions.
  - Procedures with `OUT` or `INOUT` parameters are rejected on the form.
- **Prepare:** PrepareWrite reads the procedure and its parameters again. If the procedure is gone or has changed so that it can't be used, the call fails.
- **Arguments** are passed by position, each converted to its parameter's type:

  | Parameter type | Conversion |
  |---|---|
  | STRING | none |
  | ARRAY, MAP, STRUCT | `from_json` in FAILFAST mode, so malformed JSON fails the record instead of becoming nulls |
  | VARIANT | `parse_json` |
  | BINARY | decoded from base64 |
  | anything else | `CAST` |

  - Empty values become `NULL`, except for string parameters.
  - Named arguments aren't used, because Databricks fails a named argument that casts to a timestamp with an internal error.
- **Unmapped parameters:** a parameter with a default gets its default expression. One without a default fails the record with "requires X, which is not mapped on the job".
- **Errors:** a failed call fails only that record, with the Databricks error on its ack.
- **No retries:** calls are never retried, because a procedure may not be idempotent.
- **Speed:** expect about 0.5–2 s per record on a running warehouse.
- **Support check:**
  - The plugin reads `current_version()` and refuses a Databricks Runtime older than 17.
  - A SQL warehouse reports only its Databricks SQL version, so for it the check is whether any procedures can be listed.
  - Errors name the version the warehouse reported.

## Troubleshooting

| Symptom | Likely cause |
|---|---|
| `Could not get an OAuth access token ... (HTTP 401): invalid_client` | Wrong client ID or secret, or the secret has expired |
| HTTP 403 on connect | Expired or revoked PAT, a token without the `sql` scope, or no **Can use** on the warehouse |
| `... did not start within 600 seconds` | A classic warehouse that is slow to start. Raise `WarehouseStartTimeoutSeconds`. |
| Discovery returns nothing | Missing `USE CATALOG`, `USE SCHEMA` or `SELECT`, or a `DiscoveryScope` that is too narrow |
| Small reads work but large ones fail | Outbound access to cloud storage is blocked (see [Network](#network)) |
| `PERMISSION_DENIED` when preparing replication | Missing `CREATE SCHEMA` (new schema), or missing `CREATE TABLE` or `MODIFY` |
| `No stored procedures were found ...` on the write form | No procedures in scope, no `EXECUTE`, or a warehouse without procedure support |
| `CAST_INVALID_INPUT` on a record ack | A value doesn't fit the column or parameter type. The message names the value and type. |

Logs go to the agent's log directory. Every statement the plugin runs also appears in the workspace's **Query History**, under the principal's name, with its full error.

## Customer setup

How the customer creates a service principal or token and grants access is written up in a separate guide for Azure and AWS: [docs/AUTH-SETUP.md](docs/AUTH-SETUP.md).

## Development

```sh
dotnet build PluginDatabricks.sln
dotnet test PluginDatabricks.sln        # unit tests; integration tests are skipped
```

### Project layout

- `PluginDatabricks/`: the plugin.
  - `Program.cs` starts the gRPC server and prints the plugin handshake.
  - `Plugin/Plugin.cs` implements the `Publisher` service from `Aunalytics.Sdk`.
  - `Helper/` holds settings and server state.
  - `API/Factory/` holds the Databricks client: tokens, the warehouse, statements, retries and result downloads.
  - `API/Discover/`, `API/Read/`, `API/Replication/` and `API/Write/` hold the code for each feature.
  - `API/Utility/` holds identifiers, the scope parser and type conversion.
  - `DataContracts/` holds the API and form types.
- `PluginDatabricksTest/`: xunit tests.
  - Unit tests use a fake client (`FakeApiClient`) or mocked HTTP, and need no workspace.
  - Classes ending in `IntegrationTest` need a real workspace.
- `manifest.json`: plugin metadata and the connection settings form.
- `icon.png`: the plugin icon, referenced by `iconFile` in the manifest.

### Integration tests

The integration tests (`PluginIntegrationTest`, `DiscoverReadIntegrationTest`, `ReplicationIntegrationTest` and `WriteIntegrationTest`) run against a real workspace. Each is skipped unless its environment variables are set.

- **Reading:** most only read the built-in `samples` catalog.
- **Writing:**
  - `ReplicationIntegrationTest` and `WriteIntegrationTest` create tables in `DATABRICKS_TEST_SCHEMA`, and drop them when they finish. `WriteIntegrationTest` also creates stored procedures there.
  - They use the service principal if one is configured, otherwise the PAT.
  - That identity needs `USE CATALOG`, plus `USE SCHEMA`, `CREATE TABLE`, `MODIFY` and `SELECT` on the schema. `WriteIntegrationTest` also needs `CREATE FUNCTION`.

```sh
export DATABRICKS_HOST=https://<workspace-host>
export DATABRICKS_WAREHOUSE_ID=<warehouse-id>
export DATABRICKS_TOKEN=<personal-access-token>         # PAT tests
export DATABRICKS_CLIENT_ID=<sp-application-id>         # OAuth M2M tests
export DATABRICKS_CLIENT_SECRET=<sp-oauth-secret>
export DATABRICKS_TEST_SCHEMA=<catalog>.<schema>        # replication and write-back tests
dotnet test PluginDatabricks.sln --filter "FullyQualifiedName~IntegrationTest"
```

The full suite takes about three minutes against a serverless warehouse.

### Debugging

`.vscode/launch.json` runs the plugin under the debugger. On start it prints a handshake line such as `1|1|tcp|localhost:PORT|grpc`, then serves gRPC on that port until stdin closes. You can point a gRPC client, or an AUGR agent configured for local plugins, at that port.

### Packaging

Publish once per platform:

```sh
for rid in win-x64 linux-x64 osx-x64; do
  dotnet publish PluginDatabricks/PluginDatabricks.csproj -c Release -r $rid
done
```

- **Output:** each publish is self-contained (it includes the .NET runtime). It produces a zip next to its publish folder:
  - `PluginDatabricks/bin/Release/netcoreapp3.1/win-x64/plugin-databricks_<version>_windows_amd64.zip`
  - `PluginDatabricks/bin/Release/netcoreapp3.1/linux-x64/plugin-databricks_<version>_linux_amd64.zip`
  - `PluginDatabricks/bin/Release/netcoreapp3.1/osx-x64/plugin-databricks_<version>_darwin_amd64.zip`
- **Contents:** each zip holds the executable (`PluginDatabricks` or `PluginDatabricks.exe`), its libraries, `manifest.json`, `icon.png` and `LICENSE`. Each is about 35 MB.
- **Placeholders:** `$GOOS` and `$GOARCH` in the manifest are filled in when the plugin is uploaded, as for the other plugins.

### Releasing a new version

1. Update `<Version>` in `PluginDatabricks/PluginDatabricks.csproj`, and `version` and `versionDescription` in `manifest.json`. Keep them the same.
2. Run the unit tests and the integration tests.
3. Publish all three platforms (see [Packaging](#packaging)), then upload the zips as for the other plugins.
