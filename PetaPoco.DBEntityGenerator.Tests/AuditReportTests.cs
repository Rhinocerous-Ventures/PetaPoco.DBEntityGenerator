using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class AuditReportTests
    {
        private static Column Col(string name, string sqlType, string propertyType = "DateTime", bool nullable = false, bool pk = false) =>
            new() { Name = name, PropertyName = name, PropertyType = propertyType, SqlType = sqlType, IsNullable = nullable, IsPK = pk };

        private static Table Tbl(string name, params Column[] columns) =>
            new() { Name = name, Schema = "dbo", ClassName = name, Columns = [Col("Id", "int", "int", pk: true), .. columns] };

        private static Tables Schema() =>
        [
            Tbl("Client", Col("Created", "datetime"), Col("Modified", "datetime", nullable: true), Col("CreatedBy", "int", "int"), Col("ModifiedBy", "int", "int", true), Col("Deleted", "datetime", nullable: true)),
            Tbl("Invoice", Col("Created", "datetime"), Col("Modified", "datetime", nullable: true), Col("CreatedBy", "int", "int")),
            Tbl("Widget", Col("Name", "nvarchar(50)", "string")),
            Tbl("Report", Col("Modified", "datetime"), Col("Updated", "datetime"), Col("Created", "datetime")),
            Tbl("Note", Col("Created", "nvarchar(10)", "string"), Col("CreatedBy", "uniqueidentifier", "Guid")),
            Tbl("Flag", Col("IsDeleted", "bit", "bool", nullable: true)),
        ];

        private static AuditReport Build(Tables? schema = null, AuditColumnsConfig? config = null, params UniqueIndexInfo[] indexes) =>
            AuditReportBuilder.Build(schema ?? Schema(), config, indexes, "DEV.ICMD");

        private static AuditReportRow Row(AuditReport report, string table) => report.Rows.Single(r => r.Table == table);

        [TestMethod]
        public void EachTableIsClassified()
        {
            var report = Build();

            Assert.AreEqual("full", Row(report, "Client").Status);
            Assert.AreEqual("partial", Row(report, "Invoice").Status);
            Assert.AreEqual("none", Row(report, "Widget").Status);
            Assert.AreEqual("PROBLEM", Row(report, "Report").Status);
            Assert.AreEqual("PROBLEM", Row(report, "Note").Status);
        }

        [TestMethod]
        public void TheRoleCellsShowTheColumnItsTypeAndNullability()
        {
            var client = Row(Build(), "Client");

            Assert.AreEqual("Created datetime NOT NULL", client.Roles[AuditRoleName.Created]);
            Assert.AreEqual("Modified datetime NULL", client.Roles[AuditRoleName.Modified]);
            Assert.AreEqual("-", Row(Build(), "Widget").Roles[AuditRoleName.Created]);
        }

        [TestMethod]
        public void AmbiguousAndWronglyTypedColumns_AreProblems_WithTheLibrarysRules()
        {
            var report = Build();

            StringAssert.Contains(Row(report, "Report").Problems.Single(), "Modified: more than one candidate (Modified, Updated)");
            Assert.IsTrue(Row(report, "Note").Problems.Any(p => p.StartsWith("Created: ", StringComparison.Ordinal) && p.Contains("timestamp")));
            Assert.IsTrue(Row(report, "Note").Problems.Count == 1, "a Guid CreatedBy is fine");
            Assert.AreEqual(3, report.Rows.Count(r => r.HasProblem), "Report, Note and Flag (nullable bool marker)");
        }

        [TestMethod]
        public void ANullableBoolSoftDeleteMarker_IsAProblem()
        {
            var flag = Row(Build(config: new AuditColumnsConfig()), "Flag");

            Assert.IsTrue(flag.HasProblem);
            StringAssert.Contains(flag.Problems.Single(), "Deleted");
            StringAssert.Contains(flag.Problems.Single(), "nullable bool");
        }

        [TestMethod]
        public void AColumnThatDiffersFromTheDominantType_IsNoted()
        {
            var note = Row(Build(), "Note");

            Assert.IsTrue(note.Notes.Any(n => n.StartsWith("CreatedBy is uniqueidentifier; most tables use CreatedBy int", StringComparison.Ordinal)));
        }

        [TestMethod]
        public void TheConfigIsHonoured_OptedOutTablesAndOverrides()
        {
            var config = new AuditColumnsConfig();
            config.Tables["Widget"] = new AuditTableConfig { Audit = false };
            config.Tables["Report"] = new AuditTableConfig { Modified = "Updated" };
            config.Tables["Client"] = new AuditTableConfig { SoftDelete = false };

            var report = Build(config: config);

            Assert.AreEqual("opted out", Row(report, "Widget").Status);
            Assert.AreEqual("full", Row(report, "Client").Status, "the hard-delete table is complete without the marker");
            Assert.AreEqual("(hard delete)", Row(report, "Client").Roles[AuditRoleName.Deleted]);
            Assert.IsFalse(Row(report, "Report").HasProblem, "naming the right column resolves the ambiguity");
            Assert.IsFalse(Row(report, "Client").IsSoftDeleteCandidate);
        }

        [TestMethod]
        public void FullMeansTheFourStampRoles_TheSoftDeleteMarkerIsASeparateChoice()
        {
            var schema = new Tables { Tbl("Stamped", Col("Created", "datetime"), Col("Modified", "datetime", nullable: true), Col("CreatedBy", "int", "int"), Col("ModifiedBy", "int", "int", true)) };

            var report = Build(schema);

            Assert.AreEqual("full", Row(report, "Stamped").Status);
            StringAssert.Contains(string.Join("\n", report.Summary), "All four stamp roles present (Created, Modified, CreatedBy, ModifiedBy): 1");
        }

        [TestMethod]
        public void ATableTheConfigIgnores_IsNotReported()
        {
            var schema = Schema();
            Row(Build(schema), "Widget");
            schema.Single(t => t.Name == "Widget").Ignore = true;

            Assert.IsFalse(Build(schema).Rows.Any(r => r.Table == "Widget"));
        }

        [TestMethod]
        public void ABitMarker_IsNotNotedAsDifferingFromTheMostCommonTimestamp()
        {
            var schema = new Tables
            {
                Tbl("A", Col("Deleted", "datetime", nullable: true)), Tbl("B", Col("Deleted", "datetime", nullable: true)),
                Tbl("Flag", Col("IsDeleted", "bit", "bool"))
            };

            Assert.AreEqual(0, Row(Build(schema), "Flag").Notes.Count);
        }

        [TestMethod]
        public void AnEmptyAliasListInTheConfig_IsAnArgumentError_NotACrash()
        {
            var config = new AuditColumnsConfig { Created = [] };

            Assert.ThrowsExactly<ArgumentException>(() => Build(Schema(), config));
        }

        [TestMethod]
        public void ViewsAreLeftOut()
        {
            var schema = Schema();
            var view = Tbl("ClientView", Col("Created", "datetime"));
            view.IsView = true;
            schema.Add(view);

            Assert.IsFalse(Build(schema).Rows.Any(r => r.Table == "ClientView"));
        }

        #region unique indexes

        private static UniqueIndexInfo Index(string table, string name, string? filter = null, bool constraint = false) =>
            new() { Schema = "dbo", Table = table, Name = name, Columns = "Code", Filter = filter, IsConstraint = constraint };

        [TestMethod]
        public void AUniqueIndexOnASoftDeleteTable_IsListed_UnlessItIsFilteredOnTheMarker()
        {
            var report = Build(null, null,
                Index("Client", "UQ_Client_Code", constraint: true),
                Index("Client", "IX_Client_Code_Active", "([Deleted] IS NULL)"),
                Index("Client", "IX_Client_Other", "([Code] IS NOT NULL)"),
                Index("Widget", "UQ_Widget_Name"));

            var listed = report.IndexesAtRisk.Select(p => p.Value.Name).ToList();

            CollectionAssert.AreEquivalent(new[] { "UQ_Client_Code", "IX_Client_Other" }, listed);
            Assert.IsFalse(listed.Contains("UQ_Widget_Name"), "Widget has no soft-delete marker, so nothing is kept after a delete");
        }

        [TestMethod]
        public void TheIndexFilterMatch_IgnoresCaseAndBrackets()
        {
            Assert.IsFalse(AuditReportBuilder.IsAtRisk(Index("T", "i", "([deleted] IS NULL)"), "Deleted"));
            Assert.IsTrue(AuditReportBuilder.IsAtRisk(Index("T", "i"), "Deleted"));
        }

        [TestMethod]
        public void AUniqueIndexFilteredOnADifferentColumnWithASimilarName_StillKeepsDeletedValues()
        {
            Assert.IsTrue(AuditReportBuilder.IsAtRisk(Index("T", "i", "([DeletedBy] IS NULL)"), "Deleted"));
            Assert.IsFalse(AuditReportBuilder.IsAtRisk(Index("T", "i", "([Deleted] IS NULL AND [x] = 1)"), "Deleted"));
        }

        [TestMethod]
        public void AUniqueIndexWithTheMarkerAsAKeyColumn_DoesNotBlockRecreatingARecord()
        {
            var index = Index("T", "i");
            index.Columns = "Code, Deleted";

            Assert.IsFalse(AuditReportBuilder.IsAtRisk(index, "Deleted"));
        }

        #endregion

        #region rendering

        [TestMethod]
        public void TheSummaryCountsEverything()
        {
            var summary = string.Join("\n", Build().Summary);

            StringAssert.Contains(summary, "Tables: 6 (0 opted out)");
            StringAssert.Contains(summary, "No audit columns at all: 1");
            StringAssert.Contains(summary, "Problems that stop the library at startup: 3");
            StringAssert.Contains(summary, "Created: 3 tables; most common Created datetime (");
        }

        [TestMethod]
        public void TheMarkdown_HasEachSection_AndNoCredentials()
        {
            var markdown = AuditReportBuilder.ToMarkdown(Build(null, null, Index("Client", "UQ_Client_Code")));

            foreach (var heading in new[] { "# Audit coverage report", "## Summary", "## Problems that stop the library at startup",
                "## Soft-delete candidates with unique indexes", "## Tables with no audit columns", "## Every table" })
            {
                StringAssert.Contains(markdown, heading);
            }

            StringAssert.Contains(markdown, "Database: `DEV.ICMD`");
            StringAssert.Contains(markdown, "only when a user provider is configured");
            StringAssert.Contains(markdown, "| dbo.Client | full |");
            StringAssert.Contains(markdown, "| dbo.Client | UQ_Client_Code | Code | unique index | none |");
            StringAssert.Contains(markdown, "`dbo.Widget`");
        }

        [TestMethod]
        public void ThePipeInACell_DoesNotBreakTheMarkdownRow()
        {
            var config = new AuditColumnsConfig();
            var report = Build(null, config, Index("Client", "UQ_A|B"));

            StringAssert.Contains(AuditReportBuilder.ToMarkdown(report), "UQ_A\\|B");
        }

        [TestMethod]
        public void TheCsv_HasOneRowPerTable_AndQuotesWhatNeedsIt()
        {
            var report = Build(null, null, Index("Client", "UQ_Client_Code"));

            var lines = AuditReportBuilder.ToCsv(report).TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();

            Assert.AreEqual(report.Rows.Count + 1, lines.Count);
            Assert.AreEqual("Schema,Table,Status,Created,Modified,CreatedBy,ModifiedBy,Deleted,SoftDeleteIndexesAtRisk,Notes", lines[0]);
            StringAssert.StartsWith(lines.Single(l => l.StartsWith("dbo,Client,", StringComparison.Ordinal)), "dbo,Client,full,Created datetime NOT NULL,Modified datetime NULL,");
            StringAssert.Contains(lines.Single(l => l.StartsWith("dbo,Client,", StringComparison.Ordinal)), ",UQ_Client_Code,");
            StringAssert.Contains(lines.Single(l => l.StartsWith("dbo,Report,", StringComparison.Ordinal)), "\"PROBLEM: more than one candidate (Modified, Updated)\"");
        }

        [TestMethod]
        public void TheReportIsDeterministic()
        {
            Assert.AreEqual(AuditReportBuilder.ToMarkdown(Build()), AuditReportBuilder.ToMarkdown(Build()));
            Assert.AreEqual(AuditReportBuilder.ToCsv(Build()), AuditReportBuilder.ToCsv(Build()));
        }

        #endregion

        #region cli

        [TestMethod]
        public void AFailedRun_WritesNoFiles_AndSetsTheExitCode()
        {
            var path = Path.Combine(Path.GetTempPath(), "audit-report-" + Guid.NewGuid().ToString("N") + ".md");
            var original = Environment.ExitCode;
            try
            {
                Program.RunAuditReport(
                    new ProgramOptions { AuditReport = true, Output = "file", OutputFile = path },
                    new GenerateCommand { ProviderName = "Npgsql", ConnectionString = "x" });

                Assert.IsFalse(File.Exists(path));
                Assert.IsFalse(File.Exists(Path.ChangeExtension(path, ".csv")));
                Assert.AreEqual(1, Environment.ExitCode);
            }
            finally
            {
                Environment.ExitCode = original;
            }
        }

        #endregion
    }
}
