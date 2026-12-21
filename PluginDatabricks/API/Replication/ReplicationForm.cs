using System.Collections.Generic;
using Newtonsoft.Json;
using PluginDatabricks.DataContracts;

namespace PluginDatabricks.API.Replication
{
    public static partial class Replication
    {
        public static string GetSchemaJson()
        {
            var schemaJsonObj = new Dictionary<string, object>
            {
                {"type", "object"},
                {
                    "properties", new Dictionary<string, object>
                    {
                        {
                            "CatalogName", new Dictionary<string, string>
                            {
                                {"type", "string"},
                                {"title", "Catalog Name"},
                                {"description", "Unity Catalog catalog that holds the replication schema"},
                            }
                        },
                        {
                            "SchemaName", new Dictionary<string, string>
                            {
                                {"type", "string"},
                                {"title", "Schema Name"},
                                {"description", "Schema to put the golden and version tables in. It is created if it does not exist and the credentials have CREATE SCHEMA."},
                            }
                        },
                        {
                            "GoldenTableName", new Dictionary<string, string>
                            {
                                {"type", "string"},
                                {"title", "Golden Record Table Name"},
                                {"description", "Name for your golden record table in Databricks"},
                            }
                        },
                        {
                            "VersionTableName", new Dictionary<string, string>
                            {
                                {"type", "string"},
                                {"title", "Version Record Table Name"},
                                {"description", "Name for your version record table in Databricks"},
                            }
                        },
                    }
                },
                {"required", new[] {"CatalogName", "SchemaName", "GoldenTableName", "VersionTableName"}}
            };

            return JsonConvert.SerializeObject(schemaJsonObj);
        }

        public static string GetUIJson()
        {
            var uiJsonObj = new Dictionary<string, object>
            {
                {"ui:order", new[] {"CatalogName", "SchemaName", "GoldenTableName", "VersionTableName"}}
            };

            return JsonConvert.SerializeObject(uiJsonObj);
        }

        /// <summary>
        /// Checks the replication form. Names may contain spaces, but not backticks or dots,
        /// and the golden and version tables must differ.
        /// </summary>
        public static List<string> ValidateReplicationFormData(this ConfigureReplicationFormData data)
        {
            var errors = new List<string>();

            void CheckName(string value, string label)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    errors.Add($"{label} is empty.");
                }
                else if (value.Contains("`") || value.Contains("."))
                {
                    errors.Add($"{label} cannot contain a backtick or a dot.");
                }
                else if (value.Length > 255)
                {
                    errors.Add($"{label} is longer than 255 characters.");
                }
            }

            CheckName(data.CatalogName, "Catalog name");
            CheckName(data.SchemaName, "Schema name");
            CheckName(data.GoldenTableName, "Golden Record table name");
            CheckName(data.VersionTableName, "Version Record table name");

            if (!string.IsNullOrWhiteSpace(data.GoldenTableName) &&
                string.Equals(data.GoldenTableName.Trim(), data.VersionTableName?.Trim(),
                    System.StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("The Golden Record and Version Record tables must have different names.");
            }

            if (!string.IsNullOrWhiteSpace(data.GoldenTableName) &&
                string.Equals(data.GoldenTableName.Trim(), Utility.Constants.ReplicationMetaDataTableName,
                    System.StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrWhiteSpace(data.VersionTableName) &&
                string.Equals(data.VersionTableName.Trim(), Utility.Constants.ReplicationMetaDataTableName,
                    System.StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"{Utility.Constants.ReplicationMetaDataTableName} is reserved for replication metadata.");
            }

            return errors;
        }
    }
}
