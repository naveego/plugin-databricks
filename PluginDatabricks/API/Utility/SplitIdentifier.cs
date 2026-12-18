using System;
using System.Collections.Generic;
using System.Text;

namespace PluginDatabricks.API.Utility
{
    public static partial class Utility
    {
        /// <summary>
        /// Splits a dotted Databricks name such as catalog.schema.table into its parts.
        /// Parts may be quoted with backticks (`my.catalog`), and a doubled backtick inside a
        /// quoted part is an escaped backtick. Whitespace around unquoted parts is trimmed.
        /// </summary>
        /// <param name="name"></param>
        /// <returns>The unquoted parts, in order</returns>
        /// <exception cref="FormatException">The name is empty, has an empty part, or has an unterminated quote</exception>
        public static List<string> SplitIdentifier(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new FormatException("The name is empty.");
            }

            var parts = new List<string>();
            var i = 0;

            while (true)
            {
                // skip leading whitespace of this part
                while (i < name.Length && char.IsWhiteSpace(name[i]))
                {
                    i++;
                }

                string part;
                if (i < name.Length && name[i] == '`')
                {
                    // quoted part: read until a single closing backtick
                    var sb = new StringBuilder();
                    i++;
                    var closed = false;
                    while (i < name.Length)
                    {
                        if (name[i] == '`')
                        {
                            if (i + 1 < name.Length && name[i + 1] == '`')
                            {
                                sb.Append('`');
                                i += 2;
                                continue;
                            }

                            closed = true;
                            i++;
                            break;
                        }

                        sb.Append(name[i]);
                        i++;
                    }

                    if (!closed)
                    {
                        throw new FormatException($"'{name}' has a backtick that is never closed.");
                    }

                    part = sb.ToString();

                    // only whitespace may follow a quoted part before the next dot
                    while (i < name.Length && char.IsWhiteSpace(name[i]))
                    {
                        i++;
                    }

                    if (i < name.Length && name[i] != '.')
                    {
                        throw new FormatException($"'{name}' has text after a closing backtick.");
                    }
                }
                else
                {
                    // unquoted part: read until the next dot
                    var start = i;
                    while (i < name.Length && name[i] != '.')
                    {
                        if (name[i] == '`')
                        {
                            throw new FormatException($"'{name}' has a backtick inside an unquoted part.");
                        }

                        i++;
                    }

                    part = name.Substring(start, i - start).Trim();
                }

                if (part.Length == 0)
                {
                    throw new FormatException($"'{name}' has an empty part.");
                }

                parts.Add(part);

                if (i >= name.Length)
                {
                    return parts;
                }

                // skip the dot
                i++;
            }
        }
    }
}
