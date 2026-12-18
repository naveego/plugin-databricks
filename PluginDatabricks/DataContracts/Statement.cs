using System.Collections.Generic;
using Newtonsoft.Json;

namespace PluginDatabricks.DataContracts
{
    /// <summary>
    /// Body of POST /api/2.0/sql/statements
    /// </summary>
    public class StatementRequest
    {
        [JsonProperty("warehouse_id")]
        public string WarehouseId { get; set; }

        [JsonProperty("statement")]
        public string Statement { get; set; }

        [JsonProperty("parameters", NullValueHandling = NullValueHandling.Ignore)]
        public List<StatementParameter> Parameters { get; set; }

        [JsonProperty("catalog", NullValueHandling = NullValueHandling.Ignore)]
        public string Catalog { get; set; }

        [JsonProperty("schema", NullValueHandling = NullValueHandling.Ignore)]
        public string Schema { get; set; }

        [JsonProperty("format")]
        public string Format { get; set; } = "JSON_ARRAY";

        [JsonProperty("disposition")]
        public string Disposition { get; set; }

        [JsonProperty("wait_timeout")]
        public string WaitTimeout { get; set; } = "50s";

        [JsonProperty("on_wait_timeout")]
        public string OnWaitTimeout { get; set; } = "CONTINUE";

        [JsonProperty("row_limit", NullValueHandling = NullValueHandling.Ignore)]
        public long? RowLimit { get; set; }
    }

    /// <summary>
    /// A named parameter, referenced in the statement as :name
    /// </summary>
    public class StatementParameter
    {
        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>
        /// Null means SQL NULL
        /// </summary>
        [JsonProperty("value")]
        public string Value { get; set; }

        /// <summary>
        /// SQL type, e.g. INT or DATE. Databricks treats a missing type as STRING.
        /// </summary>
        [JsonProperty("type", NullValueHandling = NullValueHandling.Ignore)]
        public string Type { get; set; }

        public StatementParameter()
        {
        }

        public StatementParameter(string name, string value, string type = null)
        {
            Name = name;
            Value = value;
            Type = type;
        }
    }

    /// <summary>
    /// Response of POST /api/2.0/sql/statements and GET /api/2.0/sql/statements/{id}
    /// </summary>
    public class StatementResponse
    {
        [JsonProperty("statement_id")]
        public string StatementId { get; set; }

        [JsonProperty("status")]
        public StatementStatus Status { get; set; }

        [JsonProperty("manifest")]
        public ResultManifest Manifest { get; set; }

        [JsonProperty("result")]
        public ResultChunk Result { get; set; }
    }

    public class StatementStatus
    {
        public const string StatePending = "PENDING";
        public const string StateRunning = "RUNNING";
        public const string StateSucceeded = "SUCCEEDED";
        public const string StateFailed = "FAILED";
        public const string StateCanceled = "CANCELED";
        public const string StateClosed = "CLOSED";

        [JsonProperty("state")]
        public string State { get; set; }

        [JsonProperty("error")]
        public StatementError Error { get; set; }

        /// <summary>
        /// Databricks returns sql_state here, next to error (the docs place it inside error)
        /// </summary>
        [JsonProperty("sql_state")]
        public string SqlState { get; set; }
    }

    public class StatementError
    {
        [JsonProperty("error_code")]
        public string ErrorCode { get; set; }

        [JsonProperty("message")]
        public string Message { get; set; }

        [JsonProperty("sql_state")]
        public string SqlState { get; set; }
    }

    public class ResultManifest
    {
        [JsonProperty("format")]
        public string Format { get; set; }

        [JsonProperty("schema")]
        public ResultSchema Schema { get; set; }

        [JsonProperty("total_chunk_count")]
        public int TotalChunkCount { get; set; }

        [JsonProperty("total_row_count")]
        public long TotalRowCount { get; set; }

        [JsonProperty("truncated")]
        public bool Truncated { get; set; }
    }

    public class ResultSchema
    {
        [JsonProperty("column_count")]
        public int ColumnCount { get; set; }

        [JsonProperty("columns")]
        public List<ColumnInfo> Columns { get; set; } = new List<ColumnInfo>();
    }

    public class ColumnInfo
    {
        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("position")]
        public int Position { get; set; }

        /// <summary>
        /// e.g. BOOLEAN, BYTE, SHORT, INT, LONG, FLOAT, DOUBLE, DECIMAL, DATE, TIMESTAMP,
        /// TIMESTAMP_NTZ, STRING, BINARY, INTERVAL, ARRAY, MAP, STRUCT, VARIANT, NULL
        /// </summary>
        [JsonProperty("type_name")]
        public string TypeName { get; set; }

        /// <summary>
        /// The full SQL type, e.g. DECIMAL(10,4) or ARRAY&lt;INT&gt;
        /// </summary>
        [JsonProperty("type_text")]
        public string TypeText { get; set; }

        [JsonProperty("type_precision")]
        public int? TypePrecision { get; set; }

        [JsonProperty("type_scale")]
        public int? TypeScale { get; set; }
    }

    /// <summary>
    /// One chunk of a result: the result field of a statement response, or the response of
    /// GET /api/2.0/sql/statements/{id}/result/chunks/{index}
    /// </summary>
    public class ResultChunk
    {
        [JsonProperty("chunk_index")]
        public int ChunkIndex { get; set; }

        [JsonProperty("row_offset")]
        public long RowOffset { get; set; }

        [JsonProperty("row_count")]
        public long RowCount { get; set; }

        [JsonProperty("next_chunk_index")]
        public int? NextChunkIndex { get; set; }

        [JsonProperty("next_chunk_internal_link")]
        public string NextChunkInternalLink { get; set; }

        /// <summary>
        /// INLINE rows. Every non-null value is a string.
        /// </summary>
        [JsonProperty("data_array")]
        public List<List<string>> DataArray { get; set; }

        /// <summary>
        /// EXTERNAL_LINKS downloads
        /// </summary>
        [JsonProperty("external_links")]
        public List<ExternalLink> ExternalLinks { get; set; }
    }

    public class ExternalLink
    {
        [JsonProperty("chunk_index")]
        public int ChunkIndex { get; set; }

        [JsonProperty("row_offset")]
        public long RowOffset { get; set; }

        [JsonProperty("row_count")]
        public long RowCount { get; set; }

        [JsonProperty("byte_count")]
        public long ByteCount { get; set; }

        /// <summary>
        /// Pre-signed URL. It must be downloaded without the Databricks Authorization header.
        /// </summary>
        [JsonProperty("external_link")]
        public string Url { get; set; }

        [JsonProperty("expiration")]
        public string Expiration { get; set; }

        /// <summary>
        /// Extra headers the download must send, when Databricks provides any
        /// </summary>
        [JsonProperty("http_headers")]
        public Dictionary<string, string> HttpHeaders { get; set; }

        [JsonProperty("next_chunk_index")]
        public int? NextChunkIndex { get; set; }

        [JsonProperty("next_chunk_internal_link")]
        public string NextChunkInternalLink { get; set; }
    }
}
