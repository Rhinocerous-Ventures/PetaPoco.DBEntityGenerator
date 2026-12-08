namespace PetaPoco.DBEntityGenerator
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;

    public static class Helpers
    {
        static Regex rxCleanUp = new Regex(@"[^\w\d_]", RegexOptions.Compiled);

        static string[] cs_keywords = { "abstract", "event", "new", "struct", "as", "explicit", "null",
            "switch", "base", "extern", "object", "this", "bool", "false", "operator", "throw",
            "break", "finally", "out", "true", "byte", "fixed", "override", "try", "case", "float",
            "params", "typeof", "catch", "for", "private", "uint", "char", "foreach", "protected",
            "ulong", "checked", "goto", "public", "unchecked", "class", "if", "readonly", "unsafe",
            "const", "implicit", "ref", "ushort", "continue", "in", "return", "using", "decimal",
            "int", "sbyte", "virtual", "default", "interface", "sealed", "volatile", "delegate",
            "internal", "short", "void", "do", "is", "sizeof", "while", "double", "lock",
            "stackalloc", "else", "long", "static", "enum", "namespace", "string" };

        internal static Func<string, string> CleanUp = (str) =>
        {
            str = rxCleanUp.Replace(str, "_");

            if (char.IsDigit(str[0]) || cs_keywords.Contains(str))
                str = "@" + str;

            return str;
        };

        internal static string CheckNullable(Column col, bool nullableEnabled)
        {
            string result = "";
            if (col.IsNullable && nullableEnabled)
            {
                result = "?";
            }
            else if (col.IsNullable &&
                col.PropertyType != "byte[]" &&
                col.PropertyType != "string" &&
                col.PropertyType != "Microsoft.SqlServer.Types.SqlGeography" &&
                col.PropertyType != "Microsoft.SqlServer.Types.SqlGeometry"
                )
            {
                result = "?";
            }

            return result;
        }

        /// <summary>
        /// The database name for the generated file's header. Replaces upstream's zap_password, which wrote the whole
        /// connection string with only "password=" masked: "PWD=" values, server names and user ids reached git.
        /// </summary>
        internal static string DescribeDatabase(string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return string.Empty;
            }

            try
            {
                var builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
                // Not "data source": for SQL Server that is the server name.
                foreach (var key in new[] { "initial catalog", "database" })
                {
                    if (builder.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value?.ToString()))
                    {
                        return value.ToString();
                    }
                }

                return "(not specified)";
            }
            catch (ArgumentException)
            {
                return "(unparseable connection string)";
            }
        }

        /// <summary>Exact, case-insensitive match against the comma-separated <c>--ignoreColumns</c> list.</summary>
        internal static bool IsIgnoredColumn(string ignoreColumns, string columnName)
        {
            if (string.IsNullOrWhiteSpace(ignoreColumns) || string.IsNullOrEmpty(columnName))
            {
                return false;
            }

            return ignoreColumns
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Any(c => string.Equals(c.Trim(), columnName, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool StartsWithAny(string s, IEnumerable<string> items)
        {
            if (s == null || items == null)
            {
                return false;
            }

            return items.Any(i => s.StartsWith(i));
        }
    }
}
