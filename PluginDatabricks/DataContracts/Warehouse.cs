using Newtonsoft.Json;

namespace PluginDatabricks.DataContracts
{
    /// <summary>
    /// Response of GET /api/2.0/sql/warehouses/{id} (only the fields the plugin uses)
    /// </summary>
    public class Warehouse
    {
        public const string StateRunning = "RUNNING";
        public const string StateStarting = "STARTING";
        public const string StateStopping = "STOPPING";
        public const string StateStopped = "STOPPED";
        public const string StateDeleting = "DELETING";
        public const string StateDeleted = "DELETED";

        [JsonProperty("id")]
        public string Id { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("state")]
        public string State { get; set; }

        [JsonProperty("warehouse_type")]
        public string WarehouseType { get; set; }

        [JsonProperty("enable_serverless_compute")]
        public bool EnableServerlessCompute { get; set; }

        [JsonProperty("health")]
        public WarehouseHealth Health { get; set; }
    }

    public class WarehouseHealth
    {
        [JsonProperty("status")]
        public string Status { get; set; }

        [JsonProperty("summary")]
        public string Summary { get; set; }
    }
}
