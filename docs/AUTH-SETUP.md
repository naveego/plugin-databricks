# Setting up Databricks access for the Aunalytics Databricks plugin

This guide is for the Databricks administrator who sets up access for Aunalytics. It covers Databricks on **Microsoft Azure** and on **Amazon Web Services (AWS)**, and both ways the plugin can sign in:

| Option | Plugin `AuthType` | What you give Aunalytics | Recommended for |
|---|---|---|---|
| **A. Service principal with an OAuth secret** | `OAuth M2M` | Client ID and client secret | Production. Databricks recommends this for unattended integrations. |
| **B. Personal access token** | `Personal Access Token` | A token | Quick trials, or when OAuth is not an option |

Both options use the same workspace, SQL warehouse and Unity Catalog permissions. Only the credential is different.

Almost every step is the same on both clouds. Where they differ, the step says so. The differences are:

| | Azure Databricks | Databricks on AWS |
|---|---|---|
| Account console | https://accounts.azuredatabricks.net | https://accounts.cloud.databricks.com |
| Workspace hostname | `adb-1234567890123456.7.azuredatabricks.net` | `dbc-a1b2c3d4-e5f6.cloud.databricks.com`, or a custom name such as `mycompany.cloud.databricks.com` |
| Service principal type | Choose **Databricks managed**, not Microsoft Entra ID managed (see A1) | Only Databricks managed |
| Storage for large query results | Azure Storage (section 5) | Amazon S3 (section 5) |
| Private networking | Azure Private Link | AWS PrivateLink |

> Menu names in the Databricks UI change from time to time. If a label below doesn't match what you see, look for the nearest equivalent.

---

## 1. Before you start

You need:

- A **Databricks workspace with Unity Catalog enabled**. The plugin does not support the legacy `hive_metastore`. New workspaces on both clouds have Unity Catalog enabled automatically.
- A **SQL warehouse**. Serverless or Pro is recommended because they start quickly. The plugin starts a stopped warehouse automatically and waits for it.
- The right admin rights:
  - **Account admin**, to create a service principal in the account console.
  - **Workspace admin**, to assign it to the workspace and set entitlements.
  - **Owner or `MANAGE`** on the catalogs, schemas and procedures you will grant access to.

### Find the workspace URL and warehouse ID

1. In the workspace, open **SQL Warehouses** and select the warehouse.
2. Open the **Connection details** tab.
   - **Server hostname**. The plugin's **Workspace URL** is this with `https://` in front.
     - Azure: for example `adb-1234567890123456.7.azuredatabricks.net`.
     - AWS: for example `dbc-a1b2c3d4-e5f6.cloud.databricks.com`.
   - **HTTP path** looks like `/sql/1.0/warehouses/abcdef1234567890`. The last segment, `abcdef1234567890`, is the **Warehouse ID**.

---

## 2. Option A: service principal with an OAuth secret (recommended)

The plugin exchanges the client ID and secret for a one-hour access token as often as it needs one, using the OAuth client-credentials flow (`POST https://<workspace-host>/oidc/v1/token`). No user signs in, and the access isn't tied to any employee's account.

### A1. Create the service principal

1. Sign in to the account console:
   - Azure: **https://accounts.azuredatabricks.net**
   - AWS: **https://accounts.cloud.databricks.com**
2. Go to **User management → Service principals → Add service principal**.
3. Give it a recognisable name, such as `aunalytics-augr`.
   - **Azure:** choose **Databricks managed**. The plugin signs in with a Databricks OAuth secret from the workspace. It does not use Microsoft Entra ID client secrets.
   - **AWS:** there is no choice to make; service principals are always Databricks managed.
4. Open the new service principal and copy its **Application ID** (a GUID). This is the **Client ID**.

A workspace admin can also do this inside the workspace: **Settings → Identity and access → Service principals → Manage → Add service principal**.

### A2. Give it access to the workspace

1. In the account console, go to **Workspaces**, select the workspace, then **Permissions → Add permissions**.
2. Add the service principal with the **User** role.
3. In the workspace, go to **Settings → Identity and access → Service principals**. Select the service principal and make sure the **Databricks SQL access** entitlement is turned on. The SQL Statement Execution API requires it.

### A3. Generate the OAuth secret

1. Open the service principal, in the account console or in the workspace settings.
2. On its **Secrets** tab, click **Generate secret**.
3. **Set a lifetime explicitly.** The maximum is 365 days. A secret created without a lifetime expires after **14 days**.
4. Copy the **Secret** right away. Databricks shows it only once.

Secret lifecycle:
- A service principal can hold up to **5 secrets**. To rotate, create the new secret, update the plugin connection, and then delete the old secret. The job keeps running throughout.
- Databricks deletes secrets that have gone unused for **90 days**. A connection that runs on a schedule keeps its secret in use.
- Put the expiry date on a calendar. The connection stops working when the secret expires.

### A4. Grant permissions

Go to section 4. When you run the `GRANT` statements, use the **Application ID** as the principal, in backticks.

### A5. Enter the plugin settings

