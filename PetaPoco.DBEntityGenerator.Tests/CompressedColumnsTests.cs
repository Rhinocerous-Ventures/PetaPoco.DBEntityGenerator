using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class CompressedColumnsTests
    {
        private sealed class CapturingOutput : IOutput
        {
            public List<string> Lines { get; } = [];
            public void WriteLine(string text) => Lines.Add(text);
            public void Dispose() { }
        }

        private static Column Col(string name, string type, string? dataType = null, bool computed = false) =>
            new() { Name = name, PropertyName = name, PropertyType = type, DataType = dataType, IsNullable = true, IsComputed = computed };

        private static Tables Snapshot(params Column[] columns) =>
        [
            new Table
            {
                Name = "Snapshots", Schema = "dbo", ClassName = "Snapshot",
                Columns = [new Column { Name = "Id", PropertyName = "Id", PropertyType = "int", IsPK = true, IsAutoIncrement = true }, .. columns]
            }
        ];

        private static GenerateCommand Command(params string[] compressed)
        {
            var command = new GenerateCommand { Namespace = "Api.Domain" };
            foreach (var column in compressed)
                command.Tables["dbo.Snapshots"].Columns[column] = new GenerateColumnCommand { Compressed = true };
            return command;
        }

        private static string Write(GenerateCommand command, Tables tables)
        {
            var context = new GenerateContext { Command = command };
            Generator.ApplyTableConfigurations(context, tables);
            var output = new CapturingOutput();
            new Generator(output).WriteTables(context, tables);
            return string.Join("\n", output.Lines);
        }

        [TestMethod]
        public void ACompressedVarbinary_IsAStringWithTheAttribute()
        {
            var text = Write(Command("PayloadCompressed"), Snapshot(Col("PayloadCompressed", "byte[]", "varbinary")));

            StringAssert.Contains(text, "        [Column]\n        [Rhino.Lib.Core.Compression.CoreCompressed]\n        public string PayloadCompressed");
            StringAssert.Contains(text, "private string _PayloadCompressed;");
        }

        [TestMethod]
        public void TheAttributeName_CanBeConfigured()
        {
            var command = Command("PayloadCompressed");
            command.CompressedAttribute = "Rhino.Lib.Core.Compression.CoreCompressed";

            var text = Write(command, Snapshot(Col("PayloadCompressed", "byte[]", "varbinary")));

            StringAssert.Contains(text, "[Rhino.Lib.Core.Compression.CoreCompressed]");
        }

        private static GenerateCommand SensitiveCommand(string column)
        {
            var command = new GenerateCommand { Namespace = "Api.Domain" };
            command.Tables["dbo.Snapshots"].Columns[column] = new GenerateColumnCommand { Sensitive = true };
            return command;
        }

        [TestMethod]
        public void ASensitiveColumn_GetsTheAttribute_WhoseNameCanBeConfigured()
        {
            var text = Write(SensitiveCommand("PasswordHash"), Snapshot(Col("PasswordHash", "string", "nvarchar")));
            StringAssert.Contains(text, "        [Rhino.Lib.Core.Security.CoreSensitive]\n        public string PasswordHash");

            var rhino = SensitiveCommand("PasswordHash");
            rhino.SensitiveAttribute = "Rhino.Lib.Core.Security.CoreSensitive";
            StringAssert.Contains(Write(rhino, Snapshot(Col("PasswordHash", "string", "nvarchar"))), "[Rhino.Lib.Core.Security.CoreSensitive]");
        }

        [TestMethod]
        public void ASensitiveColumn_IsOptionalInTheTypeScriptModel()
        {
            var command = SensitiveCommand("PasswordHash");
            command.TypeScript = new TypeScriptConfig();
            var tables = Snapshot(Col("PasswordHash", "string", "nvarchar"), Col("Name", "string", "nvarchar"));
            Generator.ApplyTableConfigurations(new GenerateContext { Command = command }, tables);
            var output = new CapturingOutput();

            PetaPoco.DBEntityGenerator.TypeScript.TypeScriptModelWriter.Write(output, command, tables, "./domain.model");

            var text = string.Join("\n", output.Lines);
            StringAssert.Contains(text, "passwordHash?: string");
            StringAssert.Contains(text, "name: string");
        }

        [TestMethod]
        public void AnUnlistedVarbinary_StaysBytes()
        {
            var text = Write(Command(), Snapshot(Col("Photo", "byte[]", "varbinary")));

            StringAssert.Contains(text, "public byte[] Photo");
            Assert.DoesNotContain("CoreCompressed", text);
        }

        [TestMethod]
        [DataRow("binary", "byte[]")]
        [DataRow("image", "byte[]")]
        [DataRow("nvarchar", "string")]
        public void ACompressedColumnThatIsNotVarbinary_IsLeftAlone_WithAComment(string dataType, string propertyType)
        {
            var text = Write(Command("Data"), Snapshot(Col("Data", propertyType, dataType)));

            StringAssert.Contains(text, "// compressed: Data is " + dataType + ", not varbinary, so it is not compressed");
            StringAssert.Contains(text, "public " + propertyType + " Data");
            Assert.DoesNotContain("[Rhino.Lib.Core.Compression.CoreCompressed]", text);
        }

        [TestMethod]
        public void WithoutTheSqlType_TheByteArrayPropertyDecides()
        {
            var text = Write(Command("Data"), Snapshot(Col("Data", "byte[]")));

            StringAssert.Contains(text, "[Rhino.Lib.Core.Compression.CoreCompressed]");
            StringAssert.Contains(text, "public string Data");
        }

        [TestMethod]
        public void TheCompressedFlag_WinsOverAConfiguredPropertyType()
        {
            var command = Command();
            command.Tables["dbo.Snapshots"].Columns["Data"] = new GenerateColumnCommand { Compressed = true, PropertyType = "byte[]" };

            StringAssert.Contains(Write(command, Snapshot(Col("Data", "byte[]", "varbinary"))), "public string Data");
        }

        [TestMethod]
        public void AComputedColumn_IsAResultColumnStillSelectedWithTheRow()
        {
            var renamed = Col("payload_text", "string", "nvarchar", computed: true);
            renamed.PropertyName = "PayloadText";

            var text = Write(Command(), Snapshot(Col("PayloadLength", "long", "bigint", computed: true), renamed));

            StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes)]\n        public long? PayloadLength");
            StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes, Name = \"payload_text\")]\n        public string PayloadText");
        }

        [TestMethod]
        public void ARowversionColumn_IsAResultColumn_SoInsertsAndUpdatesLeaveItToTheDatabase()
        {
            var renamed = Col("row_ver", "byte[]", "timestamp");
            renamed.PropertyName = "RowVer";
            renamed.IsNullable = false;
            renamed.InsertTemplate = "{0}";

            var text = Write(Command(), Snapshot(Col("Version", "byte[]", "rowversion"), renamed));

            StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes)]\n        public byte[] Version");
            StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes, Name = \"row_ver\")]\n        public byte[] RowVer");
            Assert.DoesNotContain("InsertTemplate", text);
        }

        [TestMethod]
        public void RowVersionConcurrency_MarksTheRowversionColumn_ForTheLibrary()
        {
            var command = Command();
            command.RowVersionConcurrency = true;

            var text = Write(command, Snapshot(Col("RowVer", "byte[]", "rowversion"), Col("Data", "byte[]", "varbinary")));

            StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes)]\n        [Rhino.Lib.Core.Concurrency.CoreRowVersion]\n        public byte[] RowVer");
            Assert.AreEqual(1, text.Split("CoreRowVersion").Length - 1, "only the rowversion column");
            Assert.DoesNotContain("CoreRowVersion", Write(Command(), Snapshot(Col("RowVer", "byte[]", "rowversion"))), "off by default");

            command.RowVersionAttribute = "Rhino.Lib.Core.Concurrency.CoreRowVersion";
            StringAssert.Contains(Write(command, Snapshot(Col("RowVer", "byte[]", "rowversion"))), "[Rhino.Lib.Core.Concurrency.CoreRowVersion]");
        }

        [TestMethod]
        public void ATimestampFromAnotherProvider_IsAnOrdinaryColumn()
        {
            // only the SQL Server reader fills DataType; a MySQL or PostgreSQL timestamp is a date and keeps its [Column]
            var text = Write(Command(), Snapshot(Col("Stamp", "DateTime")));

            Assert.DoesNotContain("ResultColumn", text);
        }

        [TestMethod]
        public void AComputedColumn_IsAResultColumn_WithoutExplicitColumnsToo()
        {
            var command = Command();
            command.ExplicitColumns = false;

            var text = Write(command, Snapshot(Col("Total", "decimal", "decimal", computed: true), Col("Name", "string", "nvarchar")));

            StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes)]\n        public decimal? Total");
            Assert.DoesNotContain("[Column]", text);
        }

        [TestMethod]
        public void ACompressedComputedColumn_IsNotCompressed()
        {
            var text = Write(Command("Total"), Snapshot(Col("Total", "byte[]", "varbinary", computed: true)));

            StringAssert.Contains(text, "// compressed: Total is computed");
            StringAssert.Contains(text, "public byte[] Total");
        }
    }
}
