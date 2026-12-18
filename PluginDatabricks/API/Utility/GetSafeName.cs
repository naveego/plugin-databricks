namespace PluginDatabricks.API.Utility
{
    public static partial class Utility
    {
        /// <summary>
        /// Quotes a Databricks identifier with backticks, escaping any backtick inside it by doubling it
        /// </summary>
        /// <param name="unsafeName"></param>
        /// <returns>The quoted identifier, e.g. my`name becomes `my``name`</returns>
        public static string GetSafeName(string unsafeName)
        {
            return $"`{unsafeName.Replace("`", "``")}`";
        }
    }
}
