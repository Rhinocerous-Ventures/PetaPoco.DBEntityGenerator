namespace PetaPoco.DBEntityGenerator
{
    using System;
    using System.Collections.Generic;
    using System.Linq;

    /// <summary>
    /// The "AuditColumns" section of the config file. When it is present the generator writes the library's audit attributes
    /// (as text, so the generator itself keeps no dependency on the library) on the properties that fill each audit role,
    /// so the mapping is explicit in the generated file and shows up in code review on every regeneration.
    /// </summary>
    public class AuditColumnsConfig
    {
        /// <summary>Namespace of the audit attributes: Rhino.Lib.Core.Auditing (default), or the audit namespace of another library built from the same code.</summary>
        public string Namespace { get; set; }

        /// <summary>Column names that fill each role (case-insensitive). Null keeps the defaults, which match the library's.</summary>
        public string[] Created { get; set; }
        public string[] Modified { get; set; }
        public string[] CreatedBy { get; set; }
        public string[] ModifiedBy { get; set; }
        public string[] SoftDelete { get; set; }

        /// <summary>Per-table overrides, keyed by "table" or "schema.table".</summary>
        public Dictionary<string, AuditTableConfig> Tables { get; set; }

        public AuditColumnsConfig()
        {
            Tables = new Dictionary<string, AuditTableConfig>(StringComparer.InvariantCultureIgnoreCase);
        }
    }

    public class AuditTableConfig
    {
        /// <summary>False writes [NoAudit]: the table gets no stamping and no soft delete.</summary>
        public bool Audit { get; set; }

        /// <summary>False writes [HardDelete]: DELETE stays a real delete when soft delete is on.</summary>
        public bool SoftDelete { get; set; }

        /// <summary>Names the column for a role, for a table where the aliases find none or more than one.</summary>
        public string Created { get; set; }
        public string Modified { get; set; }
        public string CreatedBy { get; set; }
        public string ModifiedBy { get; set; }
        public string Deleted { get; set; }

        public AuditTableConfig()
        {
            Audit = true;
            SoftDelete = true;
        }
    }

    internal enum AuditRoleName
    {
        Created,
        Modified,
        CreatedBy,
        ModifiedBy,
        Deleted
    }

    internal sealed class AuditPlan
    {
        public List<string> ClassAttributes { get; } = new List<string>();
        public Dictionary<Column, string> ColumnAttributes { get; } = new Dictionary<Column, string>();
        public List<string> Warnings { get; } = new List<string>();
    }

    internal static class AuditColumnPlanner
    {
        internal const string DefaultNamespace = "Rhino.Lib.Core.Auditing";

        private static readonly string[] DefaultCreated = { "Created", "CreatedDate", "CreateDate", "CreatedAt", "DateCreated" };
        private static readonly string[] DefaultModified = { "Modified", "ModifiedDate", "Updated", "LastModified" };
        private static readonly string[] DefaultCreatedBy = { "CreatedBy", "CreatedByUserId", "CreatedById" };
        private static readonly string[] DefaultModifiedBy = { "ModifiedBy", "ModifiedByUserId", "UpdatedBy" };
        private static readonly string[] DefaultSoftDelete = { "Deleted", "DeletedAt", "DeletedDate", "IsDeleted" };

        public static AuditPlan Plan(AuditColumnsConfig config, Table table, IEnumerable<Column> columns)
        {
            var plan = new AuditPlan();
            if (config == null) return plan;

            var ns = string.IsNullOrWhiteSpace(config.Namespace) ? DefaultNamespace : config.Namespace.Trim();

            // A view can't be written to, and its columns can look like audit columns the library would reject at startup.
            if (table.IsView)
            {
                plan.ClassAttributes.Add("[" + ns + ".NoAudit]");
                return plan;
            }

            var tableConfig = FindTableConfig(config, table);

            if (!tableConfig.Audit)
            {
                plan.ClassAttributes.Add("[" + ns + ".NoAudit]");
                return plan;
            }

            var candidates = columns.Where(c => !c.Ignore).ToList();
            Assign(plan, ns, table, candidates, AuditRoleName.Created, config.Created ?? DefaultCreated, tableConfig.Created);
            Assign(plan, ns, table, candidates, AuditRoleName.Modified, config.Modified ?? DefaultModified, tableConfig.Modified);
            Assign(plan, ns, table, candidates, AuditRoleName.CreatedBy, config.CreatedBy ?? DefaultCreatedBy, tableConfig.CreatedBy);
            Assign(plan, ns, table, candidates, AuditRoleName.ModifiedBy, config.ModifiedBy ?? DefaultModifiedBy, tableConfig.ModifiedBy);

            if (tableConfig.SoftDelete)
            {
                Assign(plan, ns, table, candidates, AuditRoleName.Deleted, config.SoftDelete ?? DefaultSoftDelete, tableConfig.Deleted);
            }
            else
            {
                plan.ClassAttributes.Add("[" + ns + ".HardDelete]");
            }

            return plan;
        }

        internal static AuditTableConfig FindTableConfig(AuditColumnsConfig config, Table table)
        {
            if (config.Tables == null) return new AuditTableConfig();

            // "schema.table" is the more specific key, so it wins over a bare table name.
            AuditTableConfig found;
            if ((!string.IsNullOrEmpty(table.Schema) && config.Tables.TryGetValue(table.Schema + "." + table.Name, out found)) ||
                config.Tables.TryGetValue(table.Name, out found))
            {
                return found ?? new AuditTableConfig();
            }

            return new AuditTableConfig();
        }

        /// <summary>What matches a role in one table: the candidate columns, and why the one match (if there is one) is unusable.</summary>
        internal sealed class RoleResolution
        {
            public List<Column> Candidates = new List<Column>();
            public Column Column;      // set when exactly one candidate fits the role
            public string Problem;     // set when there are several candidates or the single one has the wrong type
        }

        internal static RoleResolution Resolve(AuditRoleName role, IEnumerable<Column> columns, string[] aliases, string explicitColumn)
        {
            var result = new RoleResolution();
            var all = columns.Where(c => !c.Ignore).ToList();
            result.Candidates = !string.IsNullOrWhiteSpace(explicitColumn)
                ? all.Where(c => Same(c.Name, explicitColumn) || Same(c.PropertyName, explicitColumn)).ToList()
                : all.Where(c => aliases.Any(a => Same(c.Name, a) || Same(c.PropertyName, a))).ToList();

            if (result.Candidates.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(explicitColumn)) result.Problem = "the column '" + explicitColumn + "' named in the config does not exist";
                return result;
            }

            if (result.Candidates.Count > 1)
            {
                result.Problem = "more than one candidate (" + string.Join(", ", result.Candidates.Select(c => c.Name)) + ")";
                return result;
            }

            result.Problem = TypeProblem(role, result.Candidates[0]);
            if (result.Problem == null) result.Column = result.Candidates[0];
            return result;
        }

        private static void Assign(AuditPlan plan, string ns, Table table, List<Column> columns, AuditRoleName role, string[] aliases, string explicitColumn)
        {
            List<Column> matches;
            if (!string.IsNullOrWhiteSpace(explicitColumn))
            {
                matches = columns.Where(c => Same(c.Name, explicitColumn) || Same(c.PropertyName, explicitColumn)).ToList();
                if (matches.Count == 0)
                {
                    plan.Warnings.Add(string.Format("{0}: the {1} column '{2}' named in the config does not exist; no attribute written.", table.ClassName, role, explicitColumn));
                    return;
                }
            }
            else
            {
                matches = columns.Where(c => aliases.Any(a => Same(c.Name, a) || Same(c.PropertyName, a))).ToList();
            }

            if (matches.Count == 0) return;

            if (matches.Count > 1)
            {
                plan.Warnings.Add(string.Format("{0}: more than one candidate for {1} ({2}); no attribute written. Name the right one under AuditColumns.Tables, or set \"Audit\": false.",
                    table.ClassName, role, string.Join(", ", matches.Select(m => m.PropertyName))));
                return;
            }

            var column = matches[0];
            var problem = TypeProblem(role, column);
            if (problem != null)
            {
                plan.Warnings.Add(string.Format("{0}.{1}: {2}; no attribute written for {3}.", table.ClassName, column.PropertyName, problem, role));
                return;
            }

            if (plan.ColumnAttributes.ContainsKey(column))
            {
                plan.Warnings.Add(string.Format("{0}.{1} would be both {2} and another audit role; only the first is written.", table.ClassName, column.PropertyName, role));
                return;
            }

            plan.ColumnAttributes[column] = string.Format("[{0}.AuditColumn({0}.AuditRole.{1})]", ns, role);
        }

        // The same rules the library enforces at startup, so a mismatch shows up while generating instead.
        internal static string TypeProblem(AuditRoleName role, Column column)
        {
            var type = column.PropertyType;
            switch (role)
            {
                case AuditRoleName.Created:
                case AuditRoleName.Modified:
                    return IsTimestamp(type) ? null : "is " + type + " but a timestamp role needs DateTime or DateTimeOffset";
                case AuditRoleName.Deleted:
                    if (IsTimestamp(type)) return column.IsNullable ? null : "is a non-nullable " + type + ", but a soft-delete timestamp has to be nullable (null means active)";
                    if (type == "bool") return column.IsNullable ? "is a nullable bool, which would hide rows with NULL; make it NOT NULL" : null;
                    return "is " + type + " but the soft-delete marker needs a nullable DateTime/DateTimeOffset or a bool";
                default:
                    return type == "int" || type == "long" || type == "short" || type == "Guid" || type == "string" || type == "System.Guid"
                        ? null
                        : "is " + type + " but a user role needs int, long, short, Guid or string";
            }
        }

        private static bool IsTimestamp(string type)
        {
            return type == "DateTime" || type == "DateTimeOffset" || type == "System.DateTime" || type == "System.DateTimeOffset";
        }

        private static bool Same(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }
}
