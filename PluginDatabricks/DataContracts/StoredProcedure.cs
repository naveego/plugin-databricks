using System.Collections.Generic;
using PluginDatabricks.API.Utility;

namespace PluginDatabricks.DataContracts
{
    /// <summary>
    /// A Unity Catalog stored procedure that records can be written to
    /// </summary>
    public class WriteStoredProcedure
    {
        public string Catalog { get; set; }
        public string Schema { get; set; }
        public string Name { get; set; }
        public string Comment { get; set; }

        /// <summary>
        /// The quoted name used as the write schema ID, in the form and in CALL: `catalog`.`schema`.`procedure`
        /// </summary>
        public string GetId()
        {
            return $"{Utility.GetSafeName(Catalog)}.{Utility.GetSafeName(Schema)}.{Utility.GetSafeName(Name)}";
        }

        /// <summary>
        /// catalog.schema.procedure
        /// </summary>
        public string GetDisplayName()
        {
            return $"{Catalog}.{Schema}.{Name}";
        }
    }

    /// <summary>
    /// A row of information_schema.parameters
    /// </summary>
    public class StoredProcedureParameter
    {
        /// <summary>
        /// 0-based position in the procedure's signature
        /// </summary>
        public int Position { get; set; }

        public string Name { get; set; }

        /// <summary>
        /// IN, OUT or INOUT
        /// </summary>
        public string Mode { get; set; }

        /// <summary>
        /// The type's name as the API reports it, e.g. LONG, DECIMAL, ARRAY
        /// </summary>
        public string DataType { get; set; }

        /// <summary>
        /// The full SQL type, e.g. bigint, decimal(18,2), array&lt;int&gt;
        /// </summary>
        public string FullDataType { get; set; }

        /// <summary>
        /// The default value's SQL expression, or null when the parameter has no default
        /// </summary>
        public string Default { get; set; }

        public string Comment { get; set; }

        public bool HasDefault => Default != null;
    }

    /// <summary>
    /// A procedure and its parameters, read when the write is prepared
    /// </summary>
    public class PreparedStoredProcedure
    {
        public WriteStoredProcedure Procedure { get; set; }

        /// <summary>
        /// In signature order
        /// </summary>
        public List<StoredProcedureParameter> Parameters { get; set; } = new List<StoredProcedureParameter>();
    }

    public class ConfigureWriteFormData
    {
        public string StoredProcedure { get; set; }
    }
}
