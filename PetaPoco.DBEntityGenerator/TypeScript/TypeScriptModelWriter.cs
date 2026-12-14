using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace PetaPoco.DBEntityGenerator.TypeScript
{
    /// <summary>How the domain's names and types appear in TypeScript. Shared by the model files and the schema, so a property is called the same everywhere.</summary>
    internal static class TypeScriptNames
    {
        // Words an interface cannot be called in a TypeScript module: reserved words, strict-mode words and the predefined type names.
        private static readonly HashSet<string> ReservedInterfaceNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "any", "as", "async", "await", "bigint", "boolean", "break", "case", "catch", "class", "const", "continue", "debugger", "default", "delete", "do", "else", "enum",
            "export", "extends", "false", "finally", "for", "function", "if", "implements", "import", "in", "instanceof", "interface", "let", "never", "new", "null", "number",
            "object", "package", "private", "protected", "public", "return", "static", "string", "super", "switch", "symbol", "this", "throw", "true", "try", "typeof",
            "undefined", "unknown", "var", "void", "while", "with", "yield"
        };

        /// <summary>
        /// The interface name: the C# name without its <c>@</c> escape, prefixed with <c>_</c> when what is left is not a legal TypeScript interface name
        /// (<c>@class</c> from a table called Class, <c>@1st</c> from a name starting with a digit). Every place that names an entity goes through here.
        /// </summary>
        public static string Interface(Table table)
        {
            var name = table.ClassName.TrimStart('@');
            return name.Length == 0 || char.IsDigit(name[0]) || ReservedInterfaceNames.Contains(name) ? "_" + name : name;
        }

        /// <summary>
        /// <c>Json</c> (default) is System.Text.Json's camelCase, which is what the API sends (<c>city</c>); <c>FirstLetter</c> lowercases only the first letter, as
        /// older domain files did (<c>cITY</c>).
        /// </summary>
        public static string Property(Column column, TypeScriptConfig config)
        {
            var name = column.PropertyName.TrimStart('@');
            if (string.Equals(config.PropertyCase, "FirstLetter", StringComparison.OrdinalIgnoreCase))
            {
                return name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name.Substring(1);
            }

            return JsonNamingPolicy.CamelCase.ConvertName(name);
        }

        /// <summary>The TypeScript type of the property as it travels in JSON: dates, times, guids and bytes (base64) are strings.</summary>
        public static string Type(Column column, bool nullableEnabled)
        {
            string type;
            switch (column.PropertyType)
            {
                case "string":
                case "Guid":
                case "DateTime":
                case "DateTimeOffset":
                case "TimeSpan":
                case "byte[]":
                    type = "string";
                    break;
                case "int":
                case "long":
                case "short":
                case "byte":
                case "decimal":
                case "double":
                case "float":
                    type = "number";
                    break;
                case "bool":
                    type = "boolean";
                    break;
                default:
                    type = "any";
                    break;
            }

            // Same rule as the C# property, so the interface says `| null` exactly where the class has a nullable type.
            return Helpers.CheckNullable(column, nullableEnabled) == "?" && type != "any" ? type + " | null" : type;
        }

        /// <summary>The columns of the generated class, in the order it declares them.</summary>
        public static IEnumerable<Column> Columns(GenerateCommand cmd, Table table)
        {
            return table.Columns.Where(x => !x.Ignore && !Helpers.IsIgnoredColumn(cmd.IgnoreColumns, x.Name)).OrderBy(x => x.Name);
        }

        public static string Quote(string value)
        {
            var sb = new StringBuilder("'");
            foreach (var c in value)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '\'': sb.Append("\\'"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\u2028': sb.Append("\\u2028"); break;
                    case '\u2029': sb.Append("\\u2029"); break;
                    default: sb.Append(c); break;
                }
            }

            return sb.Append('\'').ToString();
        }
    }

    /// <summary>
    /// Writes the domain's interfaces in the shape the front ends already use:
    /// <c>export interface Order extends Record&lt;Order&gt; { customerName: string; quantity: number | null; }</c>, properties in the C# class's order.
    /// Tables go to the model file and views to the view file, which imports <c>Record</c> from the first instead of declaring it twice.
    /// </summary>
    internal static class TypeScriptModelWriter
    {
        public static void Write(IOutput output, GenerateCommand cmd, IEnumerable<Table> tables, string recordImportFrom)
        {
            foreach (var line in GeneratedHeader.Lines(cmd, "Extend these interfaces in your own files; do not edit this one."))
            {
                output.WriteLine(line);
            }

            output.WriteLine("");

            if (cmd.TrackModifiedColumns)
            {
                if (recordImportFrom == null)
                {
                    output.WriteLine("export interface Record<T> {");
                    output.WriteLine("    modifiedColumns?: { [key: string]: boolean; };");
                    output.WriteLine("}");
                }
                else
                {
                    output.WriteLine("import { Record } from '" + recordImportFrom + "';");
                }

                output.WriteLine("");
            }

            foreach (var table in tables.OrderBy(t => t.Schema).ThenBy(t => t.Name))
            {
                var name = TypeScriptNames.Interface(table);
                output.WriteLine("export interface " + name + (cmd.TrackModifiedColumns ? " extends Record<" + name + ">" : string.Empty) + " {");
                foreach (var column in TypeScriptNames.Columns(cmd, table))
                {
                    // a sensitive value is left out of API responses, so a model read from the API may not have it
                    output.WriteLine("    " + TypeScriptNames.Property(column, cmd.TypeScript) + (column.Sensitive ? "?" : string.Empty) + ": " + TypeScriptNames.Type(column, cmd.Nullable) + ";");
                }

                output.WriteLine("}");
                output.WriteLine("");
            }
        }
    }
}
