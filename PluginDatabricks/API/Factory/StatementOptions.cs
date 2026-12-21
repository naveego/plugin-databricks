namespace PluginDatabricks.API.Factory
{
    public enum Disposition
    {
        /// <summary>
        /// Rows come back in the API responses. Results over 25 MiB fail.
        /// </summary>
        Inline,

        /// <summary>
        /// Rows are downloaded from pre-signed URLs. Use for large results.
        /// </summary>
        ExternalLinks
    }

    public class StatementOptions
    {
        public Disposition Disposition { get; set; } = Disposition.Inline;

        /// <summary>
        /// Maximum rows to return. Null means no limit.
        /// </summary>
        public long? RowLimit { get; set; }

        /// <summary>
        /// Default catalog for unqualified names
        /// </summary>
        public string Catalog { get; set; }

        /// <summary>
        /// Default schema for unqualified names
        /// </summary>
        public string Schema { get; set; }

        /// <summary>
        /// Re-run the statement when it fails with a Delta concurrent-write conflict.
        /// Only set this for idempotent statements, such as MERGE or DELETE.
        /// </summary>
        public bool RetryOnConflict { get; set; }
    }
}
