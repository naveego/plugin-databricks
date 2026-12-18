using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Aunalytics.Sdk.Plugins;

namespace PluginDatabricks.API.Utility
{
    public static class TypeConversion
    {
        /// <summary>
        /// Strings longer than this are published as Text rather than String
        /// </summary>
        public const int MaxStringLength = 1024;

        private static readonly Regex CharLengthRegex =
            new Regex(@"^\s*(?:var)?char\s*\(\s*(\d+)\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Maps a Databricks type to a property type. Accepts information_schema data_type values,
        /// result manifest type_name values (e.g. LONG, SHORT) and SQL type names (e.g. BIGINT).
        /// </summary>
        /// <param name="dataType">data_type or type_name, e.g. LONG or DECIMAL</param>
        /// <param name="fullDataType">full_data_type or type_text, e.g. varchar(2000); used for lengths</param>
        /// <returns></returns>
        public static PropertyType GetPropertyType(string dataType, string fullDataType = null)
        {
            var type = (dataType ?? "").Trim().ToUpperInvariant();
            var parenthesis = type.IndexOf('(');
            if (parenthesis >= 0)
            {
                type = type.Substring(0, parenthesis).Trim();
            }

            switch (type)
            {
                case "BOOLEAN":
                    return PropertyType.Bool;
                case "BYTE":
                case "TINYINT":
                case "SHORT":
                case "SMALLINT":
                case "INT":
                case "INTEGER":
                case "LONG":
                case "BIGINT":
                    return PropertyType.Integer;
                case "FLOAT":
                case "REAL":
                case "DOUBLE":
                    return PropertyType.Float;
                case "DECIMAL":
                case "DEC":
                case "NUMERIC":
                    return PropertyType.Decimal;
                case "DATE":
                    return PropertyType.Date;
                case "TIMESTAMP":
                case "TIMESTAMP_NTZ":
                case "TIMESTAMP_LTZ":
                    return PropertyType.Datetime;
                case "BINARY":
                    return PropertyType.Blob;
                case "ARRAY":
                case "MAP":
                case "STRUCT":
                case "VARIANT":
                case "OBJECT":
                    return PropertyType.Json;
                default:
                    // STRING, CHAR, VARCHAR, INTERVAL, TIME, GEOGRAPHY, GEOMETRY and anything new
                    var match = CharLengthRegex.Match(fullDataType ?? dataType ?? "");
                    if (match.Success && long.TryParse(match.Groups[1].Value, out var length) &&
                        length > MaxStringLength)
                    {
                        return PropertyType.Text;
                    }

                    return PropertyType.String;
            }
        }

        /// <summary>
        /// Shapes a converted value for publishing, following the db2 plugin's conventions:
        /// String, Text and Decimal properties are published as strings, everything else as converted.
        /// </summary>
        /// <param name="value">A value from TypeConversion.ConvertValue</param>
        /// <param name="propertyType"></param>
        /// <returns></returns>
        public static object FormatForProperty(object value, PropertyType propertyType)
        {
            if (value == null)
            {
                return null;
            }

            switch (propertyType)
            {
                case PropertyType.String:
                case PropertyType.Text:
                case PropertyType.Decimal:
                    return value is bool b
                        ? (b ? "true" : "false")
                        : Convert.ToString(value, CultureInfo.InvariantCulture);
                default:
                    return value;
            }
        }

        /// <summary>
        /// Converts a JSON_ARRAY result value, which Databricks always sends as a string, to the
        /// value the plugin publishes: bool for BOOLEAN, long for integer types, double for
        /// FLOAT/DOUBLE, and the string as returned for everything else (DECIMAL keeps full
        /// precision as a string; dates, timestamps, binary as base64, and complex types as JSON text).
        /// A value that does not parse is returned as the original string.
        /// </summary>
        /// <param name="raw"></param>
        /// <param name="typeName">The manifest column's type_name</param>
        /// <returns></returns>
        public static object ConvertValue(string raw, string typeName)
        {
            if (raw == null)
            {
                return null;
            }

            switch (typeName?.ToUpperInvariant())
            {
                case "BOOLEAN":
                    return bool.TryParse(raw, out var b) ? (object) b : raw;
                case "BYTE":
                case "SHORT":
                case "INT":
                case "LONG":
                    return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
                        ? (object) l
                        : raw;
                case "FLOAT":
                case "DOUBLE":
                    return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                        ? (object) d
                        : raw;
                default:
                    return raw;
            }
        }
    }
}
