using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class AuditColumnsTests
    {
        private sealed class CapturingOutput : IOutput
        {
            public List<string> Lines { get; } = [];
            public void WriteLine(string text) => Lines.Add(text);
            public void Dispose() { }
        }

        private static Column Col(string name, string type, bool nullable = false, bool pk = false) =>
            new() { Name = name, PropertyName = name, PropertyType = type, IsNullable = nullable, IsPK = pk, IsAutoIncrement = pk };

        private static Table Tbl(string name, params Column[] columns) =>
            new() { Name = name, Schema = "dbo", ClassName = name, Columns = [Col("Id", "int", pk: true), .. columns] };

        private static string Write(GenerateCommand command, params Table[] tables)
        {
            var output = new CapturingOutput();
            new Generator(output).WriteTables(new GenerateContext { Command = command }, [.. tables]);
            return string.Join("\n", output.Lines);
        }

        private static GenerateCommand WithAudit(AuditColumnsConfig? config = null) =>
            new() { Namespace = "Api.Domain", AuditColumns = config ?? new AuditColumnsConfig() };

        private static Table Widget() => Tbl("Widget",
            Col("Created", "DateTime"), Col("Modified", "DateTime", nullable: true),
            Col("CreatedBy", "int"), Col("ModifiedBy", "int", nullable: true),
            Col("Deleted", "DateTime", nullable: true), Col("Name", "string", nullable: true));

        [TestMethod]
        public void WithoutTheSection_NoAuditAttributeIsWritten()
        {
            var text = Write(new GenerateCommand { Namespace = "Api.Domain" }, Widget());

            Assert.DoesNotContain("Audit", text);
            Assert.DoesNotContain("HardDelete", text);
        }

        [TestMethod]
        public void EveryRole_GetsAFullyQualifiedAttribute_OnItsProperty()
        {
            var text = Write(WithAudit(), Widget());

            foreach (var role in new[] { "Created", "Modified", "CreatedBy", "ModifiedBy", "Deleted" })
            {
                StringAssert.Contains(text, $"[Rhino.Lib.Core.Auditing.AuditColumn(Rhino.Lib.Core.Auditing.AuditRole.{role})]");
            }

            Assert.AreEqual(5, text.Split("AuditColumn(").Length - 1, "Name and Id carry none");
        }

        [TestMethod]
        public void TheAttributeSitsRightBeforeItsProperty()
        {
            var lines = Write(WithAudit(), Widget()).Split('\n').Select(l => l.Trim()).ToList();
            var attribute = lines.FindIndex(l => l.Contains("AuditRole.Created)]"));

            StringAssert.StartsWith(lines[attribute + 1], "public DateTime Created");
        }

        [TestMethod]
        public void TheAttributeNamespace_IsConfigurable()
        {
            var text = Write(WithAudit(new AuditColumnsConfig { Namespace = "Other.Lib.Core.Auditing" }), Widget());

            StringAssert.Contains(text, "[Other.Lib.Core.Auditing.AuditColumn(Other.Lib.Core.Auditing.AuditRole.Created)]");
            Assert.DoesNotContain("Rhino.Lib.Core", text);
        }

        [TestMethod]
        public void Aliases_AreMatchedCaseInsensitively_AndConfigurable()
        {
            var table = Tbl("Gadget", Col("created_date", "DateTime") , Col("createdat", "DateTime"), Col("Updated", "DateTimeOffset"));
            table.Columns[1].PropertyName = "created_date";

            var defaults = Write(WithAudit(), table);
            var custom = Write(WithAudit(new AuditColumnsConfig { Created = ["createdat"], Modified = ["nothing"] }), table);

            StringAssert.Contains(defaults, "AuditRole.Modified)]");
            StringAssert.Contains(custom, "AuditRole.Created)]");
            Assert.DoesNotContain("AuditRole.Modified)]", custom);
        }

        [TestMethod]
        public void TwoCandidates_WriteAWarningComment_AndNoAttributeForThatRole()
        {
            var table = Tbl("Report", Col("Modified", "DateTime"), Col("Updated", "DateTime"), Col("Created", "DateTime"));

            var text = Write(WithAudit(), table);

            StringAssert.Contains(text, "// audit: Report: more than one candidate for Modified (Modified, Updated)");
            Assert.DoesNotContain("AuditRole.Modified)]", text);
            StringAssert.Contains(text, "AuditRole.Created)]");
        }

        [TestMethod]
        public void ATableOverride_ResolvesAnAmbiguousRole()
        {
            var table = Tbl("Report", Col("Modified", "DateTime"), Col("Updated", "DateTime"));
            var config = new AuditColumnsConfig();
            config.Tables["Report"] = new AuditTableConfig { Modified = "Updated" };

            var text = Write(WithAudit(config), table);

            Assert.DoesNotContain("// audit:", text);
            var lines = text.Split('\n').Select(l => l.Trim()).ToList();
            StringAssert.Contains(lines[lines.FindIndex(l => l.Contains("AuditRole.Modified)]")) + 1], "Updated");
        }

        [TestMethod]
        public void ATableOverrideNamingAMissingColumn_Warns()
        {
            var config = new AuditColumnsConfig();
            config.Tables["dbo.Widget"] = new AuditTableConfig { Created = "Born" };

            StringAssert.Contains(Write(WithAudit(config), Widget()), "the Created column 'Born' named in the config does not exist");
        }

        [TestMethod]
        public void WrongTypes_AreReported_WithTheLibrarysRules()
        {
            var table = Tbl("Bad",
                Col("Created", "string"), Col("CreatedBy", "DateTime"),
                Col("Deleted", "DateTime"), Col("IsDeleted", "bool", nullable: true));

            var text = Write(WithAudit(new AuditColumnsConfig { SoftDelete = ["Deleted"] }), table);
            var flagText = Write(WithAudit(new AuditColumnsConfig { SoftDelete = ["IsDeleted"] }), table);

            StringAssert.Contains(text, "a timestamp role needs DateTime or DateTimeOffset");
            StringAssert.Contains(text, "a user role needs int, long, short, Guid or string");
            StringAssert.Contains(text, "a soft-delete timestamp has to be nullable");
            StringAssert.Contains(flagText, "nullable bool, which would hide rows with NULL");
            Assert.DoesNotContain("AuditColumn(", text);
        }

        [TestMethod]
        public void ABoolSoftDeleteMarker_IsAccepted_WhenNotNullable()
        {
            var text = Write(WithAudit(), Tbl("Flag", Col("IsDeleted", "bool")));

            StringAssert.Contains(text, "AuditRole.Deleted)]");
        }

        [TestMethod]
        public void AuditFalse_WritesNoAudit_AndNothingElse()
        {
            var config = new AuditColumnsConfig();
            config.Tables["Widget"] = new AuditTableConfig { Audit = false };

            var text = Write(WithAudit(config), Widget());

            StringAssert.Contains(text, "[Rhino.Lib.Core.Auditing.NoAudit]");
            Assert.DoesNotContain("AuditColumn(", text);
            Assert.DoesNotContain("HardDelete", text);
        }

        [TestMethod]
        public void SoftDeleteFalse_WritesHardDelete_AndLeavesTheDeletedColumnUnmarked()
        {
            var config = new AuditColumnsConfig();
            config.Tables["Widget"] = new AuditTableConfig { SoftDelete = false };

            var text = Write(WithAudit(config), Widget());

            StringAssert.Contains(text, "[Rhino.Lib.Core.Auditing.HardDelete]");
            Assert.DoesNotContain("AuditRole.Deleted", text);
            StringAssert.Contains(text, "AuditRole.Created)]");
        }

        [TestMethod]
        public void AttributesAreWrittenBeforeTheClass_NotInsideIt()
        {
            var config = new AuditColumnsConfig();
            config.Tables["Widget"] = new AuditTableConfig { SoftDelete = false };
            var lines = Write(WithAudit(config), Widget()).Split('\n').Select(l => l.Trim()).ToList();

            Assert.IsTrue(lines.FindIndex(l => l.Contains("HardDelete]")) < lines.FindIndex(l => l.StartsWith("public partial class Widget")));
        }

        [TestMethod]
        public void Views_AndIgnoredColumns_AreLeftOut()
        {
            var view = Widget();
            view.IsView = true;
            var table = Widget();
            table.Columns.First(c => c.Name == "Modified").Ignore = true;
            var command = WithAudit();
            command.IgnoreColumns = "Created";

            var viewText = Write(command, view);
            Assert.DoesNotContain("AuditColumn(", viewText);
            StringAssert.Contains(viewText, "[Rhino.Lib.Core.Auditing.NoAudit]");
            var text = Write(command, table);
            Assert.DoesNotContain("AuditRole.Modified)]", text);
            Assert.DoesNotContain("AuditRole.Created)]", text);
            StringAssert.Contains(text, "AuditRole.CreatedBy)]");
        }

        [TestMethod]
        public void ASchemaQualifiedTableKey_WinsOverABareOne()
        {
            var config = new AuditColumnsConfig();
            config.Tables["Widget"] = new AuditTableConfig { Audit = false };
            config.Tables["dbo.Widget"] = new AuditTableConfig();

            var text = Write(WithAudit(config), Widget());

            Assert.DoesNotContain("NoAudit", text);
            StringAssert.Contains(text, "AuditRole.Created)]");
        }

        [TestMethod]
        public void TheConfigSection_ReadsFromJson()
        {
            var json = """
                {
                  "Namespace": "Api.Domain",
                  "AuditColumns": {
                    "Namespace": "Rhino.Lib.Core.Auditing",
                    "SoftDelete": ["Deleted", "Removed"],
                    "Tables": {
                      "dbo.Media": { "SoftDelete": false },
                      "Audit": { "Audit": false },
                      "Report": { "Modified": "Updated" }
                    }
                  }
                }
                """;

            var command = JsonConvert.DeserializeObject<GenerateCommand>(json)!;

            Assert.AreEqual("Rhino.Lib.Core.Auditing", command.AuditColumns.Namespace);
            CollectionAssert.AreEqual(new[] { "Deleted", "Removed" }, command.AuditColumns.SoftDelete);
            Assert.IsFalse(command.AuditColumns.Tables["DBO.MEDIA"].SoftDelete, "table keys ignore case");
            Assert.IsFalse(command.AuditColumns.Tables["Audit"].Audit);
            Assert.AreEqual("Updated", command.AuditColumns.Tables["Report"].Modified);
        }
    }
}
