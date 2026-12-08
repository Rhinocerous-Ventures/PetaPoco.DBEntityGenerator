using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PetaPoco.DBEntityGenerator.Validation
{
    /// <summary>A check constraint translated to a predicate. <see cref="Name"/> is the constraint name, used as the error code.</summary>
    internal sealed class CheckRule
    {
        public string Name;
        public ICheckPredicate Predicate;
    }

    /// <summary>Everything the generator knows to validate about one column. Both the C# rules and the TypeScript schema are written from this.</summary>
    internal sealed class ColumnRules
    {
        public Column Column;

        /// <summary>NOT NULL on a reference type, or a <c>[c] IS NOT NULL</c> check.</summary>
        public bool NotNull;

        /// <summary>Maximum characters (strings) or bytes (<see cref="IsBinary"/>).</summary>
        public int? MaxLength;
        public bool IsBinary;

        /// <summary>The range SQL Server accepts for datetime / smalldatetime; null for other types.</summary>
        public DateTime? MinDate;
        public DateTime? MaxDateExclusive;

        public List<CheckRule> Checks = new List<CheckRule>();

        public bool HasRules
        {
            get { return NotNull || MaxLength.HasValue || MinDate.HasValue || Checks.Count > 0; }
        }
    }

    /// <summary>A check that spans several columns. The error is reported on <see cref="Columns"/>[0].</summary>
    internal sealed class TableCheckRule
    {
        public CheckRule Rule;
        public List<Column> Columns = new List<Column>();
    }

    internal sealed class SkippedCheck
    {
        public string Name;
        public string Definition;
        public string Reason;
    }

    internal sealed class TableRulePlan
    {
        public Table Table;
        public List<ColumnRules> Columns = new List<ColumnRules>();
        public List<TableCheckRule> TableChecks = new List<TableCheckRule>();
        public List<SkippedCheck> Skipped = new List<SkippedCheck>();

        public bool HasRules
        {
            get { return Columns.Any(c => c.HasRules) || TableChecks.Count > 0; }
        }
    }

    internal static class RulePlanner
    {
        private const int UnboundedLength = 1073741823;

        /// <summary>
        /// The rules for every table that is written to the domain. Views are left out (they cannot be written to), and so are the columns the
        /// library or the database fills in: identity and computed columns, rowversion, and the audit columns (auditing stamps them after validation).
        /// </summary>
        public static List<TableRulePlan> Plan(GenerateCommand cmd, IEnumerable<Table> tables)
        {
            return tables
                .Where(t => !t.Ignore && !t.IsView)
                .OrderBy(t => t.Schema, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => Plan(cmd, t))
                .ToList();
        }

        internal static TableRulePlan Plan(GenerateCommand cmd, Table table)
        {
            var plan = new TableRulePlan { Table = table };

            var mapped = MappedColumns(cmd, table);
            var filled = FilledByDatabaseOrLibrary(cmd, table);

            var candidates = mapped.Where(c => !filled.Contains(c)).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
            var byName = candidates.ToDictionary(c => c.Name, c => new ColumnRules { Column = c }, StringComparer.OrdinalIgnoreCase);

            foreach (var rules in byName.Values) PlanColumn(rules);

            foreach (var constraint in table.CheckConstraints.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                PlanCheck(plan, constraint, byName);
            }

            plan.Columns.AddRange(candidates.Select(c => byName[c.Name]).Where(r => r.HasRules));
            return plan;
        }

        /// <summary>The columns the generated class has: not ignored in the config and not left out with --ignoreColumns.</summary>
        internal static List<Column> MappedColumns(GenerateCommand cmd, Table table)
        {
            return table.Columns.Where(c => !c.Ignore && !Helpers.IsIgnoredColumn(cmd.IgnoreColumns, c.Name)).ToList();
        }

        /// <summary>
        /// Columns a caller does not fill in: identity and computed columns, rowversion, and the audit columns (auditing stamps them after validation, found with
        /// the default aliases even when the AuditColumns section is absent). They get no validation rules and are read-only in a form.
        /// </summary>
        internal static HashSet<Column> FilledByDatabaseOrLibrary(GenerateCommand cmd, Table table)
        {
            var mapped = MappedColumns(cmd, table);
            var result = new HashSet<Column>(mapped.Where(c => c.IsAutoIncrement || c.IsComputed || IsRowVersion(c)));
            foreach (var column in AuditColumnPlanner.Plan(cmd.AuditColumns ?? new AuditColumnsConfig(), table, mapped).ColumnAttributes.Keys) result.Add(column);
            return result;
        }

        private static void PlanColumn(ColumnRules rules)
        {
            var column = rules.Column;
            var type = (column.DataType ?? string.Empty).ToLowerInvariant();

            if (!column.IsNullable && (column.PropertyType == "string" || column.PropertyType == "byte[]"))
            {
                rules.NotNull = true;
            }

            if (column.PropertyType == "string" && (type == "char" || type == "varchar" || type == "nchar" || type == "nvarchar") && IsBounded(column.MaxLength))
            {
                rules.MaxLength = column.MaxLength;
            }
            else if (column.PropertyType == "byte[]" && (type == "binary" || type == "varbinary") && IsBounded(column.MaxLength))
            {
                rules.MaxLength = column.MaxLength;
                rules.IsBinary = true;
            }

            if (column.PropertyType == "DateTime")
            {
                if (type == "datetime")
                {
                    rules.MinDate = new DateTime(1753, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
                }
                else if (type == "smalldatetime")
                {
                    rules.MinDate = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
                    rules.MaxDateExclusive = new DateTime(2079, 6, 7, 0, 0, 0, DateTimeKind.Unspecified);
                }
            }
        }

        private static bool IsBounded(int? length)
        {
            return length.HasValue && length.Value > 0 && length.Value < UnboundedLength;
        }

        private static bool IsRowVersion(Column column)
        {
            var type = (column.DataType ?? string.Empty).ToLowerInvariant();
            return type == "timestamp" || type == "rowversion";
        }

        private static void PlanCheck(TableRulePlan plan, CheckConstraint constraint, Dictionary<string, ColumnRules> byName)
        {
            Func<string, Column> resolve = name =>
            {
                ColumnRules found;
                return byName.TryGetValue(name, out found) ? found.Column : null;
            };

            var translation = CheckTranslator.Translate(constraint.Definition, resolve);
            if (translation.NotTranslated != null)
            {
                plan.Skipped.Add(new SkippedCheck { Name = constraint.Name, Definition = constraint.Definition, Reason = translation.NotTranslated });
                return;
            }

            if (translation.RequiredColumn != null)
            {
                byName[translation.RequiredColumn].NotNull = true;
                return;
            }

            var names = new List<string>();
            translation.Predicate.CollectColumns(names);
            var rule = new CheckRule { Name = constraint.Name, Predicate = translation.Predicate };

            if (names.Count == 1)
            {
                byName[names[0]].Checks.Add(rule);
                return;
            }

            var tableCheck = new TableCheckRule { Rule = rule };
            tableCheck.Columns.AddRange(names.Select(n => resolve(n)));
            plan.TableChecks.Add(tableCheck);
        }
    }

    /// <summary>A predicate as a sentence for an error message, using property names.</summary>
    internal static class PredicateText
    {
        public static string Describe(ICheckPredicate predicate, Func<string, string> propertyOf)
        {
            return Write(predicate, propertyOf, false);
        }

        private static string Write(ICheckPredicate predicate, Func<string, string> propertyOf, bool nested)
        {
            var comparison = predicate as ComparisonPredicate;
            if (comparison != null)
            {
                return Operand(comparison.Left, propertyOf) + " " + Symbol(comparison.Op) + " " + Operand(comparison.Right, propertyOf);
            }

            var not = predicate as NotPredicate;
            if (not != null) return "NOT (" + Write(not.Inner, propertyOf, false) + ")";

            var junction = (JunctionPredicate)predicate;
            var text = string.Join(junction.IsAnd ? " AND " : " OR ", junction.Items.Select(i => Write(i, propertyOf, true)));
            return nested ? "(" + text + ")" : text;
        }

        internal static string Symbol(CompareOp op)
        {
            switch (op)
            {
                case CompareOp.Eq: return "=";
                case CompareOp.Ne: return "<>";
                case CompareOp.Gt: return ">";
                case CompareOp.Ge: return ">=";
                case CompareOp.Lt: return "<";
                default: return "<=";
            }
        }

        private static string Operand(Operand operand, Func<string, string> propertyOf)
        {
            switch (operand.Kind)
            {
                case OperandKind.Column: return propertyOf(operand.Column);
                case OperandKind.Length: return "len(" + propertyOf(operand.Column) + ")";
                case OperandKind.Text: return "'" + operand.Literal + "'";
                default: return operand.Literal;
            }
        }
    }
}
