using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class ExplicitWiringTests
    {
        private static Column Col(string name, string type, string? defaultSql = null) =>
            new() { Name = name, PropertyName = name, PropertyType = type, DefaultSql = defaultSql };

        private static Table Tbl(string name, params Column[] columns) =>
            new() { Name = name, Schema = "dbo", ClassName = name, Columns = [new Column { Name = "Id", PropertyName = "Id", PropertyType = "int", IsPK = true, IsAutoIncrement = true }, .. columns] };

        private static GenerateCommand On(bool explicitWiring = true, bool defaults = true) =>
            new() { Namespace = "Api.Domain", Validation = true, DefaultsFromConstraints = defaults, TrackModifiedColumns = true, ExplicitWiring = explicitWiring };

        private static string Entities(GenerateCommand command, params Table[] tables)
        {
            var output = new CapturedOutput();
            new Generator(output).WriteTables(new GenerateContext { Command = command }, [.. tables]);
            return output.Text;
        }

        private static string Record(GenerateCommand command)
        {
            var output = new CapturedOutput();
            new Generator(output).Generate(command);
            return output.Text;
        }

        [TestMethod]
        public void Record_ImplementsTheTrackedEntityInterface()
        {
            StringAssert.Contains(Record(On()), "public partial class Record<T> : Rhino.Lib.Core.Models.Domain.ICoreTrackedEntity where T : new()");
        }

        [TestMethod]
        public void AnEntityWithDefaults_ImplementsTheDefaultsInterface_AndOneWithoutDoesNot()
        {
            var text = Entities(On(), Tbl("Receipt", Col("Active", "bool", "((1))")), Tbl("Plain", Col("Name", "string")));

            StringAssert.Contains(text, "        : Record<Receipt>, Rhino.Lib.Core.Models.Domain.ICoreEntityDefaults");
            StringAssert.Contains(text, "public void ApplyDefaults()");
            StringAssert.Contains(text, "        : Record<Plain>\n");
        }

        [TestMethod]
        public void AnEntityWhoseDefaultsAreAllSkipped_DoesNotClaimTheInterface()
        {
            var text = Entities(On(), Tbl("Receipt", Col("Stamp", "DateTime", "(getdate())")));

            StringAssert.Contains(text, "// default not applied:");
            Assert.DoesNotContain("ICoreEntityDefaults", text);
        }

        [TestMethod]
        public void TheRulesFile_EndsWithOneRegistrationPerRulesClass()
        {
            var command = On();
            var orders = RuleSamples.Orders(RuleSamples.Check("CK_Orders_Quantity", "([Quantity]>(0))", "Quantity"));

            var text = RuleSamples.Rules(orders, command);

            StringAssert.Contains(text, "public static class DomainSchemaRulesRegistration");
            StringAssert.Contains(text, "public static CoreValidationBuilder AddDomainSchemaRules(this CoreValidationBuilder builder)");
            StringAssert.Contains(text, "builder.SchemaRules<Order, OrderSchemaRules>();");
            StringAssert.Contains(text, "return builder;");
        }

        [TestMethod]
        public void TheRegistrationName_CanBeChosenPerDatabase()
        {
            var command = On();
            command.ValidationRegistrationName = "Iso";

            var text = RuleSamples.Rules(RuleSamples.Orders(), command);

            StringAssert.Contains(text, "public static class IsoSchemaRulesRegistration");
            StringAssert.Contains(text, "AddIsoSchemaRules(this CoreValidationBuilder builder)");
        }

        [TestMethod]
        public void WithoutTheOption_NothingChanges()
        {
            var command = On(explicitWiring: false);

            var text = Entities(command, Tbl("Receipt", Col("Active", "bool", "((1))"))) + Record(command) + RuleSamples.Rules(RuleSamples.Orders(), command);

            Assert.DoesNotContain("ICoreTrackedEntity", text);
            Assert.DoesNotContain("ICoreEntityDefaults", text);
            Assert.DoesNotContain("CoreValidationBuilder", text);
            StringAssert.Contains(text, "public partial class Record<T> where T : new()");
        }

        [TestMethod]
        public void TheCommandLineOptions_ReachTheCommand()
        {
            var command = Program.BuildCommand(new ProgramOptions { ExplicitWiring = true, ValidationRegistrationName = "Iso" });

            Assert.IsTrue(command.ExplicitWiring);
            Assert.AreEqual("Iso", command.ValidationRegistrationName);
        }
    }
}
