namespace PluginDatabricksTest.TestHelpers
{
    /// <summary>
    /// Canned answers for the stored procedure queries, shaped like the demo workspace's answers
    /// </summary>
    public static class StoredProcedureData
    {
        public const string SqlWarehouseVersion =
            "{\"dbr_version\":null,\"dbsql_version\":\"2026.49\",\"u_build_hash\":\"a\",\"r_build_hash\":\"b\"}";

        public static readonly (string Name, string Type)[] VersionColumns = {("current_version()", "STRUCT")};

        public static readonly (string Name, string Type)[] RoutineColumns =
        {
            ("routine_catalog", "STRING"), ("routine_schema", "STRING"), ("routine_name", "STRING"),
            ("comment", "STRING")
        };

        public static readonly (string Name, string Type)[] ParameterColumns =
        {
            ("ordinal_position", "LONG"), ("parameter_name", "STRING"), ("parameter_mode", "STRING"),
            ("data_type", "STRING"), ("full_data_type", "STRING"), ("parameter_default", "STRING"),
            ("comment", "STRING")
        };

        public static object[] Routine(string name = "upsert_customer", string catalog = "workspace",
            string schema = "augr_test", string comment = "Upsert a customer")
        {
            return new object[] {catalog, schema, name, comment};
        }

        public static object[] Parameter(long position, string name, string dataType, string fullDataType,
            string mode = "IN", string defaultValue = null, string comment = null)
        {
            return new object[] {position, name, mode, dataType, fullDataType, defaultValue, comment};
        }

        /// <summary>
        /// The parameters of workspace.augr_test.upsert_customer
        /// </summary>
        public static object[][] UpsertCustomerParameters()
        {
            return new[]
            {
                Parameter(0, "p_customer_id", "LONG", "bigint"),
                Parameter(1, "p_name", "STRING", "string"),
                Parameter(2, "p_balance", "DECIMAL", "decimal(18,2)"),
                Parameter(3, "p_active", "BOOLEAN", "boolean"),
                Parameter(4, "p_signup_date", "DATE", "date"),
                Parameter(5, "p_updated_at", "TIMESTAMP", "timestamp")
            };
        }

        /// <summary>
        /// Answers the version, routine and parameter queries for upsert_customer
        /// </summary>
        public static FakeApiClient WithUpsertCustomer(this FakeApiClient fake, string version = SqlWarehouseVersion)
        {
            return fake.On("current_version()", VersionColumns, new object[] {version})
                .On("information_schema.routines", RoutineColumns, Routine())
                .On("information_schema.parameters", ParameterColumns, UpsertCustomerParameters());
        }
    }
}