| Setting | Value |
|---|---|
| Workspace URL | Azure: `https://adb-….azuredatabricks.net`<br>AWS: `https://….cloud.databricks.com` |
| Warehouse ID | from section 1 |
| Auth Type | `OAuth M2M` |
| Client ID | the service principal's Application ID |
| Client Secret | the secret from A3 |

Send the secret to Aunalytics through a secure channel, or enter it directly in AUGR. Never send it by email or chat.

---

## 3. Option B: personal access token

The plugin sends the token with every request (`Authorization: Bearer <token>`). The token's **scope** limits which Databricks APIs it can call (see B2). Which data it can reach is decided by the permissions of the identity that owns it.

**Prefer a token that belongs to a service principal over one that belongs to a person.** A person's token stops working when that person leaves or loses access, and it carries all of their permissions, not only the ones the integration needs.

### B1. Make sure tokens are allowed

A workspace admin checks **Settings → Advanced → Personal access tokens** to confirm tokens are enabled. In **Permission settings** on the same page, the identity that will own the token needs **Can Use**.

### B2. Token scope: `sql` with Full access

Give the token exactly one scope: **`sql`** at the **Full access** level. It covers both APIs the plugin calls: running queries (`/api/2.0/sql/statements`) and checking and starting the SQL warehouse (`/api/2.0/sql/warehouses`).

Avoid these:
- **The "BI Tools" scope type, or the `sql` scope at "Restricted query".** Both give `sql:restricted-query`. That can run queries, but it can't call any other SQL API, including the warehouse check the plugin makes when it connects. The connection would fail.
- **No scope at all.** A token with no scopes gets full workspace access, more than the plugin needs. Also, if the workspace's PAT auto-scoping setting is on, a token that lives longer than 30 days is later narrowed to the APIs it was seen using.

The scope controls only which APIs the token can call. It doesn't grant access to any data; section 4 covers that.

### B3a. Create a token for a service principal (preferred)

1. Create the service principal and give it workspace access by following steps **A1 and A2** above.
2. Authenticate the Databricks CLI as that service principal. It is easiest to use the OAuth secret from **A3** in a CLI profile.
3. Create the token with the `sql` scope by calling the Token API through the CLI:
   ```
   databricks api post /api/2.0/token/create --json '{
     "comment": "Aunalytics AUGR",
     "lifetime_seconds": 31536000,
     "scopes": ["sql"]
   }'
   ```
   `31536000` seconds is 365 days, the maximum.
4. Copy the `token_value` from the output.

### B3b. Create a token for a user

1. In the workspace, click your user name (top right) and go to **Settings → Developer → Access tokens → Manage → Generate new token**.
2. Enter a comment such as `Aunalytics AUGR` and **set a lifetime explicitly**. The maximum is 365 days. A token created without a lifetime expires after **14 days**.
3. For the scope type, choose **Other APIs**, not **BI Tools**. Add the **sql** scope and set its access level to **Full access**.
4. Copy the token right away. It is shown only once.

### B4. Token lifecycle

- Tokens last at most **1 year**. A workspace admin can set a lower maximum.
- Databricks revokes tokens that have gone unused for **90 days**.
- To rotate, create a new token with the same scope, update the plugin connection, then revoke the old token.

### B5. Grant permissions

Go to section 4. Use the service principal's **Application ID**, or for a user token the user's **email address**, as the principal in backticks.

### B6. Enter the plugin settings

| Setting | Value |
|---|---|
| Workspace URL | Azure: `https://adb-….azuredatabricks.net`<br>AWS: `https://….cloud.databricks.com` |
| Warehouse ID | from section 1 |
| Auth Type | `Personal Access Token` |
| Access Token | the token from B3a or B3b |

---

## 4. Permissions (both options, both clouds)

In the examples below, replace `<principal>` with the service principal's Application ID, or with the user's email address for a user-owned token. Keep the backticks.

### 4.1 SQL warehouse

1. Go to **SQL Warehouses**, select the warehouse, and open **Permissions**.
2. Add the principal with **Can use**.

### 4.2 Reading data (discovery and reads)

The plugin discovers only the tables and views the principal can see, so these grants also decide what Aunalytics can see.

```sql
GRANT USE CATALOG ON CATALOG sales TO `<principal>`;
GRANT USE SCHEMA, SELECT ON SCHEMA sales.crm TO `<principal>`;   -- every table and view in the schema
-- or, for a single table:
GRANT SELECT ON TABLE sales.crm.customers TO `<principal>`;
```

Optional: to keep discovery to specific catalogs or schemas even when the principal can see more, fill in the plugin's **Discovery Scope** setting. Each entry is `catalog` or `catalog.schema`.

### 4.3 Replication (writing golden and version records)

The plugin creates its own tables, and the schema too if it doesn't exist yet. Grant whichever of these fits your setup.

