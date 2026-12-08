using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PetaPoco.DBEntityGenerator.Validation;

namespace PetaPoco.DBEntityGenerator.TypeScript
{
    /// <summary>
    /// Writes <c>domain.schema.ts</c>: for every table, each column's type, nullability, lengths and read-only flag, and the check constraints the
    /// generator understood, as plain data. It is written from the same <see cref="TableRulePlan"/> as the C# rules, so the front end validates what the API does.
    /// The Formly adapter (<c>domain.formly.ts</c>) reads it; so can anything else.
    /// </summary>
    internal static class TypeScriptSchemaWriter
    {
        private const string Types = @"export type CoreColumnType = 'string' | 'integer' | 'number' | 'boolean' | 'date' | 'datetime' | 'time' | 'guid' | 'binary' | 'unknown';

/** One side of a comparison: a column, a number or boolean, a text, or the length of a text column (SQL len(): trailing spaces never count). */
export type CoreOperand =
  | { readonly column: string }
  | { readonly value: number | boolean }
  | { readonly text: string }
  | { readonly length: string; readonly trimLeading?: boolean };

/** A check constraint. SQL semantics: a comparison with a missing value is unknown, and a check passes unless it is definitely false. */
export type CoreRule =
  | { readonly all: readonly CoreRule[] }
  | { readonly any: readonly CoreRule[] }
  | { readonly not: CoreRule }
  | { readonly op: '=' | '<>' | '>' | '>=' | '<' | '<='; readonly left: CoreOperand; readonly right: CoreOperand; readonly ignoreCase?: boolean };

export interface CoreCheck {
  /** The constraint name in the database, also the error code the API reports. */
  readonly name: string;
  /** The rule as a sentence, for messages. */
  readonly description: string;
  readonly rule: CoreRule;
}

export interface CoreTableCheck extends CoreCheck {
  /** The properties the rule compares. */
  readonly columns: readonly string[];
}

export interface CoreColumnSchema {
  readonly type: CoreColumnType;
  /** The value may be missing (a NULL column). */
  readonly nullable?: boolean;
  /** The generated entity fills the column when it is not given (ApplyDefaults, needs DefaultsFromConstraints), so the API accepts a missing value. */
  readonly hasDefault?: boolean;
  /** Nobody fills the column in: identity, computed, rowversion, audit columns. */
  readonly readOnly?: boolean;
  readonly maxLength?: number;
  readonly precision?: number;
  readonly scale?: number;
  readonly minDate?: string;
  readonly maxDateExclusive?: string;
  readonly checks?: readonly CoreCheck[];
}

export interface CoreEntitySchema {
  readonly primaryKey?: string;
  readonly columns: { readonly [property: string]: CoreColumnSchema };
  readonly tableChecks?: readonly CoreTableCheck[];
  /** Constraints the generator could not translate; the database still enforces them and the API answers 400. */
  readonly serverOnly?: readonly string[];
}";

        public static void Write(IOutput output, GenerateCommand cmd, IEnumerable<Table> tables)
        {
            foreach (var line in GeneratedHeader.Lines(cmd, "Data only: add per-field tweaks in your own code (fieldsFor overrides), not here."))
            {
                output.WriteLine(line);
            }

            output.WriteLine("");
            foreach (var line in Types.Replace("\r\n", "\n").Split('\n')) output.WriteLine(line);
            output.WriteLine("");
            output.WriteLine("export const domainSchema = {");

            foreach (var table in tables.Where(t => !t.IsView && !t.Ignore).OrderBy(t => t.Schema).ThenBy(t => t.Name))
            {
                WriteEntity(output, cmd, table);
            }

            output.WriteLine("} as const;");
            output.WriteLine("");
            output.WriteLine("export type DomainEntityName = keyof typeof domainSchema;");
        }

