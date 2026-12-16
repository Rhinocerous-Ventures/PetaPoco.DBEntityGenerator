namespace PetaPoco.DBEntityGenerator
{
    using CommandLine;
    using MySql.Data.MySqlClient;
    using Newtonsoft.Json;
    using Npgsql;
    using Oracle.ManagedDataAccess.Client;
    using PetaPoco.DBEntityGenerator.Outputs;
    using System;
    using System.Collections.Generic;
    using System.Data.Common;
    using Microsoft.Data.SqlClient;
    using System.IO;

    static class Program
    {
        static void Main(string[] args)
        {
            DbProviderFactories.RegisterFactory("Npgsql", NpgsqlFactory.Instance);
            DbProviderFactories.RegisterFactory("SqlServer", SqlClientFactory.Instance);
            DbProviderFactories.RegisterFactory("MySql", MySqlClientFactory.Instance);
            DbProviderFactories.RegisterFactory("Oracle", OracleClientFactory.Instance);

            Parser.Default.ParseArguments<ProgramOptions>(args)
                .WithParsed<ProgramOptions>(opts => RunWithOptions(opts));
        }

        private static IOutput CreateOutput(ProgramOptions opts)
        {
            return string.Equals("file", opts.Output, StringComparison.InvariantCultureIgnoreCase)
                ? (IOutput)new FileOutput(opts.OutputFile)
                : new ConsoleOutput();
        }

        // The script is built in memory and written only when it succeeded: opening the output file first would leave an empty
        // (or wipe an existing) script at the path DbUp is about to pick up.
        internal static void RunAuditMigration(ProgramOptions opts, GenerateCommand command)
        {
            var script = new ListOutput();
            try
            {
                AuditMigrationRunner.Run(command, new AuditMigrationRequest
                {
                    Tables = SplitList(opts.Tables),
                    Roles = SplitList(opts.Roles)
                }, script);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is DbException)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                Environment.ExitCode = 1;
                return;
            }

            using (var output = CreateOutput(opts))
            {
                foreach (var line in script.Lines) output.WriteLine(line);
            }
        }

        // Built in memory first, like the migration: a failed run must not leave a half-written or empty report behind.
        // With -o file the Markdown goes to the output file name with .md and the CSV beside it with .csv; on the console only the Markdown is shown.
        internal static void RunAuditReport(ProgramOptions opts, GenerateCommand command)
        {
            string markdown;
            string csv;
            try
            {
                AuditReportRunner.Run(command, out markdown, out csv);
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException || ex is DbException)
            {
                Console.Error.WriteLine("error: " + ex.Message);
                Environment.ExitCode = 1;
                return;
            }

            if (string.Equals("file", opts.Output, StringComparison.InvariantCultureIgnoreCase))
            {
                try
                {
                    File.WriteAllText(Path.ChangeExtension(opts.OutputFile, ".md"), markdown);
                    File.WriteAllText(Path.ChangeExtension(opts.OutputFile, ".csv"), csv);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Console.Error.WriteLine("error: could not write the report: " + ex.Message);
                    Environment.ExitCode = 1;
                }

                return;
            }

            Console.Write(markdown);
        }

        private static string[] SplitList(string value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? new string[0]
                : value.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
        }

        /// <summary>
        /// The generation settings: the config file when one is given, else the command-line options. With a config file, a non-empty
        /// --connectionString / --providerName still wins, so the connection string can come from an environment variable and the
        /// committed file doesn't have to hold one.
        /// </summary>
        internal static GenerateCommand BuildCommand(ProgramOptions opts)
        {
            GenerateCommand generateCommand;
            if (!string.IsNullOrWhiteSpace(opts.ConfigFile))
            {
                string configFileContent;
                using (var fs = new FileStream(opts.ConfigFile, FileMode.Open))
                {
                    using (var sr = new StreamReader(fs))
                    {
                        configFileContent = sr.ReadToEnd();
                    }
                }

                generateCommand = JsonConvert.DeserializeObject<GenerateCommand>(configFileContent);
                if (!string.IsNullOrWhiteSpace(opts.ConnectionString)) generateCommand.ConnectionString = opts.ConnectionString;
                if (!string.IsNullOrWhiteSpace(opts.ProviderName)) generateCommand.ProviderName = opts.ProviderName;
            }
            else
            {
                generateCommand = new GenerateCommand
                {
                    ConnectionString = opts.ConnectionString,
                    ProviderName = opts.ProviderName,
                    ExplicitColumns = opts.ExplicitColumns,
                    TrackModifiedColumns = opts.TrackModifiedColumns,
                    Nullable = opts.Nullable,
                    Namespace = opts.Namespace,
                    IgnoreColumns = opts.IgnoreColumns,
                    DefaultsFromConstraints = opts.DefaultsFromConstraints,
                    Validation = opts.Validation,
                    ValidationOutputFile = opts.ValidationOutputFile,
                    ValidationNamespace = opts.ValidationNamespace,
                    ExplicitWiring = opts.ExplicitWiring,
                    RowVersionConcurrency = opts.RowVersionConcurrency,
                    ValidationRegistrationName = opts.ValidationRegistrationName
                };
            }

            return generateCommand;
        }

        /// <summary>Domain.cs gives Domain.Validation.cs beside it. On the console there is no file, and the rules follow the domain text.</summary>
        internal static void DefaultValidationFile(ProgramOptions opts, GenerateCommand command)
        {
            if (!command.Validation || !string.IsNullOrWhiteSpace(command.ValidationOutputFile)) return;
            if (!string.Equals("file", opts.Output, StringComparison.InvariantCultureIgnoreCase)) return;

            command.ValidationOutputFile = Path.ChangeExtension(opts.OutputFile, ".Validation.cs");
        }

        private static void RunWithOptions(ProgramOptions opts)
        {
            var generateCommand = BuildCommand(opts);

            if (opts.AuditMigration && opts.AuditReport)
            {
                Console.Error.WriteLine("error: --auditMigration and --auditReport are separate runs; pick one.");
                Environment.ExitCode = 1;
                return;
            }

            if (opts.AuditMigration)
            {
                RunAuditMigration(opts, generateCommand);
                return;
            }

            if (opts.AuditReport)
            {
                RunAuditReport(opts, generateCommand);
                return;
            }

            DefaultValidationFile(opts, generateCommand);

            using (var output = CreateOutput(opts))
            {
                var generator = new Generator(output);
                generator.Generate(generateCommand);
                if (generator.Failed) Environment.ExitCode = 1;
            }
        }
    }
}
