namespace PetaPoco.DBEntityGenerator
{
    using System;
    using System.Collections.Generic;
    using System.Data;
    using System.Data.Common;
    using System.Globalization;
    using System.Linq;
    using System.Text;
    using System.Text.RegularExpressions;

    /// <summary>A unique index or constraint, read from sys.indexes, that a soft-deleted row would keep occupying.</summary>
    public class UniqueIndexInfo
    {
        public string Schema { get; set; }
        public string Table { get; set; }
        public string Name { get; set; }
        public bool IsConstraint { get; set; }
        public string Columns { get; set; }
        public string Filter { get; set; }
    }

    /// <summary>One table's row of the report.</summary>
    internal sealed class AuditReportRow
    {
        public string Schema;
        public string Table;
        public string Status;
        public readonly Dictionary<AuditRoleName, string> Roles = new Dictionary<AuditRoleName, string>();
        public readonly List<string> Notes = new List<string>();
        public readonly List<string> Problems = new List<string>();
        public bool HasProblem;
        public bool IsSoftDeleteCandidate;
        public string SoftDeleteColumn;
    }

    internal sealed class AuditReport
    {
        public string Database;
        public List<AuditReportRow> Rows = new List<AuditReportRow>();
        public List<string> Summary = new List<string>();
        public List<KeyValuePair<AuditReportRow, UniqueIndexInfo>> IndexesAtRisk = new List<KeyValuePair<AuditReportRow, UniqueIndexInfo>>();
    }

    /// <summary>
    /// What each table has for each audit role under the generator's rules, before anything is changed: the read-only first step of
    /// the audit plan. It answers where the library would stop at startup (ambiguous or wrongly typed columns), which tables have
    /// no audit columns, which columns disagree with the dominant type, and which unique indexes would block re-creating a record
    /// that was soft-deleted. Pure over an already-read schema, so it is tested without a database.
    /// </summary>
    internal static class AuditReportBuilder
    {
        private static readonly AuditRoleName[] Roles =
        {
            AuditRoleName.Created, AuditRoleName.Modified, AuditRoleName.CreatedBy, AuditRoleName.ModifiedBy, AuditRoleName.Deleted
        };

