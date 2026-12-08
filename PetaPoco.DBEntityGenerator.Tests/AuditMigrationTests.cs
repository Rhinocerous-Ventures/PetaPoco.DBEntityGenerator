using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class AuditMigrationTests
    {
        private static Column Col(string name, string sqlType, bool pk = false) =>
            new() { Name = name, PropertyName = name, PropertyType = "x", SqlType = sqlType, IsPK = pk };

        private static Table Tbl(string name, params Column[] columns) =>
            new() { Name = name, Schema = "dbo", ClassName = name, Columns = [Col("Id", "int", pk: true), .. columns] };

        /// <summary>A small legacy database: most tables use Created/Modified as datetime and CreatedBy as int.</summary>
        private static Tables Schema() =>
        [
            Tbl("Client", Col("Created", "datetime"), Col("Modified", "datetime"), Col("CreatedBy", "int"), Col("Deleted", "datetime")),
            Tbl("Invoice", Col("Created", "datetime"), Col("Modified", "datetime"), Col("CreatedBy", "int")),
            Tbl("Note", Col("Created", "datetime2(7)"), Col("Modified", "datetime")),
            Tbl("Widget", Col("Name", "nvarchar")),
            Tbl("Gadget", Col("CreatedDate", "datetime"), Col("Name", "nvarchar")),
        ];

        private static string Build(string[] tables, string[]? roles = null, IList<PreflightFinding>? findings = null, Tables? schema = null) =>
            AuditMigrationBuilder.Build(schema ?? Schema(), new AuditMigrationRequest { Tables = tables, Roles = roles }, null!, findings ?? []);

        [TestMethod]
        public void MissingColumns_GetAGuardedNullableAdd_WithTheDominantNameAndType()
        {
            var script = Build(["dbo.Widget"], ["Created", "Modified", "CreatedBy", "Deleted"]);

            StringAssert.Contains(script, "IF COL_LENGTH(N'[dbo].[Widget]', N'Created') IS NULL");
            StringAssert.Contains(script, "ALTER TABLE [dbo].[Widget] ADD [Created] datetime NULL;");
            StringAssert.Contains(script, "ALTER TABLE [dbo].[Widget] ADD [Modified] datetime NULL;");
            StringAssert.Contains(script, "ALTER TABLE [dbo].[Widget] ADD [CreatedBy] int NULL;");
            StringAssert.Contains(script, "ALTER TABLE [dbo].[Widget] ADD [Deleted] datetime NULL;");
        }

        [TestMethod]
        public void EveryAddIsGuarded_AndNothingIsRenamedOrDropped()
        {
            var script = Build(["Widget", "Gadget"], ["Created", "Modified", "CreatedBy", "ModifiedBy"]);

            var adds = script.Split('\n').Count(l => l.Contains("ALTER TABLE"));
            Assert.AreEqual(script.Split('\n').Count(l => l.StartsWith("IF COL_LENGTH")), adds);
            Assert.DoesNotContain("DROP", script);
            Assert.DoesNotContain("sp_rename", script);
            Assert.DoesNotContain("NOT NULL", script);
            Assert.DoesNotContain("UPDATE", script, "no backfill");
        }

        [TestMethod]
        public void ATableThatAlreadyHasTheRole_ByAnAlias_IsLeftAlone()
        {
            var script = Build(["Gadget"], ["Created", "Modified"]);

            StringAssert.Contains(script, "dbo.Gadget: Created already has CreatedDate");
            Assert.DoesNotContain("ADD [Created]", script);
            StringAssert.Contains(script, "ADD [Modified]");
        }

        [TestMethod]
        public void Dominant_PicksTheMostCommonNameAndType_AcrossTables()
        {
            var dominant = AuditMigrationBuilder.Dominant(Schema(), "Created", ["Created", "CreatedDate"]);

            Assert.AreEqual("Created", dominant.Name);
            Assert.AreEqual("datetime", dominant.SqlType);
            Assert.AreEqual(2, dominant.Tables, "Client and Invoice; Note is datetime2 and Gadget uses another name");
        }

        [TestMethod]
        public void Dominant_WithNoExistingColumn_FallsBackToTheDefaultType()
        {
            var dominant = AuditMigrationBuilder.Dominant([Tbl("A")], "ModifiedBy", ["ModifiedBy", "UpdatedBy"]);

            Assert.AreEqual("ModifiedBy", dominant.Name);
            Assert.AreEqual("int", dominant.SqlType);
            Assert.AreEqual(0, dominant.Tables);
        }

        [TestMethod]
        public void Dominant_IgnoresViews_AndUnsafeNames()
        {
            var view = Tbl("V", Col("Created", "datetime2(3)"), Col("Created", "datetime2(3)"));
            view.IsView = true;
            var odd = Tbl("Odd", Col("Cre]ated", "datetime"));

            var dominant = AuditMigrationBuilder.Dominant([view, odd, Tbl("B", Col("Created", "datetime"))], "Created", ["Created", "Cre]ated"]);

            Assert.AreEqual("datetime", dominant.SqlType);
            Assert.AreEqual("Created", dominant.Name);
        }

        [TestMethod]
        public void DefaultRoles_ExcludeSoftDelete_AndUnknownRolesAreRejected()
        {
            CollectionAssert.AreEqual(new[] { "Created", "Modified", "CreatedBy", "ModifiedBy" }, AuditMigrationBuilder.ParseRoles(null));
            CollectionAssert.AreEqual(new[] { "Deleted", "Created" }, AuditMigrationBuilder.ParseRoles(["deleted", "CREATED", "Deleted"]));
            var ex = Assert.ThrowsExactly<ArgumentException>(() => AuditMigrationBuilder.ParseRoles(["Created", "Archived"]));
            StringAssert.Contains(ex.Message, "Archived");
        }

        [TestMethod]
        public void UnknownTables_ViewsAndAmbiguousNames_AreReportedAndSkipped()
        {
            var schema = Schema();
            schema.Add(new Table { Name = "Widget", Schema = "wms", ClassName = "Widget2", Columns = [Col("Id", "int", pk: true)] });
            var view = Tbl("ClientView");
            view.IsView = true;
            schema.Add(view);

            var script = Build(["Nope", "Widget", "ClientView", "dbo.Widget"], schema: schema);

            StringAssert.Contains(script, "WARNING: table 'Nope' was not found");
            StringAssert.Contains(script, "WARNING: 'Widget' matches more than one table (dbo.Widget, wms.Widget)");
            StringAssert.Contains(script, "WARNING: 'ClientView' is a view");
            StringAssert.Contains(script, "ALTER TABLE [dbo].[Widget]");
            Assert.DoesNotContain("[wms]", script);
        }

        [TestMethod]
        public void IdentifiersAreBracketed_AndQuotesEscaped()
        {
            var schema = new Tables { Tbl("We]ird") };
            schema[0].Name = "We]ird";

            var script = Build(["We]ird"], ["Created"], schema: schema);

            StringAssert.Contains(script, "ALTER TABLE [dbo].[We]]ird] ADD [Created]");
            StringAssert.Contains(script, "N'[dbo].[We]]ird]'");
        }

        [TestMethod]
        public void ThePreflightFindingsLeadTheScript_AndTheOutputIsDeterministic()
        {
            var findings = new List<PreflightFinding>
            {
                new() { Table = "dbo.Widget", Detail = "trigger TR_Widget is defined on it" },
                new() { Table = "dbo.Client", Detail = "dbo.usp_Load\n (SQL_STORED_PROCEDURE) inserts into it without a column list" },
            };

            var first = Build(["Widget"], findings: findings);
            var second = Build(["Widget"], findings: findings);

            Assert.AreEqual(first, second);
            StringAssert.Contains(first, "--   dbo.Client: dbo.usp_Load (SQL_STORED_PROCEDURE) inserts into it without a column list");
            Assert.IsTrue(first.IndexOf("PRE-FLIGHT") < first.IndexOf("ALTER TABLE"));
            StringAssert.Contains(Build(["Widget"]), "nothing found for the listed tables");
        }

        [TestMethod]
        public void AColumnTheConfigNamesForTheTable_CountsAsTheRole_SoNoSecondOneIsAdded()
        {
            var schema = new Tables { Tbl("Order", Col("ChangedOn", "datetime")), Tbl("Other") };
            var config = new AuditColumnsConfig();
            config.Tables["dbo.Order"] = new AuditTableConfig { Modified = "ChangedOn" };

            var script = AuditMigrationBuilder.Build(schema, new AuditMigrationRequest { Tables = ["Order"], Roles = ["Modified"] }, config, []);

            StringAssert.Contains(script, "dbo.Order: Modified already has ChangedOn");
            Assert.DoesNotContain("ADD [Modified]", script);
        }

        [TestMethod]
        public void AnEmptyAliasList_IsAnArgumentError_NotACrash()
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                AuditMigrationBuilder.Build(Schema(), new AuditMigrationRequest { Tables = ["Widget"], Roles = ["Created"] }, new AuditColumnsConfig { Created = [] }, []));
        }

        #region sql types and role rules (review findings)

        [TestMethod]
        [DataRow("nvarchar", 100, null, null, null, "nvarchar(100)")]
        [DataRow("varchar", -1, null, null, null, "varchar(max)")]
        [DataRow("nchar", 10, null, null, null, "nchar(10)")]
        [DataRow("varbinary", -1, null, null, null, "varbinary(max)")]
        [DataRow("decimal", null, null, 18, 2, "decimal(18,2)")]
        [DataRow("datetime2", null, 3, null, null, "datetime2(3)")]
        [DataRow("datetimeoffset", null, 7, null, null, "datetimeoffset(7)")]
        [DataRow("datetime", null, 3, null, null, "datetime")]
        [DataRow("int", null, null, 10, 0, "int")]
        [DataRow("uniqueidentifier", null, null, null, null, "uniqueidentifier")]
        [DataRow("nvarchar", null, null, null, null, "nvarchar")]
        public void TheReader_KeepsLengthsAndPrecisions_InTheSqlType(string dataType, int? maxLength, int? datePrecision, int? precision, int? scale, string expected)
        {
            static object Db(int? value) => value.HasValue ? value.Value : DBNull.Value;

            Assert.AreEqual(expected, SchemaReaders.SqlServerSchemaReader.BuildSqlType(dataType, Db(maxLength), Db(datePrecision), Db(precision), Db(scale)));
        }

        [TestMethod]
        public void AUserColumnLikeNvarchar100_IsAddedWithItsLength_NotAsNvarcharOfOne()
        {
            var schema = new Tables
            {
                Tbl("A", Col("CreatedBy", "nvarchar(100)")),
                Tbl("B", Col("CreatedBy", "nvarchar(100)")),
                Tbl("Widget", Col("Name", "nvarchar(50)")),
            };

            var script = Build(["Widget"], ["CreatedBy"], schema: schema);

            StringAssert.Contains(script, "ADD [CreatedBy] nvarchar(100) NULL;");
        }

        [TestMethod]
        public void SizedTypes_PassTheTypeSafetyCheck()
        {
            var schema = new Tables { Tbl("A", Col("CreatedBy", "nvarchar(max)")), Tbl("W") };

            StringAssert.Contains(Build(["W"], ["CreatedBy"], schema: schema), "ADD [CreatedBy] nvarchar(max) NULL;");
        }

        [TestMethod]
        public void ABitSoftDeleteMarker_IsNeverTheDominantType_ForTheDeletedRole()
        {
            // Most tables use IsDeleted bit NOT NULL. A new NULL bit would be a bool? the library rejects, so the script adds a timestamp.
            var schema = new Tables { Tbl("A", Col("IsDeleted", "bit")), Tbl("B", Col("IsDeleted", "bit")), Tbl("Widget", Col("Name", "nvarchar(50)")) };

            var script = Build(["Widget"], ["Deleted"], schema: schema);

            StringAssert.Contains(script, "ADD [Deleted] datetime2(3) NULL;");
            Assert.DoesNotContain("bit", script);
        }

        [TestMethod]
        [DataRow("Created", "datetime", true)]
        [DataRow("Created", "datetime2(7)", true)]
        [DataRow("Created", "date", false)]
        [DataRow("Created", "nvarchar(10)", false)]
        [DataRow("Modified", "datetimeoffset(3)", true)]
        [DataRow("Deleted", "bit", false)]
        [DataRow("Deleted", "datetime", true)]
        [DataRow("CreatedBy", "int", true)]
        [DataRow("CreatedBy", "uniqueidentifier", true)]
        [DataRow("ModifiedBy", "nvarchar(100)", true)]
        [DataRow("ModifiedBy", "datetime", false)]
        [DataRow("ModifiedBy", "decimal(18,0)", false)]
        public void IsAcceptable_FollowsTheLibrarysTypeRules(string role, string sqlType, bool expected) =>
            Assert.AreEqual(expected, AuditMigrationBuilder.IsAcceptable(role, sqlType));

        [TestMethod]
        public void ADominantTimestampOfTheWrongKind_FallsBackToTheDefault()
        {
            var schema = new Tables { Tbl("A", Col("Created", "date")), Tbl("B", Col("Created", "date")), Tbl("W") };

            StringAssert.Contains(Build(["W"], ["Created"], schema: schema), "ADD [Created] datetime2(3) NULL;");
        }

        [TestMethod]
        public void AnUnsafeFallbackAliasFromTheConfig_IsRejected()
        {
            var config = new AuditColumnsConfig { Created = ["Cre]ated"] };

            Assert.ThrowsExactly<ArgumentException>(() =>
                AuditMigrationBuilder.Build([Tbl("W")], new AuditMigrationRequest { Tables = ["W"], Roles = ["Created"] }, config, []));
        }

        [TestMethod]
        public void Unresolved_ListsEveryRequestedTableThatCannotBeMigrated()
        {
            var view = Tbl("V");
            view.IsView = true;
            var schema = Schema();
            schema.Add(view);

            var unresolved = AuditMigrationBuilder.Unresolved(schema, ["Widget", "Nope", "V", "[dbo].[Widget]"]);

            Assert.AreEqual(3, unresolved.Count);
            StringAssert.Contains(unresolved[0], "Nope");
            StringAssert.Contains(unresolved[1], "view");
            StringAssert.Contains(unresolved[2], "[dbo].[Widget]");
        }

        [TestMethod]
        public void AFailedRun_LeavesNoFileBehind_AndSetsTheExitCode()
        {
            var path = Path.Combine(Path.GetTempPath(), "audit-migration-" + Guid.NewGuid().ToString("N") + ".sql");
            var original = Environment.ExitCode;
            try
            {
                // not SqlServer: refused before any connection or file
                Program.RunAuditMigration(
                    new ProgramOptions { AuditMigration = true, Output = "file", OutputFile = path, Tables = "dbo.A" },
                    new GenerateCommand { ProviderName = "Npgsql", ConnectionString = "x" });

                Assert.IsFalse(File.Exists(path), "an empty script would be picked up by DbUp under that name");
                Assert.AreEqual(1, Environment.ExitCode);
            }
            finally
            {
                Environment.ExitCode = original;
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [TestMethod]
        public void AMissingTablesOption_IsReportedBeforeAnyOutputIsOpened()
        {
            var path = Path.Combine(Path.GetTempPath(), "audit-migration-" + Guid.NewGuid().ToString("N") + ".sql");
            var original = Environment.ExitCode;
            try
            {
                Program.RunAuditMigration(
                    new ProgramOptions { AuditMigration = true, Output = "file", OutputFile = path },
                    new GenerateCommand { ProviderName = "SqlServer", ConnectionString = "Server=x" });

                Assert.IsFalse(File.Exists(path));
                Assert.AreEqual(1, Environment.ExitCode);
            }
            finally
            {
                Environment.ExitCode = original;
                if (File.Exists(path)) File.Delete(path);
            }
        }

        #endregion

        #region pre-flight text analysis

        [TestMethod]
        [DataRow("INSERT INTO dbo.Widget VALUES (1, 'a')", true)]
        [DataRow("insert into [dbo].[Widget]\nSELECT * FROM #stage", true)]
        [DataRow("INSERT Widget EXEC usp_x", true)]
        [DataRow("INSERT INTO dbo.Widget (Id, Name) VALUES (1, 'a')", false)]
        [DataRow("INSERT INTO dbo.WidgetHistory VALUES (1)", false)]
        [DataRow("INSERT INTO other.Widget VALUES (1)", false)]
        [DataRow("INSERT INTO dbo.Widget WITH (TABLOCK) SELECT * FROM #stage", true)]
        public void InsertWithoutAColumnList_IsFlagged(string definition, bool flagged)
        {
            var findings = AuditPreflight.AnalyzeModule("dbo", "Widget", "dbo.usp_Load", definition).ToList();

            Assert.AreEqual(flagged, findings.Any(f => f.Contains("without a column list")), string.Join("; ", findings));
        }

        [TestMethod]
        [DataRow("CREATE VIEW v AS SELECT * FROM dbo.Widget", true)]
        [DataRow("SELECT w.* FROM dbo.Widget w JOIN dbo.Other o ON o.Id = w.Id", true)]
        [DataRow("SELECT TOP (5) * FROM [dbo].[Widget]", true)]
        [DataRow("SELECT [w].* FROM dbo.Widget [w]", true)]
        [DataRow("SELECT * FROM dbo.Other WHERE Name = 'Widget'", false)]
        [DataRow("SELECT Id, Name FROM dbo.Widget", false)]
        public void SelectStar_IsFlagged_OnlyWhenTheQueryReadsTheTable(string definition, bool flagged)
        {
            var findings = AuditPreflight.AnalyzeModule("dbo", "Widget", "dbo.v (VIEW)", definition).ToList();

            Assert.AreEqual(flagged, findings.Any(f => f.Contains("SELECT *")), string.Join("; ", findings));
        }

        [TestMethod]
        public void AnEmptyDefinition_FindsNothing()
        {
            Assert.AreEqual(0, AuditPreflight.AnalyzeModule("dbo", "Widget", "m", "").Count());
            Assert.AreEqual(0, AuditPreflight.AnalyzeModule("dbo", "Widget", "m", null!).Count());
        }

        #endregion
    }
}