        private static void WriteEntity(IOutput output, GenerateCommand cmd, Table table)
        {
            var plan = RulePlanner.Plan(cmd, table);
            var columns = TypeScriptNames.Columns(cmd, table).ToList();
            var propertyByColumn = columns.ToDictionary(c => c.Name, c => TypeScriptNames.Property(c, cmd.TypeScript), StringComparer.OrdinalIgnoreCase);
            var byName = columns.ToDictionary(c => c.Name, c => c, StringComparer.OrdinalIgnoreCase);

            output.WriteLine("  " + TypeScriptNames.Interface(table) + ": {");
            if (table.PK != null && propertyByColumn.ContainsKey(table.PK.Name))
            {
                output.WriteLine("    primaryKey: " + TypeScriptNames.Quote(propertyByColumn[table.PK.Name]) + ",");
            }

            WriteColumns(output, cmd, table, plan, columns, byName, propertyByColumn);
            WriteTableChecks(output, plan, byName, propertyByColumn);

            if (plan.Skipped.Count > 0)
            {
                output.WriteLine("    serverOnly: [" + string.Join(", ", plan.Skipped.Select(s => TypeScriptNames.Quote(s.Name))) + "],");
            }

            output.WriteLine("  },");
        }

        private static void WriteColumns(IOutput output, GenerateCommand cmd, Table table, TableRulePlan plan, List<Column> columns, Dictionary<string, Column> byName, Dictionary<string, string> propertyByColumn)
        {
            var rulesOf = plan.Columns.ToDictionary(c => c.Column, c => c);
            var readOnly = RulePlanner.FilledByDatabaseOrLibrary(cmd, table);
            var applied = DefaultsTheModelApplies(cmd, table, columns, readOnly);

            output.WriteLine("    columns: {");
            foreach (var column in columns)
            {
                rulesOf.TryGetValue(column, out var rules);
                output.WriteLine("      " + Property(propertyByColumn[column.Name]) + ": " + ColumnSchema(column, rules, readOnly.Contains(column), applied.Contains(column), byName, propertyByColumn) + ",");
            }

            output.WriteLine("    },");
        }

        private static void WriteTableChecks(IOutput output, TableRulePlan plan, Dictionary<string, Column> byName, Dictionary<string, string> propertyByColumn)
        {
            if (plan.TableChecks.Count == 0) return;

            output.WriteLine("    tableChecks: [");
            foreach (var check in plan.TableChecks)
            {
                var names = string.Join(", ", check.Columns.Select(c => TypeScriptNames.Quote(propertyByColumn[c.Name])));
                output.WriteLine("      { " + Check(check.Rule, byName, propertyByColumn) + ", columns: [" + names + "] },");
            }

            output.WriteLine("    ],");
        }

        private static string Property(string name)
        {
            return IsIdentifier(name) ? name : TypeScriptNames.Quote(name);
        }

        private static bool IsIdentifier(string name)
        {
            return name.Length > 0 && !char.IsDigit(name[0]) && name.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '$');
        }

        // A column is optional in the form only when the generated entity fills it (ApplyDefaults, see Generator.WriteApplyDefaults); a default the model does not
        // apply (the option is off, tracking is off, or the default cannot be reproduced) leaves the API demanding the value.
        private static HashSet<Column> DefaultsTheModelApplies(GenerateCommand cmd, Table table, IEnumerable<Column> columns, ICollection<Column> readOnly)
        {
            if (!cmd.DefaultsFromConstraints || !cmd.TrackModifiedColumns || table.IsView) return new HashSet<Column>();
            return new HashSet<Column>(ColumnDefaults.Plan(table, columns, readOnly).Where(d => d.Expression != null).Select(d => d.Column));
        }

        private static string ColumnSchema(Column column, ColumnRules rules, bool readOnly, bool hasDefault, Dictionary<string, Column> byName, Dictionary<string, string> propertyByColumn)
        {
            var parts = new List<string> { "type: " + TypeScriptNames.Quote(ColumnType(column)) };

            if (column.IsNullable && (rules == null || !rules.NotNull)) parts.Add("nullable: true");
            if (hasDefault) parts.Add("hasDefault: true");
            if (readOnly) parts.Add("readOnly: true");

            AddDecimalParts(parts, column);
            if (rules != null) AddRuleParts(parts, rules, byName, propertyByColumn);
            return "{ " + string.Join(", ", parts) + " }";
        }

