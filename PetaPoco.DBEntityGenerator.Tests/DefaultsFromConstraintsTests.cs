using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class DefaultsFromConstraintsTests
    {
        private sealed class CapturingOutput : IOutput
        {
            public List<string> Lines { get; } = [];
            public void WriteLine(string text) => Lines.Add(text);
            public void Dispose() { }
        }

        private static Column Col(string name, string type, string? defaultSql = null, bool nullable = false) =>
            new() { Name = name, PropertyName = name, PropertyType = type, IsNullable = nullable, DefaultSql = defaultSql };

        private static Table Tbl(params Column[] columns) =>
            new() { Name = "Receipt", Schema = "dbo", ClassName = "Receipt", Columns = [new Column { Name = "Id", PropertyName = "Id", PropertyType = "int", IsPK = true, IsAutoIncrement = true }, .. columns] };

        private static string Write(GenerateCommand command, params Table[] tables)
        {
            var output = new CapturingOutput();
            new Generator(output).WriteTables(new GenerateContext { Command = command }, [.. tables]);
            return string.Join("\n", output.Lines);
        }

        private static GenerateCommand On(AuditColumnsConfig? audit = null, bool track = true) =>
            new() { Namespace = "Api.Domain", DefaultsFromConstraints = true, TrackModifiedColumns = track, AuditColumns = audit };

        private static string Header(GenerateCommand command)
        {
            var output = new CapturingOutput();
            new Generator(output).Generate(command);
            return string.Join("\n", output.Lines);
        }

        private static string Translate(string type, string defaultSql)
        {
            string? expression;
            string? reason;
            return ColumnDefaults.TryTranslate(Col("C", type, defaultSql), out expression, out reason) ? expression! : "skipped: " + reason;
        }

        [DataTestMethod]
        [DataRow("bool", "((1))", "true")]
        [DataRow("bool", "((0))", "false")]
        [DataRow("int", "((0))", "0")]
        [DataRow("int", "((-5))", "-5")]
        [DataRow("long", "((7))", "7L")]
        [DataRow("short", "((3))", "(short)3")]
        [DataRow("short", "((-3))", "(short)(-3)")]
        [DataRow("byte", "((2))", "(byte)2")]
        [DataRow("decimal", "((0.00))", "0.00m")]
        [DataRow("double", "((1))", "1.0d")]
        [DataRow("float", "((1.5))", "1.5f")]
        [DataRow("string", "('')", "\"\"")]
        [DataRow("string", "(N'Pending')", "\"Pending\"")]
        [DataRow("string", "('it''s')", "\"it's\"")]
        [DataRow("string", "('a\"b\\c')", "\"a\\\"b\\\\c\"")]
        [DataRow("DateTime", "(getutcdate())", "DateTime.UtcNow")]
        [DataRow("DateTime", "(SYSUTCDATETIME())", "DateTime.UtcNow")]
        [DataRow("DateTimeOffset", "(sysdatetimeoffset())", "DateTimeOffset.UtcNow")]
        [DataRow("DateTimeOffset", "(getutcdate())", "DateTimeOffset.UtcNow")]
        public void AConstantOrUtcFunction_BecomesACSharpExpression(string type, string defaultSql, string expected)
        {
            Assert.AreEqual(expected, Translate(type, defaultSql));
        }

        [DataTestMethod]
        [DataRow("DateTime", "(getdate())")]
        [DataRow("DateTime", "(sysdatetime())")]
        [DataRow("DateTime", "(sysdatetimeoffset())")]
        [DataRow("DateTime", "(dateadd(day,(30),getutcdate()))")]
        [DataRow("Guid", "(newid())")]
        [DataRow("Guid", "('00000000-0000-0000-0000-000000000000')")]
        [DataRow("int", "(NEXT VALUE FOR [dbo].[Seq])")]
        [DataRow("int", "([dbo].[fn_default]())")]
        [DataRow("int", "((1)+(2))")]
        [DataRow("int", "((2147483648))")]
        [DataRow("bool", "((2))")]
        [DataRow("bool", "((1.5))")]
        [DataRow("string", "((5))")]
        [DataRow("byte", "((300))")]
        public void AnythingElse_IsSkippedWithAReason(string type, string defaultSql)
        {
            StringAssert.StartsWith(Translate(type, defaultSql), "skipped: ");
        }

        [TestMethod]
        public void TheOptionIsOffByDefault_NothingIsWritten()
        {
            var command = new GenerateCommand { Namespace = "Api.Domain" };

            var text = Write(command, Tbl(Col("Active", "bool", "((1))")));
            var record = Header(command);

            Assert.DoesNotContain("ApplyDefaults", text);
            Assert.DoesNotContain("IsLoadedFromDatabase", record);
            StringAssert.Contains(record, "if (ModifiedColumns == null) OnLoaded();");
        }

        [TestMethod]
        public void WithTheOption_TheEntityFillsOnlyTheColumnsNobodyAssigned()
        {
            var text = Write(On(), Tbl(Col("Active", "bool", "((1))"), Col("Status", "string", "('Pending')"), Col("ReceivedAt", "DateTime", "(getutcdate())"), Col("Notes", "string", null, true)));

            StringAssert.Contains(text, "public void ApplyDefaults()");
            StringAssert.Contains(text, "if (IsLoadedFromDatabase()) return;");
            StringAssert.Contains(text, "if (!IsColumnAssigned(\"Active\")) _Active = true;");
            StringAssert.Contains(text, "if (!IsColumnAssigned(\"Status\")) _Status = \"Pending\";");
            StringAssert.Contains(text, "if (!IsColumnAssigned(\"ReceivedAt\")) _ReceivedAt = DateTime.UtcNow;");
            Assert.DoesNotContain("\"Notes\"", text.Substring(text.IndexOf("ApplyDefaults", StringComparison.Ordinal)), "no default, no line");
        }

        [TestMethod]
        public void TheRecordBase_RemembersARowReadFromTheDatabase_AndStartsTrackingForABody()
        {
            var text = Header(On());

            StringAssert.Contains(text, "private bool loadedFromDatabase;");
            StringAssert.Contains(text, "protected bool IsColumnAssigned(string column_name)");
            StringAssert.Contains(text, "loadedFromDatabase = true;");
            StringAssert.Contains(text, "if (ModifiedColumns == null) modifiedColumns = new Dictionary<string,bool>();");
        }

        [TestMethod]
        public void AuditColumns_AreSkipped_WithOrWithoutTheAuditSection()
        {
            var table = Tbl(Col("Created", "DateTime", "(getutcdate())"), Col("Modified", "DateTime", "(getutcdate())", true),
                Col("CreatedBy", "int", "((0))"), Col("Deleted", "DateTime", "(getutcdate())", true), Col("Active", "bool", "((1))"));

            foreach (var text in new[] { Write(On(), table), Write(On(new AuditColumnsConfig()), table) })
            {
                StringAssert.Contains(text, "_Active = true;");
                foreach (var audit in new[] { "Created", "Modified", "CreatedBy", "Deleted" })
                {
                    Assert.DoesNotContain("IsColumnAssigned(\"" + audit + "\")", text);
                }
            }
        }

        [TestMethod]
        public void KeysAndDatabaseGeneratedColumns_AreNeverFilled()
        {
            var key = new Column { Name = "Code", PropertyName = "Code", PropertyType = "string", IsPK = true, DefaultSql = "('x')" };
            var generated = new Column { Name = "Token", PropertyName = "Token", PropertyType = "Guid", IsAutoIncrement = true, DefaultSql = "(newid())" };

            var table = new Table { Name = "Receipt", Schema = "dbo", ClassName = "Receipt", Columns = [key, generated, Col("Active", "bool", "((1))")] };

            var text = Write(On(), table);

            Assert.DoesNotContain("IsColumnAssigned(\"Code\")", text);
            Assert.DoesNotContain("IsColumnAssigned(\"Token\")", text);
            StringAssert.Contains(text, "_Active = true;");
        }

        [TestMethod]
        public void ASkippedDefault_LeavesAComment_AndNoLine()
        {
            var text = Write(On(), Tbl(Col("DueDate", "DateTime", "(getdate())"), Col("Active", "bool", "((1))")));

            StringAssert.Contains(text, "// default not applied: DueDate = (getdate()) (database local time");
            Assert.DoesNotContain("IsColumnAssigned(\"DueDate\")", text);
        }

        [TestMethod]
        public void OnlySkippedDefaults_WriteNoMethod()
        {
            var text = Write(On(), Tbl(Col("DueDate", "DateTime", "(getdate())")));

            StringAssert.Contains(text, "// default not applied: DueDate");
            Assert.DoesNotContain("public void ApplyDefaults", text);
        }

        [TestMethod]
        public void WithoutTrackedColumns_NothingIsWritten_BecauseASetFalseCannotBeToldFromUnset()
        {
            var text = Write(On(track: false), Tbl(Col("Active", "bool", "((1))")));

            Assert.DoesNotContain("ApplyDefaults", text);
        }

        [TestMethod]
        public void AnIgnoredColumn_GetsNoDefault()
        {
            var command = On();
            command.IgnoreColumns = "Active";

            var text = Write(command, Tbl(Col("Active", "bool", "((1))"), Col("Status", "string", "('Pending')")));

            Assert.DoesNotContain("IsColumnAssigned(\"Active\")", text);
            StringAssert.Contains(text, "_Status = \"Pending\";");
        }

        [TestMethod]
        public void ALineBreakInADefault_NeitherEndsTheCommentNorTheStringLiteral()
        {
            var commented = Write(On(), Tbl(Col("Note", "byte[]", "('a\r\nb\u2028c')"), Col("Active", "bool", "((1))")));
            var line = commented.Split('\n').Single(l => l.Contains("default not applied: Note"));
            StringAssert.Contains(line, "a b c");
            Assert.AreEqual(line, line.TrimEnd('\r'), "the comment is one line");

            Assert.AreEqual("\"a\\u2028b\\u0085c\"", ColumnDefaults.Literal("a\u2028b\u0085c"));
        }

        [TestMethod]
        public void UnwrapRemovesOnlyTheParenthesesThatWrapTheWholeExpression()
        {
            Assert.AreEqual("0", ColumnDefaults.Unwrap("((0))"));
            Assert.AreEqual("getutcdate()", ColumnDefaults.Unwrap("(getutcdate())"));
            Assert.AreEqual("(1)+(2)", ColumnDefaults.Unwrap("((1)+(2))"));
            Assert.AreEqual("'(a)'", ColumnDefaults.Unwrap("('(a)')"));
        }
    }
}
