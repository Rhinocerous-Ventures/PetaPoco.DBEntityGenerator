using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace PetaPoco.DBEntityGenerator.Validation
{
    /// <summary>
    /// Writes <c>Domain.Validation.cs</c>: one <c>XxxSchemaRules : CoreSchemaRules&lt;Xxx&gt;</c> per table that has rules, for Rhino.Lib.Core's
    /// <c>CoreValidator&lt;T&gt;.Schema&lt;TRules&gt;()</c>. The text is written, so the generator keeps no dependency on the library or FluentValidation.
    /// </summary>
    internal static class CSharpRulesWriter
    {
        public const string RulesNamespace = "Rhino.Lib.Core.Validation";

        public static void Write(IOutput output, GenerateCommand cmd, IList<TableRulePlan> plans, string generatorVersion)
        {
            foreach (var line in GeneratedHeader.Lines(cmd, "Adjust or drop a rule in a hand-written CoreValidator<T> with Schema<XxxSchemaRules>(s => s.Replace(...) / .Remove(...) / .RemoveTable(...)), never in this file."))
            {
                output.WriteLine(line);
            }

            output.WriteLine("");
            output.WriteLine("#pragma warning disable");
            if (cmd.Nullable) output.WriteLine("#nullable enable");
            output.WriteLine("");

            var ns = string.IsNullOrWhiteSpace(cmd.ValidationNamespace) ? cmd.Namespace : cmd.ValidationNamespace;
            output.WriteLine("namespace " + ns);
            output.WriteLine("{");
            output.WriteLine("    using System;");
            output.WriteLine("    using System.CodeDom.Compiler;");
            output.WriteLine("");
            output.WriteLine("    using FluentValidation;");
            output.WriteLine("    using " + RulesNamespace + ";");
            if (!string.Equals(ns, cmd.Namespace, StringComparison.Ordinal)) output.WriteLine("    using " + cmd.Namespace + ";");
            output.WriteLine("");

            foreach (var plan in plans)
            {
                WriteTable(output, plan, generatorVersion);
            }

            if (cmd.ExplicitWiring) WriteRegistration(output, cmd, plans, generatorVersion);

            output.WriteLine("}");
        }

        // Rhino: one generated call registers every rules class, so the library needs no assembly scan to find them.
        private static void WriteRegistration(IOutput output, GenerateCommand cmd, IList<TableRulePlan> plans, string generatorVersion)
        {
            var name = string.IsNullOrWhiteSpace(cmd.ValidationRegistrationName) ? GenerateCommand.DefaultValidationRegistrationName : cmd.ValidationRegistrationName.Trim();
            var withRules = plans.Where(p => p.HasRules).ToList();

            output.WriteLine("    /// <summary>Registers the generated rules of every table in this file. Hand-written validators are added after it with <c>.Validator&lt;T, TValidator&gt;()</c>.</summary>");
            output.WriteLine("    [GeneratedCode(\"PetaPoco.DBEntityGenerator\", \"" + generatorVersion + "\")]");
            output.WriteLine("    public static class " + name + "SchemaRulesRegistration");
            output.WriteLine("    {");
            output.WriteLine("        public static CoreValidationBuilder Add" + name + "SchemaRules(this CoreValidationBuilder builder)");
            output.WriteLine("        {");
            foreach (var plan in withRules)
            {
                var entity = plan.Table.ClassName;
                output.WriteLine("            builder.SchemaRules<" + entity + ", " + entity.TrimStart('@') + "SchemaRules>();");
            }

            output.WriteLine("            return builder;");
            output.WriteLine("        }");
            output.WriteLine("    }");
        }

        private static void WriteTable(IOutput output, TableRulePlan plan, string generatorVersion)
        {
            var entity = plan.Table.ClassName;
            var rulesClass = entity.TrimStart('@') + "SchemaRules";
            var source = string.IsNullOrEmpty(plan.Table.Schema) ? plan.Table.Name : plan.Table.Schema + "." + plan.Table.Name;

            if (!plan.HasRules)
            {
                foreach (var skipped in plan.Skipped) output.WriteLine("    " + SkippedComment(entity, skipped));
                if (plan.Skipped.Count > 0) output.WriteLine("");
                return;
            }

            output.WriteLine("    /// <summary>Rules generated from the database constraints of " + Xml(source) + ".</summary>");
            output.WriteLine("    [GeneratedCode(\"PetaPoco.DBEntityGenerator\", \"" + generatorVersion + "\")]");
            output.WriteLine("    public sealed class " + rulesClass + " : CoreSchemaRules<" + entity + ">");
            output.WriteLine("    {");
            output.WriteLine("        public " + rulesClass + "()");
            output.WriteLine("        {");

            var propertyByColumn = plan.Table.Columns.ToDictionary(c => c.Name, c => c.PropertyName, StringComparer.OrdinalIgnoreCase);
            Func<string, string> propertyOf = name => propertyByColumn[name];

            foreach (var column in plan.Columns)
            {
                WriteColumn(output, column, propertyOf);
            }

            foreach (var check in plan.TableChecks)
            {
                WriteTableCheck(output, check, propertyOf);
            }

            foreach (var skipped in plan.Skipped)
            {
                output.WriteLine("            " + SkippedComment(null, skipped));
            }

            output.WriteLine("        }");
            output.WriteLine("    }");
            output.WriteLine("");
        }

        private static string SkippedComment(string entity, SkippedCheck skipped)
        {
            return "// " + (entity == null ? string.Empty : entity + ": ") + skipped.Name + " not translated, enforced by the database only: " + ColumnDefaults.OneLine(skipped.Definition) + " (" + skipped.Reason + ")";
        }

        private static void WriteColumn(IOutput output, ColumnRules rules, Func<string, string> propertyOf)
        {
            var parts = ColumnParts(rules, propertyOf);
            var start = "            Column(x => x." + rules.Column.PropertyName + ", r => r";

            if (parts.Count == 1)
            {
                output.WriteLine(start + "." + parts[0] + ");");
                return;
            }

            output.WriteLine(start);
            for (var i = 0; i < parts.Count; i++)
            {
                output.WriteLine("                ." + parts[i] + (i == parts.Count - 1 ? ");" : string.Empty));
            }
        }

        private static List<string> ColumnParts(ColumnRules rules, Func<string, string> propertyOf)
        {
            var column = rules.Column;
            var nullable = IsClrNullable(column);
            var parts = new List<string>();

            if (rules.NotNull) parts.Add("NotNull()");
            if (rules.MaxLength.HasValue) parts.Add(LengthPart(rules));
            if (rules.MinDate.HasValue) parts.Add(DatePart(rules, nullable));

            foreach (var check in rules.Checks)
            {
                var body = Predicate(check.Predicate, name => column, operand => "v", !nullable);
                parts.Add("Must(v => " + Guard("v", nullable) + body + ")" + ErrorSuffix(check, propertyOf));
            }

            return parts;
        }

        private static string LengthPart(ColumnRules rules)
        {
            var length = rules.MaxLength.Value;
            return rules.IsBinary
                ? "Must(v => v == null || v.Length <= " + length + ").WithMessage(\"'{PropertyName}' must be at most " + length + " bytes.\")"
                : "MaximumLength(" + length + ")";
        }

        private static string DatePart(ColumnRules rules, bool nullable)
        {
            var terms = new List<string> { "v >= " + DateLiteral(rules.MinDate.Value) };
            var message = "'{PropertyName}' must be on or after " + IsoDate(rules.MinDate.Value);
            if (rules.MaxDateExclusive.HasValue)
            {
                terms.Add("v < " + DateLiteral(rules.MaxDateExclusive.Value));
                message += " and before " + IsoDate(rules.MaxDateExclusive.Value);
            }

            return "Must(v => " + Guard("v", nullable) + string.Join(" && ", terms) + ").WithMessage(\"" + message + ".\")";
        }

        private static string IsoDate(DateTime value)
        {
            return value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        private static void WriteTableCheck(IOutput output, TableCheckRule check, Func<string, string> propertyOf)
        {
            var guards = string.Concat(check.Columns.Where(IsClrNullable).Select(c => "x." + c.PropertyName + " == null || "));
            var columns = check.Columns.ToDictionary(c => c.Name, c => c, StringComparer.OrdinalIgnoreCase);
            var access = new Func<Operand, string>(operand => "x." + columns[operand.Column].PropertyName);
            var body = Predicate(check.Rule.Predicate, name => columns[name], access, guards.Length == 0);

            output.WriteLine("            Table(\"" + CsString(check.Rule.Name) + "\", r => r.RuleFor(x => x." + check.Columns[0].PropertyName + ")");
            output.WriteLine("                .Must((x, _) => " + guards + body + ")" + ErrorSuffix(check.Rule, propertyOf) + ");");
        }

        private static string ErrorSuffix(CheckRule rule, Func<string, string> propertyOf)
        {
            var text = PredicateText.Describe(rule.Predicate, propertyOf);
            var sentence = text.IndexOfAny(new[] { '{', '}' }) >= 0
                ? "'{PropertyName}' violates the check constraint " + rule.Name + "."
                : "'{PropertyName}' does not satisfy " + text + " (" + rule.Name + ").";
            return ".WithErrorCode(\"" + CsString(rule.Name) + "\").WithMessage(\"" + CsString(sentence) + "\")";
        }

        /// <summary>SQL passes a check when a compared column is NULL (the result is unknown, not false), so a null value is always valid.</summary>
        private static string Guard(string name, bool nullable)
        {
            return nullable ? name + " == null || " : string.Empty;
        }

        internal static bool IsClrNullable(Column column)
        {
            return column.IsNullable || column.PropertyType == "string" || column.PropertyType == "byte[]";
        }

        private static string DateLiteral(DateTime value)
        {
            return "new DateTime(" + value.Year + ", " + value.Month + ", " + value.Day + ")";
        }

        // `top` keeps a lone comparison free of parentheses; groups inside are always parenthesized.
        private static string Predicate(ICheckPredicate predicate, Func<string, Column> columnOf, Func<Operand, string> access, bool top)
        {
            var comparison = predicate as ComparisonPredicate;
            if (comparison != null) return Comparison(comparison, columnOf, access);

            var not = predicate as NotPredicate;
            if (not != null) return "!(" + Predicate(not.Inner, columnOf, access, true) + ")";

            var junction = (JunctionPredicate)predicate;
            var text = string.Join(junction.IsAnd ? " && " : " || ", junction.Items.Select(i => Predicate(i, columnOf, access, false)));
            return top ? text : "(" + text + ")";
        }

        private static string Comparison(ComparisonPredicate cmp, Func<string, Column> columnOf, Func<Operand, string> access)
        {
            var column = ComparedColumn(cmp, columnOf);
            var family = CheckTranslator.FamilyOf(column == null ? "int" : column.PropertyType);

            var bit = family == "bool" ? NumberOperand(cmp) : null;
            if (bit != null) return BitComparison(cmp, bit, access);

            if (cmp.Left.Kind == OperandKind.Text || cmp.Right.Kind == OperandKind.Text || family == "text") return TextComparison(cmp, access);

            return Value(cmp.Left, column, access) + " " + CSharpOperator(cmp.Op) + " " + Value(cmp.Right, column, access);
        }

        private static Column ComparedColumn(ComparisonPredicate cmp, Func<string, Column> columnOf)
        {
            if (cmp.Left.Kind == OperandKind.Column) return columnOf(cmp.Left.Column);
            return cmp.Right.Kind == OperandKind.Column ? columnOf(cmp.Right.Column) : null;
        }

        private static Operand NumberOperand(ComparisonPredicate cmp)
        {
            if (cmp.Left.Kind == OperandKind.Number) return cmp.Left;
            return cmp.Right.Kind == OperandKind.Number ? cmp.Right : null;
        }

        // A bit column is compared with 0 or 1 in SQL.
        private static string BitComparison(ComparisonPredicate cmp, Operand bit, Func<Operand, string> access)
        {
            var side = ReferenceEquals(bit, cmp.Left) ? cmp.Right : cmp.Left;
            var truth = bit.Literal == "1" ? "true" : "false";
            return access(side) + (cmp.Op == CompareOp.Eq ? " == " : " != ") + truth;
        }

        private static string TextComparison(ComparisonPredicate cmp, Func<Operand, string> access)
        {
            var comparison = cmp.IgnoreCase ? "OrdinalIgnoreCase" : "Ordinal";
            var equal = "string.Equals(" + Text(cmp.Left, access) + ", " + Text(cmp.Right, access) + ", StringComparison." + comparison + ")";
            return cmp.Op == CompareOp.Eq ? equal : "!" + equal;
        }

        private static string CSharpOperator(CompareOp op)
        {
            switch (op)
            {
                case CompareOp.Eq: return "==";
                case CompareOp.Ne: return "!=";
                case CompareOp.Gt: return ">";
                case CompareOp.Ge: return ">=";
                case CompareOp.Lt: return "<";
                default: return "<=";
            }
        }

        // SQL ignores trailing spaces when it compares text, so both sides are trimmed.
        private static string Text(Operand operand, Func<Operand, string> access)
        {
            if (operand.Kind == OperandKind.Text) return "\"" + CsString(operand.Literal.TrimEnd(' ')) + "\"";
            return access(operand) + ".TrimEnd(' ')";
        }

        private static string Value(Operand operand, Column column, Func<Operand, string> access)
        {
            switch (operand.Kind)
            {
                case OperandKind.Number:
                    return NumberLiteral(operand.Literal, column);
                case OperandKind.Length:
                    return access(operand) + (operand.TrimLeading ? ".Trim(' ')" : ".TrimEnd(' ')") + ".Length";
                default:
                    return access(operand);
            }
        }

        private static string NumberLiteral(string literal, Column column)
        {
            var type = column == null ? null : column.PropertyType;
            switch (type)
            {
                case "decimal": return literal + "m";
                case "double": return literal + "d";
                case "float": return literal + "f";
                case "long":
                    long parsed;
                    return long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out parsed) && (parsed > int.MaxValue || parsed < int.MinValue) ? literal + "L" : literal;
                default: return IsInteger(literal) && !long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ? OutsideLong(literal) : literal;
            }
        }

        private static bool IsInteger(string literal)
        {
            return literal.Length > 0 && literal.TrimStart('-').All(char.IsDigit);
        }

        private static string OutsideLong(string literal)
        {
            return decimal.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ? literal + "m" : literal + "d";
        }

        internal static string CsString(string value)
        {
            var sb = new StringBuilder();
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
                        if (char.IsControl(c) || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }

            return sb.ToString();
        }

        private static string Xml(string value)
        {
            return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        }
    }
}
