using CommandLine;

namespace PetaPoco.DBEntityGenerator
{
    public class ProgramOptions
    {
        [Option("config", HelpText = "Config file path")]
        public string ConfigFile { get; set; }

        [Option('p', "providerName", HelpText = "Database provider name, supported arguments are Npgsql, SqlServer, MySql and Oracle")]
        public string ProviderName { get; set; }

        [Option('c', "connectionString", HelpText = "Connection string to the database")]
        public string ConnectionString { get; set; }

        [Option("namespace", Default = "Entities", HelpText = "Namespace of generated classes")]
        public string Namespace { get; set; }

        [Option("explicitColumns", Default = true, HelpText = "Explicit columns")]
        public bool ExplicitColumns { get; set; }

        [Option("trackModifiedColumns", Default = true, HelpText = "Track modified columns")]
        public bool TrackModifiedColumns { get; set; }

        [Option("nullable", Default = false, HelpText = "C# nullable enabled or not")]
        public bool Nullable { get; set; }

        [Option('o', "output", Default = "console", HelpText = "Output, valid options are console, file")]
        public string Output { get; set; }

        [Option("outputFile", Default = "Database.cs", HelpText = "Output file name")]
        public string OutputFile { get; set; }

        [Option("defaultsFromConstraints", Default = false, HelpText = "Write ApplyDefaults() on entities for columns with default constraints (constants and UTC time functions); needs trackModifiedColumns (SQL Server only)")]
        public bool DefaultsFromConstraints { get; set; }

        [Option("validation", Default = false, HelpText = "Also write validation rules (XxxSchemaRules for Rhino.Lib.Core) from column lengths, nullability and check constraints into a second file (SQL Server only)")]
        public bool Validation { get; set; }

        [Option("validationOutputFile", HelpText = "With --validation: the rules file (default: the output file with .Validation.cs, e.g. Domain.Validation.cs)")]
        public string ValidationOutputFile { get; set; }

        [Option("validationNamespace", HelpText = "With --validation: namespace of the rules classes (default: --namespace)")]
        public string ValidationNamespace { get; set; }

        [Option("explicitWiring", Default = false, HelpText = "Wire entities and rules to Rhino.Lib.Core 11.4.0+ by type: Record<T> implements ICoreTrackedEntity, ApplyDefaults() ICoreEntityDefaults, and the rules file gets Add{Name}SchemaRules() for CoreValidationBuilder")]
        public bool ExplicitWiring { get; set; }

        [Option("rowVersionConcurrency", Default = false, HelpText = "Optimistic concurrency on rowversion columns (Rhino.Lib.Core 11.4.0+): they get [CoreRowVersion], so a PUT or PATCH with a stale version is a 409")]
        public bool RowVersionConcurrency { get; set; }

        [Option("validationRegistrationName", HelpText = "With --explicitWiring: the {Name} in Add{Name}SchemaRules() (default: Domain)")]
        public string ValidationRegistrationName { get; set; }

        [Option("ignoreColumns", Default = "", HelpText = "Comma-separated columns to leave out (declared on a custom base class instead); matched exactly, case-insensitively")]
        public string IgnoreColumns { get; set; } 

        [Option("auditMigration", Default = false, HelpText = "Write an idempotent DbUp script that adds the missing audit columns to --tables, instead of entities (SQL Server only)")]
        public bool AuditMigration { get; set; }

        [Option("auditReport", Default = false, HelpText = "Write a read-only audit coverage report (Markdown, plus a CSV beside it with -o file) instead of entities: which audit columns each table has, problems, tables with none, unique indexes on soft-delete tables (SQL Server only)")]
        public bool AuditReport { get; set; }

        [Option("tables", HelpText = "With --auditMigration: comma-separated tables to add audit columns to (table or schema.table)")]
        public string Tables { get; set; }

        [Option("roles", HelpText = "With --auditMigration: comma-separated roles to add, from Created,Modified,CreatedBy,ModifiedBy,Deleted (default: the first four)")]
        public string Roles { get; set; }
    }
}
