namespace PetaPoco.DBEntityGenerator
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Data.Common;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>What <c>--auditMigration</c> was asked for.</summary>
    public class AuditMigrationRequest
    {
        /// <summary>"table" or "schema.table". Always explicit: a migration is opt-in per table.</summary>
        public string[] Tables { get; set; }

        /// <summary>Created, Modified, CreatedBy, ModifiedBy, Deleted. Null means the first four.</summary>
        public string[] Roles { get; set; }
    }

    /// <summary>One thing the pre-flight check found that adding a column could affect.</summary>
    public class PreflightFinding
    {
        public string Table { get; set; }
        public string Detail { get; set; }
    }

    /// <summary>Collects the script in memory so nothing is written to a file until the whole run succeeded.</summary>
    internal sealed class ListOutput : IOutput
    {
        public List<string> Lines { get; } = new List<string>();

        public void WriteLine(string text)
        {
            Lines.Add(text);
        }

        public void Dispose()
        {
        }
    }

    internal sealed class DominantColumn
    {
        public string Name;
        public string SqlType;
        public int Tables;
    }

    /// <summary>
    /// Builds the reviewable DbUp script that adds missing audit columns. Add only, never rename or drop; every new column is NULL
    /// so existing rows and other writers stay valid; every statement is guarded by COL_LENGTH so the script can run twice.
    /// Pure text building over an already-read schema, so it is tested without a database.
    /// </summary>
    internal static class AuditMigrationBuilder
    {
        private static readonly Regex SafeName = new Regex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        private const string Created = "Created";
        private const string Modified = "Modified";
        private const string CreatedBy = "CreatedBy";
        private const string ModifiedBy = "ModifiedBy";
        private const string Deleted = "Deleted";

        private static readonly string[] AllRoles = { Created, Modified, CreatedBy, ModifiedBy, Deleted };
        private static readonly string[] DefaultRoles = { Created, Modified, CreatedBy, ModifiedBy };

        // Used when no table in the database has the role yet; the same defaults the plan shows.
        private static readonly Dictionary<string, string> FallbackTypes = new Dictionary<string, string>
        {
            { Created, "datetime2(3)" },
            { Modified, "datetime2(3)" },
            { CreatedBy, "int" },
            { ModifiedBy, "int" },
            { Deleted, "datetime2(3)" }
        };

        public static string[] ParseRoles(string[] roles)
        {
            if (roles == null || roles.Length == 0) return DefaultRoles;

            var parsed = new List<string>();
            foreach (var role in roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()))
            {
                var match = AllRoles.FirstOrDefault(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                {
                    throw new ArgumentException(string.Format("Unknown role '{0}'. Valid roles: {1}.", role, string.Join(", ", AllRoles)));
                }

                if (!parsed.Contains(match)) parsed.Add(match);
            }

            return parsed.Count == 0 ? DefaultRoles : parsed.ToArray();
        }

        public static string[] AliasesFor(string role, AuditColumnsConfig config)
        {
            switch (role)
            {
                case Created: return config.Created ?? new[] { "Created", "CreatedDate", "CreateDate", "CreatedAt", "DateCreated" };
                case Modified: return config.Modified ?? new[] { "Modified", "ModifiedDate", "Updated", "LastModified" };
                case CreatedBy: return config.CreatedBy ?? new[] { "CreatedBy", "CreatedByUserId", "CreatedById" };
                case ModifiedBy: return config.ModifiedBy ?? new[] { "ModifiedBy", "ModifiedByUserId", "UpdatedBy" };
                default: return config.SoftDelete ?? new[] { "Deleted", "DeletedAt", "DeletedDate", "IsDeleted" };
            }
        }

        /// <summary>
        /// Whether a type can fill the role under the library's rules. A dominant type that can't (for example IsDeleted bit NOT NULL
        /// as a soft-delete marker, which a new NULL column could not copy) is skipped, so the script never adds a column the library
        /// would reject at startup.
        /// </summary>
        internal static bool IsAcceptable(string role, string sqlType)
        {
            var type = (sqlType ?? string.Empty).Split('(')[0];
            var timestamp = type == "datetime" || type == "datetime2" || type == "datetimeoffset" || type == "smalldatetime";
            switch (role)
            {
                case Created:
                case Modified:
                case Deleted:
                    return timestamp;
                default:
                    return type == "int" || type == "bigint" || type == "smallint" || type == "uniqueidentifier"
                           || type == "char" || type == "varchar" || type == "nchar" || type == "nvarchar";
            }
        }

        /// <summary>The name and type most tables already use for a role, so new columns look like the existing ones and the aliases find them.</summary>
        public static DominantColumn Dominant(Tables tables, string role, string[] aliases)
        {
            if (aliases == null || aliases.Length == 0)
                throw new ArgumentException(string.Format("The {0} alias list in the config is empty; give it at least one column name.", role));

            var groups = tables
                .Where(t => !t.IsView)
                .SelectMany(t => t.Columns.Where(c => !c.Ignore && !string.IsNullOrEmpty(c.SqlType) && IsAcceptable(role, c.SqlType) && aliases.Any(a => Same(a, c.Name))).Select(c => new { Table = t, Column = c }))
                .GroupBy(x => new { x.Column.Name, x.Column.SqlType })
                .Select(g => new DominantColumn { Name = g.Key.Name, SqlType = g.Key.SqlType, Tables = g.Select(x => x.Table).Distinct().Count() })
                .OrderByDescending(d => d.Tables)
                .ThenBy(d => Array.FindIndex(aliases, a => Same(a, d.Name)))
                .ThenBy(d => d.SqlType, StringComparer.Ordinal)
                .ToList();

            if (groups.Count > 0 && SafeName.IsMatch(groups[0].Name)) return groups[0];
            if (!SafeName.IsMatch(aliases[0]))
                throw new ArgumentException(string.Format("'{0}' is not a valid column name for {1}.", aliases[0], role));
            return new DominantColumn { Name = aliases[0], SqlType = FallbackTypes[role], Tables = 0 };
        }

        public static string Build(Tables schema, AuditMigrationRequest request, AuditColumnsConfig config, IList<PreflightFinding> preflight)
        {
            config = config ?? new AuditColumnsConfig();
            var roles = ParseRoles(request.Roles);
            var text = new StringBuilder();
            var warnings = new List<string>();
            var targets = ResolveTables(schema, request.Tables, warnings);

            text.AppendLine("-- Audit columns: adds what is missing, never renames or drops.");
            text.AppendLine("-- New columns are NULL with no backfill, so existing rows and other writers stay valid. Safe to run twice.");
            text.AppendLine("-- Tables: " + (targets.Count == 0 ? "(none)" : string.Join(", ", targets.Select(Qualified))));
            text.AppendLine("-- Roles: " + string.Join(", ", roles));

            var chosen = WriteChosenColumns(text, schema, roles, config);

            foreach (var warning in warnings) text.AppendLine("-- WARNING: " + warning);

            WritePreflight(text, preflight);

            foreach (var table in targets)
            {
                text.AppendLine();
                foreach (var role in roles) WriteRole(text, table, role, chosen[role], config);
            }

            return text.ToString();
        }

        private static Dictionary<string, DominantColumn> WriteChosenColumns(StringBuilder text, Tables schema, string[] roles, AuditColumnsConfig config)
        {
            var chosen = new Dictionary<string, DominantColumn>();
            foreach (var role in roles)
            {
                var dominant = Dominant(schema, role, AliasesFor(role, config));
                chosen[role] = dominant;
                text.AppendLine(string.Format("-- {0}: {1} {2}{3}", role, dominant.Name, dominant.SqlType,
                    dominant.Tables > 0 ? string.Format(" (most common: {0} tables)", dominant.Tables) : " (no table has it yet, default type)"));
            }

            return chosen;
        }

        private static void WritePreflight(StringBuilder text, IList<PreflightFinding> preflight)
        {
            text.AppendLine("--");
            text.AppendLine("-- PRE-FLIGHT: what adding a column can affect. Review before applying; other applications can't be detected,");
            text.AppendLine("-- so confirm with the owners of anything that reads or writes these tables.");
            if (preflight == null || preflight.Count == 0)
            {
                text.AppendLine("--   nothing found for the listed tables in procedures, views, triggers or table features.");
                return;
            }

            foreach (var finding in preflight.OrderBy(f => f.Table).ThenBy(f => f.Detail))
                text.AppendLine(string.Format("--   {0}: {1}", finding.Table, OneLine(finding.Detail)));
        }

        private static void WriteRole(StringBuilder text, Table table, string role, DominantColumn column, AuditColumnsConfig config)
        {
            var existing = Existing(table, role, config);
            if (existing.Count > 0)
            {
                text.AppendLine(string.Format("-- {0}: {1} already has {2}", Qualified(table), role, string.Join(", ", existing.Select(c => c.Name))));
                return;
            }

            text.AppendLine(string.Format("IF COL_LENGTH(N'{0}', N'{1}') IS NULL", Literal(Bracketed(table)), Literal(column.Name)));
            text.AppendLine(string.Format("    ALTER TABLE {0} ADD [{1}] {2} NULL;", Bracketed(table), column.Name, SafeType(column.SqlType)));
        }

        internal static string ExplicitFor(AuditTableConfig tableConfig, string role)
        {
            switch (role)
            {
                case Created: return tableConfig.Created;
                case Modified: return tableConfig.Modified;
                case CreatedBy: return tableConfig.CreatedBy;
                case ModifiedBy: return tableConfig.ModifiedBy;
                default: return tableConfig.Deleted;
            }
        }

        // A column the config names for this table counts as the role's column, so a table that has it under a different name isn't given a second one.
        private static List<Column> Existing(Table table, string role, AuditColumnsConfig config)
        {
            var named = ExplicitFor(AuditColumnPlanner.FindTableConfig(config, table), role);
            var columns = table.Columns.Where(c => !c.Ignore).ToList();
            return !string.IsNullOrWhiteSpace(named) && columns.Any(c => Same(c.Name, named))
                ? columns.Where(c => Same(c.Name, named)).ToList()
                : columns.Where(c => AliasesFor(role, config).Any(a => Same(a, c.Name))).ToList();
        }

        /// <summary>The requested tables that can't be migrated (not found, ambiguous, or a view), so a run can fail instead of writing a script that skips them.</summary>
        public static List<string> Unresolved(Tables schema, string[] requested)
        {
            var warnings = new List<string>();
            ResolveTables(schema, requested, warnings);
            return warnings;
        }

        private static List<Table> ResolveTables(Tables schema, string[] requested, List<string> warnings)
        {
            var found = new List<Table>();
            foreach (var name in (requested ?? new string[0]).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()))
            {
                var matches = schema.Where(t => Same(t.Name, name) || Same(t.Schema + "." + t.Name, name)).ToList();
                if (matches.Count == 0) { warnings.Add(string.Format("table '{0}' was not found and is skipped.", name)); continue; }
                if (matches.Count > 1) { warnings.Add(string.Format("'{0}' matches more than one table ({1}); use schema.table. Skipped.", name, string.Join(", ", matches.Select(Qualified)))); continue; }
                if (matches[0].IsView) { warnings.Add(string.Format("'{0}' is a view and is skipped.", name)); continue; }
                if (!found.Contains(matches[0])) found.Add(matches[0]);
            }

            return found;
        }

        private static string Qualified(Table t)
        {
            return string.IsNullOrEmpty(t.Schema) ? t.Name : t.Schema + "." + t.Name;
        }

        private static string Bracketed(Table t)
        {
            var name = "[" + t.Name.Replace("]", "]]") + "]";
            return string.IsNullOrEmpty(t.Schema) ? name : "[" + t.Schema.Replace("]", "]]") + "]." + name;
        }

        private static string Literal(string value)
        {
            return value.Replace("'", "''");
        }

        // The type text comes from the database or the fallbacks, never from free text, but it ends up in a committed script.
        private static string SafeType(string sqlType)
        {
            if (!Regex.IsMatch(sqlType, @"^[a-z0-9]+(\((\d+(,\d+)?|max)\))?$"))
                throw new InvalidOperationException("Unexpected SQL type '" + sqlType + "'.");
            return sqlType;
        }

        private static string OneLine(string text)
        {
            return Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();
        }

        private static bool Same(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The checks the plan lists for adding a column: <c>INSERT INTO t VALUES (...)</c> without a column list and <c>SELECT *</c> in
    /// procedures, views and triggers that mention the table; triggers; CDC, replication and temporal tables; schema-bound views.
    /// The text analysis is a heuristic that errs toward reporting.
    /// </summary>
    internal static class AuditPreflight
    {
        public static IEnumerable<string> AnalyzeModule(string schema, string table, string moduleName, string definition)
        {
            if (string.IsNullOrEmpty(definition)) yield break;

            var name = Regex.Escape(table);
            var qualified = string.IsNullOrEmpty(schema) ? string.Empty : @"(\[?" + Regex.Escape(schema) + @"\]?\.)?";
            var target = qualified + @"\[?" + name + @"\]?";

            // WITH (TABLOCK) and similar hints may sit between the table and the rows
            if (Regex.IsMatch(definition, @"\bINSERT\s+(INTO\s+)?" + target + @"\s*(WITH\s*\([^)]*\)\s*)?(VALUES|SELECT|EXEC|DEFAULT)\b", RegexOptions.IgnoreCase))
                yield return string.Format("{0} inserts into it without a column list; a new column would break the insert", moduleName);

            if (Regex.IsMatch(definition, @"\bSELECT\s+(DISTINCT\s+)?(TOP\s*\(?\s*\d+\s*\)?\s+)?(\[?\w+\]?\.)?\*", RegexOptions.IgnoreCase)
                && Regex.IsMatch(definition, @"\b(FROM|JOIN)\s+" + target + @"\b", RegexOptions.IgnoreCase))
                yield return string.Format("{0} uses SELECT * on a query that reads it; its output gains the new columns", moduleName);
        }

        public static List<PreflightFinding> Run(DbConnection connection, DbProviderFactory factory, IEnumerable<Table> tables)
        {
            var findings = new List<PreflightFinding>();
            foreach (var table in tables)
            {
                var label = string.IsNullOrEmpty(table.Schema) ? table.Name : table.Schema + "." + table.Name;
                // Bracketed, so OBJECT_ID resolves a name that contains a dot or a space
                var qualified = (string.IsNullOrEmpty(table.Schema) ? string.Empty : "[" + table.Schema.Replace("]", "]]") + "].") + "[" + table.Name.Replace("]", "]]") + "]";

                foreach (var trigger in Read(connection, factory, "SELECT t.name FROM sys.triggers t WHERE t.parent_id = OBJECT_ID(@t)", qualified, r => r.GetString(0)))
                    findings.Add(new PreflightFinding { Table = label, Detail = "trigger " + trigger + " is defined on it" });

                foreach (var feature in TableFeatures(connection, factory, qualified))
                    findings.Add(new PreflightFinding { Table = label, Detail = feature });

                foreach (var detail in ModuleDetails(connection, factory, table))
                    findings.Add(new PreflightFinding { Table = label, Detail = detail });
            }

            return findings;
        }

        private static IEnumerable<string> ModuleDetails(DbConnection connection, DbProviderFactory factory, Table table)
        {
            var modules = Read(connection, factory,
                @"SELECT CONCAT(s.name COLLATE DATABASE_DEFAULT, '.', o.name COLLATE DATABASE_DEFAULT, ' (', o.type_desc COLLATE DATABASE_DEFAULT, ')'), m.definition, m.is_schema_bound
                  FROM sys.sql_modules m
                  JOIN sys.objects o ON o.object_id = m.object_id
                  JOIN sys.schemas s ON s.schema_id = o.schema_id
                  WHERE m.definition LIKE @t ESCAPE '\'",
                "%" + EscapeLike(table.Name) + "%",
                r => new { Name = r.GetString(0), Definition = r.IsDBNull(1) ? null : r.GetString(1), SchemaBound = !r.IsDBNull(2) && Convert.ToInt32(r.GetValue(2)) == 1 });

            foreach (var module in modules)
            {
                foreach (var detail in AnalyzeModule(table.Schema, table.Name, module.Name, module.Definition))
                    yield return detail;

                if (module.SchemaBound && Regex.IsMatch(module.Definition ?? string.Empty, @"\b" + Regex.Escape(table.Name) + @"\b", RegexOptions.IgnoreCase))
                    yield return module.Name + " is WITH SCHEMABINDING and references it; adding a column can be blocked or force a rebuild";
            }
        }

        private static IEnumerable<string> TableFeatures(DbConnection connection, DbProviderFactory factory, string qualified)
        {
            var features = new List<string>();
            using (var command = factory.CreateCommand())
            {
                command.Connection = connection;
                command.CommandText = "SELECT * FROM sys.tables WHERE object_id = OBJECT_ID(@t)";
                AddParameter(command, "@t", qualified);
                using (var reader = command.ExecuteReader())
                {
                    if (!reader.Read()) return features;
                    if (Flag(reader, "is_tracked_by_cdc")) features.Add("change data capture (CDC) is enabled on it");
                    if (Flag(reader, "is_replicated") || Flag(reader, "is_merge_published") || Flag(reader, "is_published"))
                        features.Add("it is replicated or published");
                    if (HasColumn(reader, "temporal_type") && Convert.ToInt32(reader["temporal_type"]) != 0)
                        features.Add("it is a temporal (system-versioned) table or its history table");
                }
            }

            return features;
        }

        private static List<T> Read<T>(DbConnection connection, DbProviderFactory factory, string sql, string parameter, Func<IDataRecord, T> map)
        {
            var rows = new List<T>();
            using (var command = factory.CreateCommand())
            {
                command.Connection = connection;
                command.CommandText = sql;
                AddParameter(command, "@t", parameter);
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read()) rows.Add(map(reader));
                }
            }

            return rows;
        }

        private static void AddParameter(DbCommand command, string name, string value)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        private static bool HasColumn(IDataRecord record, string name)
        {
            for (var i = 0; i < record.FieldCount; i++)
            {
                if (string.Equals(record.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        private static bool Flag(IDataRecord record, string name)
        {
            return HasColumn(record, name) && !record.IsDBNull(record.GetOrdinal(name)) && Convert.ToBoolean(record[name]);
        }

        private static string EscapeLike(string value)
        {
            return value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
        }
    }

    /// <summary>Reads the schema, runs the pre-flight and writes the script. SQL Server only, like the plan.</summary>
    internal static class AuditMigrationRunner
    {
        public static void Run(GenerateCommand command, AuditMigrationRequest request, IOutput output)
        {
            if (!string.Equals(command.ProviderName, "SqlServer", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("--auditMigration supports SqlServer only.");
            if (string.IsNullOrWhiteSpace(command.ConnectionString))
                throw new InvalidOperationException("A connection string is required (--connectionString or --config).");
            if (request.Tables == null || request.Tables.All(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("--tables is required: a migration is opt-in per table (for example --tables dbo.Widget,dbo.Invoice).");

            AuditMigrationBuilder.ParseRoles(request.Roles);

            var factory = DbProviderFactories.GetFactory(command.ProviderName);
            using (var connection = factory.CreateConnection())
            {
                connection.ConnectionString = command.ConnectionString;
                connection.Open();
                var schema = new SchemaReaders.SqlServerSchemaReader().ReadSchema(connection, factory);
                var unresolved = AuditMigrationBuilder.Unresolved(schema, request.Tables);
                if (unresolved.Count > 0)
                    throw new InvalidOperationException("Nothing was written. " + string.Join(" ", unresolved));

                var wanted = schema.Where(t => !t.IsView && request.Tables.Any(n => string.Equals(n.Trim(), t.Name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n.Trim(), t.Schema + "." + t.Name, StringComparison.OrdinalIgnoreCase))).ToList();
                var findings = AuditPreflight.Run(connection, factory, wanted);
                var script = AuditMigrationBuilder.Build(schema, request, command.AuditColumns, findings);
                foreach (var line in script.TrimEnd().Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)) output.WriteLine(line);
            }
        }
    }
}