```sql
-- Let the plugin create the replication schema itself:
GRANT USE CATALOG, CREATE SCHEMA ON CATALOG augr TO `<principal>`;

-- Or create the schema yourself and grant rights inside it:
CREATE SCHEMA IF NOT EXISTS augr.replication;
GRANT USE CATALOG ON CATALOG augr TO `<principal>`;
GRANT USE SCHEMA, CREATE TABLE, SELECT, MODIFY ON SCHEMA augr.replication TO `<principal>`;
```

The principal owns the tables it creates. That ownership lets it drop and recreate them when a job's data version changes.

### 4.4 Write-back (stored procedures)

Write-back calls Unity Catalog stored procedures. These need **Databricks Runtime 17.0 or later**, or a Databricks SQL warehouse version that supports `CREATE PROCEDURE`. If the warehouse doesn't support them, the plugin shows an error when the write is configured.

```sql
GRANT USE CATALOG ON CATALOG sales TO `<principal>`;
GRANT USE SCHEMA ON SCHEMA sales.app TO `<principal>`;
GRANT EXECUTE ON PROCEDURE sales.app.upsert_customer TO `<principal>`;
```

- A procedure declared with `SQL SECURITY INVOKER` runs with the caller's permissions. The principal then also needs rights on every table the procedure reads or modifies.
- A procedure declared with `SQL SECURITY DEFINER` runs with the owner's permissions, so `EXECUTE` is enough.
- Procedures with `OUT` or `INOUT` parameters are not supported.

---

## 5. Network requirements

Where the Aunalytics agent runs, outbound HTTPS (port 443) must be allowed to:

- **the workspace host**, for the APIs and the OAuth token endpoint:
  - Azure: `adb-….azuredatabricks.net`
  - AWS: `….cloud.databricks.com`
- **the cloud storage that Databricks uses to deliver large query results.** These are short-lived pre-signed URLs:
  - Azure: `*.blob.core.windows.net` and `*.dfs.core.windows.net`
  - AWS: `<region>.storage.cloud.databricks.com` and Amazon S3 (`*.s3.amazonaws.com` and `*.s3.<region>.amazonaws.com`)

If the workspace uses private networking (Azure Private Link or AWS PrivateLink), or the agent's network limits outbound traffic, make sure both are reachable from the agent.

If the workspace has IP access lists enabled, add the Aunalytics agent's outbound IP addresses.

---

## 6. Checking the setup

Before you send the details to Aunalytics, you can test the credentials yourself. `<workspace-host>` is the server hostname from section 1, on either cloud.

**Option A: get a token**
```
curl -s -u "<client-id>:<client-secret>" \
  -d "grant_type=client_credentials&scope=sql" \
  https://<workspace-host>/oidc/v1/token
```
A working setup returns JSON containing `access_token`.

**Both options: run a query.** Use the access token from the step above, or the personal access token.
```
curl -s -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
  -d '{"warehouse_id":"<warehouse-id>","statement":"SELECT current_user()","wait_timeout":"30s"}' \
  https://<workspace-host>/api/2.0/sql/statements
```
A working setup returns `"state":"SUCCEEDED"`, with the principal's identity in the result.

---

## 7. Troubleshooting

| Symptom in the plugin | Likely cause | Fix |
|---|---|---|
| `invalid_client` / 401 when getting a token | Client ID or secret wrong, or the secret has expired | Check the Application ID. Generate a new secret (A3). |
| `invalid_client` on Azure with a secret that is correct | The secret is a Microsoft Entra ID client secret, not a Databricks OAuth secret | Generate the secret on the service principal's **Secrets** tab in Databricks (A3). |
| 401 / 403 on API calls with a token | Token expired or revoked, tokens disabled, or no **Can Use** on tokens | Generate a new token (B3a or B3b). Check B1. |
| Token works for queries, but the connection fails on the warehouse check | The token has `sql:restricted-query` (BI Tools) instead of `sql` Full access | Create a new token with the `sql` scope at Full access (B2). |
| Scope error while running a query | Workspace requires another scope for Unity Catalog access (not documented) | Add the `unity-catalog` scope at **Read** to the token. |
| 403 on the warehouse | Missing **Can use** on the warehouse, or the **Databricks SQL access** entitlement is off | Section 4.1 and step A2. |
| Warehouse not found | Wrong Warehouse ID, or the warehouse is in another workspace | Section 1. |
| Connection times out while the warehouse starts | A classic warehouse that is slow to start | Raise **Warehouse Start Timeout** in the plugin settings, or use a serverless warehouse. |
| Discovery returns no tables | Principal has no `USE CATALOG` / `USE SCHEMA` / `SELECT`, or the Discovery Scope is set too narrowly | Section 4.2. |
| `PERMISSION_DENIED` during replication | Missing `CREATE SCHEMA`, or missing `CREATE TABLE` / `MODIFY` | Section 4.3. |
| Write configuration says stored procedures aren't supported | Warehouse or runtime is older than DBR 17.0 | Upgrade the warehouse channel or runtime. |
| No procedures listed when configuring write | Principal has no `EXECUTE`, or the procedure is outside the Discovery Scope | Section 4.4. |
| Large reads fail but small ones work | Outbound access to cloud storage (Azure Storage or Amazon S3) is blocked | Section 5. |