        public static AuditReport Build(Tables schema, AuditColumnsConfig config, IEnumerable<UniqueIndexInfo> uniqueIndexes, string database)
        {
            config = config ?? new AuditColumnsConfig();
            var report = new AuditReport { Database = database };
            var tables = schema.Where(t => !t.IsView && !t.Ignore).OrderBy(t => t.Schema, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var dominant = Roles.ToDictionary(r => r, r => AuditMigrationBuilder.Dominant(schema, r.ToString(), AuditMigrationBuilder.AliasesFor(r.ToString(), config)));

            foreach (var table in tables) report.Rows.Add(BuildRow(table, config, dominant));

            foreach (var row in report.Rows.Where(r => r.IsSoftDeleteCandidate))
            {
                foreach (var index in (uniqueIndexes ?? Enumerable.Empty<UniqueIndexInfo>()).Where(i => SameTable(i, row) && IsAtRisk(i, row.SoftDeleteColumn)))
                    report.IndexesAtRisk.Add(new KeyValuePair<AuditReportRow, UniqueIndexInfo>(row, index));
            }

            report.Summary = Summarize(report, dominant);
            return report;
        }

        /// <summary>A unique index keeps a deleted row's values unless it is filtered on the marker column.</summary>
        internal static bool IsAtRisk(UniqueIndexInfo index, string markerColumn)
        {
            // With the marker as a key column, a deleted row has a different key value, so a new record doesn't collide with it.
            if ((index.Columns ?? string.Empty).Split(',').Any(c => string.Equals(c.Trim(), markerColumn, StringComparison.OrdinalIgnoreCase))) return false;
            if (string.IsNullOrWhiteSpace(index.Filter)) return true;

            // The column as a whole word: a filter on [DeletedBy] is not a filter on [Deleted].
            return !Regex.IsMatch(index.Filter, @"(?<![A-Za-z0-9_])\[?" + Regex.Escape(markerColumn) + @"\]?(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);
        }

        private static AuditReportRow BuildRow(Table table, AuditColumnsConfig config, Dictionary<AuditRoleName, DominantColumn> dominant)
        {
            var row = new AuditReportRow { Schema = table.Schema, Table = table.Name };
            var tableConfig = AuditColumnPlanner.FindTableConfig(config, table);

            if (!tableConfig.Audit)
            {
                row.Status = "opted out";
                row.Notes.Add("[NoAudit]: the config sets \"Audit\": false");
                return row;
            }

            var found = 0;
            var stamps = 0;
            foreach (var role in Roles)
            {
                if (role == AuditRoleName.Deleted && !tableConfig.SoftDelete)
                {
                    row.Roles[role] = "(hard delete)";
                    row.Notes.Add("[HardDelete]: the config sets \"SoftDelete\": false");
                    continue;
                }

                var explicitColumn = ExplicitColumn(tableConfig, role);
                var resolution = AuditColumnPlanner.Resolve(role, table.Columns, AuditMigrationBuilder.AliasesFor(role.ToString(), config), explicitColumn);

                if (resolution.Problem != null)
                {
                    row.HasProblem = true;
                    row.Roles[role] = "PROBLEM: " + resolution.Problem;
                    row.Problems.Add(string.Format("{0}: {1}", role, resolution.Problem));
                    row.Notes.Add(string.Format("{0}: {1}", role, resolution.Problem));
                    continue;
                }

                if (resolution.Column == null)
                {
                    row.Roles[role] = "-";
                    continue;
                }

                found++;
                if (role != AuditRoleName.Deleted) stamps++;
                row.Roles[role] = Describe(resolution.Column);
                var common = dominant[role];
                // Only a type the library accepts for the role is compared: a bit marker is valid, but it is never the "most common" timestamp.
                if (common.Tables > 0 && !string.IsNullOrEmpty(resolution.Column.SqlType) && AuditMigrationBuilder.IsAcceptable(role.ToString(), resolution.Column.SqlType)
                    && !string.Equals(resolution.Column.SqlType, common.SqlType, StringComparison.OrdinalIgnoreCase))
                {
                    row.Notes.Add(string.Format("{0} is {1}; most tables use {2} {3}", role, resolution.Column.SqlType, common.Name, common.SqlType));
                }

                if (role == AuditRoleName.Deleted)
                {
                    row.IsSoftDeleteCandidate = true;
                    row.SoftDeleteColumn = resolution.Column.Name;
                }
            }

            // "full" is the four stamp roles; the soft-delete marker is a separate choice and doesn't decide it
            row.Status = row.HasProblem ? "PROBLEM" : found == 0 ? "none" : stamps == Roles.Length - 1 ? "full" : "partial";
            return row;
        }

        private static string ExplicitColumn(AuditTableConfig config, AuditRoleName role)
        {
            switch (role)
            {
                case AuditRoleName.Created: return config.Created;
                case AuditRoleName.Modified: return config.Modified;
                case AuditRoleName.CreatedBy: return config.CreatedBy;
                case AuditRoleName.ModifiedBy: return config.ModifiedBy;
                default: return config.Deleted;
            }
        }

        private static string Describe(Column column)
        {
            var type = string.IsNullOrEmpty(column.SqlType) ? column.PropertyType : column.SqlType;
            return string.Format("{0} {1} {2}", column.Name, type, column.IsNullable ? "NULL" : "NOT NULL");
        }

        private static List<string> Summarize(AuditReport report, Dictionary<AuditRoleName, DominantColumn> dominant)
        {
            var lines = new List<string>();
            var audited = report.Rows.Where(r => r.Status != "opted out").ToList();
            lines.Add(string.Format("Tables: {0} ({1} opted out)", report.Rows.Count, report.Rows.Count - audited.Count));
            lines.Add(string.Format("No audit columns at all: {0}", audited.Count(r => r.Status == "none")));
            lines.Add(string.Format("All four stamp roles present (Created, Modified, CreatedBy, ModifiedBy): {0}; some roles: {1}", audited.Count(r => r.Status == "full"), audited.Count(r => r.Status == "partial")));
            lines.Add(string.Format("Problems that stop the library at startup: {0}", audited.Count(r => r.HasProblem)));
            foreach (var role in Roles)
            {
                var present = audited.Count(r => r.Roles.ContainsKey(role) && r.Roles[role] != "-" && !r.Roles[role].StartsWith("PROBLEM", StringComparison.Ordinal) && r.Roles[role] != "(hard delete)");
                var common = dominant[role];
                lines.Add(string.Format("{0}: {1} tables; most common {2}", role, present,
                    common.Tables > 0 ? string.Format("{0} {1} ({2} tables)", common.Name, common.SqlType, common.Tables) : "(none yet)"));
            }

            lines.Add(string.Format("Soft-delete candidates: {0}; unique indexes on them that keep a deleted row's values: {1}", report.Rows.Count(r => r.IsSoftDeleteCandidate), report.IndexesAtRisk.Count));
            return lines;
        }

        private static bool SameTable(UniqueIndexInfo index, AuditReportRow row)
        {
            return string.Equals(index.Schema, row.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(index.Table, row.Table, StringComparison.OrdinalIgnoreCase);
        }

        public static string ToMarkdown(AuditReport report)
        {
            var text = new StringBuilder();
            text.AppendLine("# Audit coverage report");
            text.AppendLine();
            text.AppendLine(string.Format("Database: `{0}`. Read-only: nothing was changed. Views are not included.", report.Database));
            text.AppendLine();
            text.AppendLine("## Summary");
            text.AppendLine();
            foreach (var line in report.Summary) text.AppendLine("- " + line);

            var problems = report.Rows.Where(r => r.HasProblem).ToList();
            text.AppendLine();
            text.AppendLine("## Problems that stop the library at startup");
            text.AppendLine();
            if (problems.Count == 0) text.AppendLine("None.");
            text.AppendLine("Created and Modified problems stop the library whenever auditing is enabled; CreatedBy and ModifiedBy only when a user provider is configured, and the soft-delete marker only when soft delete is enabled.");
            text.AppendLine();
            if (problems.Count > 0) text.AppendLine("Fix each one with an `AuditColumns.Tables` entry (name the right column, or `\"Audit\": false`), or the library throws for the table when auditing starts.");
            foreach (var row in problems)
            {
                foreach (var problem in row.Problems)
                    text.AppendLine(string.Format("- `{0}.{1}`: {2}", Cell(row.Schema), Cell(row.Table), Cell(problem)));
            }

            text.AppendLine();
            text.AppendLine("## Soft-delete candidates with unique indexes that keep a deleted row's values");
            text.AppendLine();
            text.AppendLine("A soft-deleted row still occupies these keys, so re-creating \"the same\" record fails with a duplicate-key error. A filtered unique index (`WHERE <marker> IS NULL`) avoids it.");
            text.AppendLine();
            if (report.IndexesAtRisk.Count == 0)
            {
                text.AppendLine("None.");
            }
            else
            {
                text.AppendLine("| Table | Index | Columns | Kind | Filter |");
                text.AppendLine("|---|---|---|---|---|");
                foreach (var pair in report.IndexesAtRisk)
                    text.AppendLine(string.Format("| {0}.{1} | {2} | {3} | {4} | {5} |", Cell(pair.Key.Schema), Cell(pair.Key.Table), Cell(pair.Value.Name), Cell(pair.Value.Columns),
                        pair.Value.IsConstraint ? "unique constraint" : "unique index", string.IsNullOrWhiteSpace(pair.Value.Filter) ? "none" : Cell(pair.Value.Filter)));
            }

            text.AppendLine();
            text.AppendLine("## Tables with no audit columns");
            text.AppendLine();
            var none = report.Rows.Where(r => r.Status == "none").ToList();
            text.AppendLine(none.Count == 0 ? "None." : string.Join(", ", none.Select(r => string.Format("`{0}.{1}`", r.Schema, r.Table))));

            text.AppendLine();
            text.AppendLine("## Every table");
            text.AppendLine();
            text.AppendLine("| Table | Status | Created | Modified | CreatedBy | ModifiedBy | Deleted | Notes |");
            text.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var row in report.Rows)
            {
                text.AppendLine(string.Format("| {0}.{1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} |", Cell(row.Schema), Cell(row.Table), row.Status,
                    RoleCell(row, AuditRoleName.Created), RoleCell(row, AuditRoleName.Modified), RoleCell(row, AuditRoleName.CreatedBy),
                    RoleCell(row, AuditRoleName.ModifiedBy), RoleCell(row, AuditRoleName.Deleted), Cell(string.Join("; ", row.Notes))));
            }

            return text.ToString();
        }

        public static string ToCsv(AuditReport report)
        {
            var text = new StringBuilder();
            text.AppendLine("Schema,Table,Status,Created,Modified,CreatedBy,ModifiedBy,Deleted,SoftDeleteIndexesAtRisk,Notes");
            foreach (var row in report.Rows)
            {
                var atRisk = report.IndexesAtRisk.Where(p => ReferenceEquals(p.Key, row)).Select(p => p.Value.Name);
                text.AppendLine(string.Join(",", new[]
                {
                    Csv(row.Schema), Csv(row.Table), Csv(row.Status),
                    Csv(RoleValue(row, AuditRoleName.Created)), Csv(RoleValue(row, AuditRoleName.Modified)), Csv(RoleValue(row, AuditRoleName.CreatedBy)),
                    Csv(RoleValue(row, AuditRoleName.ModifiedBy)), Csv(RoleValue(row, AuditRoleName.Deleted)),
                    Csv(string.Join("; ", atRisk)), Csv(string.Join("; ", row.Notes))
                }));
            }

            return text.ToString();
        }

        private static string RoleValue(AuditReportRow row, AuditRoleName role)
        {
            string value;
            return row.Roles.TryGetValue(role, out value) ? value : string.Empty;
        }

        private static string RoleCell(AuditReportRow row, AuditRoleName role)
        {
            return Cell(RoleValue(row, role));
        }

        // A pipe would end the Markdown cell; line breaks would end the row.
        private static string Cell(string value)
        {
            return (value ?? string.Empty).Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
        }

        private static string Csv(string value)
        {
            value = value ?? string.Empty;
            return value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }
    }

    /// <summary>Reads the schema and the unique indexes, builds the report, and hands back both renderings. SQL Server only.</summary>
    internal static class AuditReportRunner
    {
        // FOR XML PATH, not STRING_AGG: it works on every SQL Server version this generator may meet.
        private const string UniqueIndexSql = @"
            SELECT s.name AS SchemaName, t.name AS TableName, i.name AS IndexName, i.is_unique_constraint AS IsConstraint, i.filter_definition AS FilterDefinition,
                   STUFF((SELECT ', ' + c.name
                          FROM sys.index_columns ic
                          JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                          ORDER BY ic.key_ordinal
                          FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 2, '') AS KeyColumns
            FROM sys.indexes i
            JOIN sys.tables t ON t.object_id = i.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE i.is_unique = 1 AND i.is_primary_key = 0 AND i.is_disabled = 0 AND i.type > 0
            ORDER BY s.name, t.name, i.name";

        public static void Run(GenerateCommand command, out string markdown, out string csv)
        {
            if (!string.Equals(command.ProviderName, "SqlServer", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("--auditReport supports SqlServer only.");
            if (string.IsNullOrWhiteSpace(command.ConnectionString))
                throw new InvalidOperationException("A connection string is required (--connectionString or --config).");

            var factory = DbProviderFactories.GetFactory(command.ProviderName);
            using (var connection = factory.CreateConnection())
            {
                connection.ConnectionString = command.ConnectionString;
                connection.Open();
                var schema = new SchemaReaders.SqlServerSchemaReader().ReadSchema(connection, factory);

                // the config's table and column Ignore entries, so the report covers what generation would
                Generator.ApplyTableConfigurations(new GenerateContext { Command = command }, schema);

                // the same filters the entity generation applies, so the report covers the tables that would be generated
                for (var i = schema.Count - 1; i >= 0; i--)
                {
                    if (schema[i].IsView
                        || (command.SchemaName != null && string.Compare(schema[i].Schema, command.SchemaName, StringComparison.OrdinalIgnoreCase) != 0)
                        || Helpers.StartsWithAny(schema[i].ClassName, command.ExcludePrefix))
                        schema.RemoveAt(i);
                }

                var report = AuditReportBuilder.Build(schema, command.AuditColumns, ReadUniqueIndexes(connection, factory), Helpers.DescribeDatabase(command.ConnectionString));
                markdown = AuditReportBuilder.ToMarkdown(report);
                csv = AuditReportBuilder.ToCsv(report);
            }
        }

        private static List<UniqueIndexInfo> ReadUniqueIndexes(DbConnection connection, DbProviderFactory factory)
        {
            var indexes = new List<UniqueIndexInfo>();
            using (var command = factory.CreateCommand())
            {
                command.Connection = connection;
                command.CommandText = UniqueIndexSql;
                using (var reader = command.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        indexes.Add(new UniqueIndexInfo
                        {
                            Schema = reader["SchemaName"].ToString(),
                            Table = reader["TableName"].ToString(),
                            Name = reader["IndexName"].ToString(),
                            IsConstraint = Convert.ToBoolean(reader["IsConstraint"], CultureInfo.InvariantCulture),
                            Filter = reader["FilterDefinition"] == DBNull.Value ? null : reader["FilterDefinition"].ToString(),
                            Columns = reader["KeyColumns"] == DBNull.Value ? string.Empty : reader["KeyColumns"].ToString()
                        });
                    }
                }
            }

            return indexes;
        }
    }
}
