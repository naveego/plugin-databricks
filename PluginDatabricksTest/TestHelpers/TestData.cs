using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using PluginDatabricks.API.Utility;
using PluginDatabricks.Helper;

namespace PluginDatabricksTest.TestHelpers
{
    public static class TestData
    {
        public const string Host = "https://adb-1.2.azuredatabricks.net";
        public const string WarehouseId = "wh1";
        public const string Pat = "dapi-test-token";
        public const string ClientId = "client-id";
        public const string ClientSecret = "client-secret";

        public const string WarehouseUrl = Host + "/api/2.0/sql/warehouses/" + WarehouseId;
        public const string StatementsUrl = Host + "/api/2.0/sql/statements";
        public const string TokenUrl = Host + "/oidc/v1/token";

        public static Settings PatSettings()
        {
            return new Settings
            {
                WorkspaceUrl = Host,
                WarehouseId = WarehouseId,
                AuthType = Constants.AuthTypePat,
                AccessToken = Pat
            };
        }

        public static Settings OAuthSettings()
        {
            return new Settings
            {
                WorkspaceUrl = Host,
                WarehouseId = WarehouseId,
                AuthType = Constants.AuthTypeOAuthM2M,
                ClientId = ClientId,
                ClientSecret = ClientSecret
            };
        }

        public static string Warehouse(string state, string name = "Test Warehouse")
        {
            return JsonConvert.SerializeObject(new
            {
                id = WarehouseId,
                name,
                state,
                health = new {status = "HEALTHY"}
            });
        }

        public static string Token(string accessToken, int expiresIn = 3600)
        {
            return JsonConvert.SerializeObject(new
                {access_token = accessToken, token_type = "Bearer", expires_in = expiresIn});
        }

        public static string Pending(string id = "st1", string state = "PENDING")
        {
            return JsonConvert.SerializeObject(new {statement_id = id, status = new {state}});
        }

        public static string Failed(string errorCode, string message, string sqlState = null, string id = "st1")
        {
            return JsonConvert.SerializeObject(new
            {
                statement_id = id,
                status = new {state = "FAILED", error = new {error_code = errorCode, message}, sql_state = sqlState}
            });
        }

        /// <summary>
        /// A SUCCEEDED statement with INLINE rows
        /// </summary>
        /// <param name="columns">(name, type_name) pairs</param>
        /// <param name="rows"></param>
        /// <param name="nextChunkLink"></param>
        /// <param name="id"></param>
        /// <returns></returns>
        public static string Succeeded((string Name, string Type)[] columns, IEnumerable<string[]> rows,
            string nextChunkLink = null, string id = "st1")
        {
            var data = rows.ToList();
            return JsonConvert.SerializeObject(new
            {
                statement_id = id,
                status = new {state = "SUCCEEDED"},
                manifest = Manifest(columns, data.Count),
                result = new
                {
                    chunk_index = 0,
                    row_offset = 0,
                    row_count = data.Count,
                    next_chunk_index = nextChunkLink == null ? (int?) null : 1,
                    next_chunk_internal_link = nextChunkLink,
                    data_array = data
                }
            }, new JsonSerializerSettings {NullValueHandling = NullValueHandling.Ignore});
        }

        public static object Manifest((string Name, string Type)[] columns, long totalRows, bool truncated = false)
        {
            return new
            {
                format = "JSON_ARRAY",
                schema = new
                {
                    column_count = columns.Length,
                    columns = columns.Select((c, i) => new {name = c.Name, position = i, type_name = c.Type, type_text = c.Type})
                },
                total_row_count = totalRows,
                truncated
            };
        }
    }
}