        private static void AddDecimalParts(List<string> parts, Column column)
        {
            if (column.PropertyType == "decimal" && column.NumericPrecision.HasValue)
            {
                parts.Add("precision: " + column.NumericPrecision.Value.ToString(CultureInfo.InvariantCulture));
                if (column.NumericScale.HasValue) parts.Add("scale: " + column.NumericScale.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static void AddRuleParts(List<string> parts, ColumnRules rules, Dictionary<string, Column> byName, Dictionary<string, string> propertyByColumn)
        {
            if (rules.MaxLength.HasValue && !rules.IsBinary) parts.Add("maxLength: " + rules.MaxLength.Value.ToString(CultureInfo.InvariantCulture));
            if (rules.MinDate.HasValue) parts.Add("minDate: " + TypeScriptNames.Quote(rules.MinDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            if (rules.MaxDateExclusive.HasValue) parts.Add("maxDateExclusive: " + TypeScriptNames.Quote(rules.MaxDateExclusive.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));

            if (rules.Checks.Count > 0)
            {
                parts.Add("checks: [" + string.Join(", ", rules.Checks.Select(c => "{ " + Check(c, byName, propertyByColumn) + " }")) + "]");
            }
        }

        internal static string ColumnType(Column column)
        {
            switch (column.PropertyType)
            {
                case "string": return "string";
                case "int":
                case "long":
                case "short":
                case "byte": return "integer";
                case "decimal":
                case "double":
                case "float": return "number";
                case "bool": return "boolean";
                case "Guid": return "guid";
                case "DateTimeOffset": return "datetime";
                case "TimeSpan": return "time";
                case "byte[]": return "binary";
                case "DateTime": return string.Equals(column.DataType, "date", StringComparison.OrdinalIgnoreCase) ? "date" : "datetime";
                default: return "unknown";
            }
        }

        private static string Check(CheckRule check, Dictionary<string, Column> byName, Dictionary<string, string> propertyByColumn)
        {
            var description = PredicateText.Describe(check.Predicate, name => propertyByColumn[name]);
            return "name: " + TypeScriptNames.Quote(check.Name) + ", description: " + TypeScriptNames.Quote(description) + ", rule: " + Rule(check.Predicate, byName, propertyByColumn);
        }

        private static string Rule(ICheckPredicate predicate, Dictionary<string, Column> byName, Dictionary<string, string> propertyByColumn)
        {
            var comparison = predicate as ComparisonPredicate;
            if (comparison != null)
            {
                var text = "{ op: " + TypeScriptNames.Quote(PredicateText.Symbol(comparison.Op)) + ", left: " + Operand(comparison.Left, comparison.Right, byName, propertyByColumn) + ", right: " + Operand(comparison.Right, comparison.Left, byName, propertyByColumn);
                var isText = comparison.Left.Kind == OperandKind.Text || comparison.Right.Kind == OperandKind.Text || IsTextColumn(comparison.Left, byName) || IsTextColumn(comparison.Right, byName);
                return text + (isText && comparison.IgnoreCase ? ", ignoreCase: true" : string.Empty) + " }";
            }

            var not = predicate as NotPredicate;
            if (not != null) return "{ not: " + Rule(not.Inner, byName, propertyByColumn) + " }";

            var junction = (JunctionPredicate)predicate;
            return "{ " + (junction.IsAnd ? "all" : "any") + ": [" + string.Join(", ", junction.Items.Select(i => Rule(i, byName, propertyByColumn))) + "] }";
        }

        private static bool IsTextColumn(Operand operand, Dictionary<string, Column> byName)
        {
            return operand.Kind == OperandKind.Column && CheckTranslator.FamilyOf(byName[operand.Column].PropertyType) == "text";
        }

        private static string Operand(Operand operand, Operand other, Dictionary<string, Column> byName, Dictionary<string, string> propertyByColumn)
        {
            switch (operand.Kind)
            {
                case OperandKind.Column:
                    return "{ column: " + TypeScriptNames.Quote(propertyByColumn[operand.Column]) + " }";
                case OperandKind.Length:
                    return "{ length: " + TypeScriptNames.Quote(propertyByColumn[operand.Column]) + (operand.TrimLeading ? ", trimLeading: true" : string.Empty) + " }";
                case OperandKind.Text:
                    return "{ text: " + TypeScriptNames.Quote(operand.Literal.TrimEnd(' ')) + " }";
                default:
                    return "{ value: " + NumberOrBoolean(operand, other, byName) + " }";
            }
        }

        // A bit column is compared with 0 or 1 in SQL; in TypeScript it is a boolean.
        private static string NumberOrBoolean(Operand operand, Operand other, Dictionary<string, Column> byName)
        {
            var bit = other.Kind == OperandKind.Column && CheckTranslator.FamilyOf(byName[other.Column].PropertyType) == "bool";
            if (!bit) return operand.Literal;
            return operand.Literal == "1" ? "true" : "false";
        }
    }
}
