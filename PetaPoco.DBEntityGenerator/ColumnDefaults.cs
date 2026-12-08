using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PetaPoco.DBEntityGenerator
{
    /// <summary>
    /// What <c>ApplyDefaults()</c> does for one column: a C# expression for a default constraint the generator can reproduce exactly (constants and UTC time
    /// functions), or the reason it writes nothing (reported as a comment, so the gap is visible in the generated file).
    /// </summary>
    internal sealed class ColumnDefault
    {
        public Column Column;
        public string Expression;
        public string Skipped;
    }

    internal static class ColumnDefaults
    {
        private static readonly Regex Number = new Regex(@"^-?\d+(\.\d+)?$", RegexOptions.Compiled);
        private static readonly Regex Text = new Regex(@"^N?'((?:[^']|'')*)'$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// The defaults to write for one table. Key and database-generated columns, audit columns (the library stamps those, see AuditColumns) and columns
        /// without a default are left out silently; a default the generator cannot reproduce is returned with the reason it was skipped.
        /// </summary>
        public static List<ColumnDefault> Plan(Table table, IEnumerable<Column> columns, ICollection<Column> auditColumns)
        {
            var result = new List<ColumnDefault>();
            foreach (var column in columns.Where(c => !c.Ignore && !string.IsNullOrWhiteSpace(c.DefaultSql)).OrderBy(c => c.Name))
            {
                if (column.IsPK || column.IsAutoIncrement || auditColumns.Contains(column)) continue;

                string expression;
                string reason;
                result.Add(TryTranslate(column, out expression, out reason)
                    ? new ColumnDefault { Column = column, Expression = expression }
                    : new ColumnDefault { Column = column, Skipped = reason });
            }

            return result;
        }

        internal static bool TryTranslate(Column column, out string expression, out string reason)
        {
            expression = null;
            reason = null;

            var sql = Unwrap(column.DefaultSql);
            var type = column.PropertyType;

            switch (sql.ToLowerInvariant())
            {
                case "getutcdate()":
                case "sysutcdatetime()":
                    if (type == "DateTime") { expression = "DateTime.UtcNow"; return true; }
                    if (type == "DateTimeOffset") { expression = "DateTimeOffset.UtcNow"; return true; }
                    break;
                case "sysdatetimeoffset()":
                    // Into a datetime column SQL Server drops the offset and keeps the server's local time, which UtcNow is not.
                    if (type == "DateTimeOffset") { expression = "DateTimeOffset.UtcNow"; return true; }
                    reason = "stored in a column without an offset, where SQL Server keeps the server's local time";
                    return false;
                case "getdate()":
                case "sysdatetime()":
                    reason = "database local time, which the application server may not share";
                    return false;
            }

            if (Number.IsMatch(sql) && TryNumber(sql, type, out expression)) return true;

            var text = Text.Match(sql);
            if (text.Success && type == "string")
            {
                expression = Literal(text.Groups[1].Value.Replace("''", "'"));
                return true;
            }

            reason = "not a constant or UTC time function this type can take";
            return false;
        }

        private static bool TryNumber(string sql, string type, out string expression)
        {
            expression = null;
            var whole = sql.IndexOf('.') < 0;
            decimal value;
            if (!decimal.TryParse(sql, NumberStyles.Number, CultureInfo.InvariantCulture, out value)) return false;

            switch (type)
            {
                case "bool":
                    if (!whole || (value != 0 && value != 1)) return false;
                    expression = value == 1 ? "true" : "false";
                    return true;
                case "int":
                    if (!whole || value < int.MinValue || value > int.MaxValue) return false;
                    expression = sql;
                    return true;
                case "long":
                    if (!whole || value < long.MinValue || value > long.MaxValue) return false;
                    expression = sql + "L";
                    return true;
                case "short":
                    if (!whole || value < short.MinValue || value > short.MaxValue) return false;
                    expression = "(short)" + Parenthesize(sql);
                    return true;
                case "byte":
                    if (!whole || value < byte.MinValue || value > byte.MaxValue) return false;
                    expression = "(byte)" + sql;
                    return true;
                case "decimal":
                    expression = sql + "m";
                    return true;
                case "double":
                    expression = sql + (whole ? ".0" : "") + "d";
                    return true;
                case "float":
                    expression = sql + "f";
                    return true;
                default:
                    return false;
            }
        }

        private static string Parenthesize(string number) => number.StartsWith("-", StringComparison.Ordinal) ? "(" + number + ")" : number;

        /// <summary>SQL Server wraps the stored expression in parentheses, once or twice depending on the kind: <c>((0))</c>, <c>('x')</c>, <c>(getutcdate())</c>.</summary>
        /// <summary>A definition on one line, so it can sit in a <c>//</c> comment without a line break ending the comment.</summary>
        internal static string OneLine(string sql) =>
            Regex.Replace(sql ?? string.Empty, "[\\r\\n\\u0085\\u2028\\u2029]+", " ");

        internal static string Unwrap(string sql)
        {
            sql = (sql ?? string.Empty).Trim();
            while (sql.Length >= 2 && sql[0] == '(' && sql[sql.Length - 1] == ')' && WrapsWhole(sql))
            {
                sql = sql.Substring(1, sql.Length - 2).Trim();
            }

            return sql;
        }

        // "(a)+(b)" starts with ( and ends with ) without being one wrapped expression.
        private static bool WrapsWhole(string sql)
        {
            var depth = 0;
            var inText = false;
            for (var i = 0; i < sql.Length; i++)
            {
                var c = sql[i];
                if (c == '\'') inText = !inText;
                if (inText) continue;
                if (c == '(') depth++;
                if (c == ')') depth--;
                if (depth == 0 && i < sql.Length - 1) return false;
            }

            return true;
        }

        internal static string Literal(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (var c in value)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        // U+0085, U+2028 and U+2029 are line breaks to the C# compiler, illegal inside a regular string literal.
                        if (c < ' ' || c == '\u0085' || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }

            return sb.Append('"').ToString();
        }
    }
}
