using Microsoft.VisualStudio.TestTools.UnitTesting;
using PetaPoco.DBEntityGenerator.Validation;

namespace PetaPoco.DBEntityGenerator.Tests
{
    internal sealed class CapturedOutput : IOutput
    {
        public List<string> Lines { get; } = [];
        public void WriteLine(string text) => Lines.Add(text);
        public void Dispose() { }
        public string Text => string.Join("\n", Lines);
    }

    internal static class RuleSamples
    {
        public const string Ci = "SQL_Latin1_General_CP1_CI_AS";

        public static Column Col(string name, string type, string dataType, bool nullable = false, int? max = null, string? collation = null, bool identity = false)
            => new Column
            {
                Name = name,
                PropertyName = name,
                PropertyType = type,
                DataType = dataType,
                IsNullable = nullable,
                MaxLength = max,
                Collation = collation ?? (type == "string" ? Ci : null),
                IsAutoIncrement = identity
            };

        public static Table Orders(params CheckConstraint[] checks)
        {
            var table = new Table
            {
                Schema = "dbo",
                Name = "Orders",
                ClassName = "Order",
                Columns =
                [
                    Col("Id", "int", "int", identity: true),
                    Col("CustomerName", "string", "nvarchar", max: 100),
                    Col("Notes", "string", "nvarchar", nullable: true, max: -1),
                    Col("Quantity", "int", "int", nullable: true),
                    Col("Status", "string", "varchar", nullable: true, max: 1),
                    Col("OrderDate", "DateTime", "datetime"),
                    Col("ShipDate", "DateTime", "datetime", nullable: true),
                    Col("Created", "DateTime", "datetime2")
                ]
            };
            table.Columns[0].IsPK = true;
            table.CheckConstraints.AddRange(checks);
            return table;
        }

        public static CheckConstraint Check(string name, string definition, string? column = null)
            => new CheckConstraint { Name = name, Definition = definition, ColumnName = column };

        public static string Rules(Table table, GenerateCommand? cmd = null)
        {
            cmd ??= new GenerateCommand { Namespace = "Api.Domain", Validation = true };
            var output = new CapturedOutput();
            CSharpRulesWriter.Write(output, cmd, RulePlanner.Plan(cmd, [table]), "1.2.3.4");
            return output.Text;
        }
    }

    [TestClass]
    public class CheckTranslatorTests
    {
        [TestMethod]
        [DataRow("([Quantity]<(99999999999999999999))")]
        [DataRow("([Quantity]<>(9007199254740993))")]
        [DataRow("([Quantity]<(0.12345678901234567))")]
        public void LiteralsABigintOrAJavaScriptNumberCannotHoldExactlyStayWithTheDatabase(string definition)
        {
            var result = Translate(definition);
            Assert.IsNotNull(result.NotTranslated);
            StringAssert.Contains(result.NotTranslated, "exactly", StringComparison.OrdinalIgnoreCase);
        }

        [TestMethod]
        [DataRow("([Quantity]<(9007199254740991))")]
        [DataRow("([Quantity]>(-9007199254740991))")]
        [DataRow("([Quantity]<(12.5))")]
        public void LiteralsInsideTheExactRangeAreTranslated(string definition)
        {
            Assert.IsNull(Translate(definition).NotTranslated);
        }

        private static CheckTranslation Translate(string definition, string collation = RuleSamples.Ci)
        {
            var table = RuleSamples.Orders();
            foreach (var column in table.Columns.Where(c => c.PropertyType == "string")) column.Collation = collation;
            return CheckTranslator.Translate(definition, name => table.Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)));
        }

        [TestMethod]
        [DataRow("([Quantity]>(0))")]
        [DataRow("([Quantity]>=(0) AND [Quantity]<=(100))")]
        [DataRow("((0)<[Quantity])")]
        [DataRow("([Quantity]>=(-40))")]
        [DataRow("([Quantity]<>(0) AND NOT [Quantity]=(13))")]
        [DataRow("([Status]='A' OR [Status]='I' OR [Status]='C')")]
        [DataRow("([Status]<>'')")]
        [DataRow("([ShipDate]>=[OrderDate])")]
        [DataRow("(len(ltrim(rtrim([CustomerName])))>(0))")]
        [DataRow("(len([CustomerName])>=(2) AND len([CustomerName])<=(50))")]
        public void Translates(string definition)
        {
            var result = Translate(definition);
            Assert.IsNull(result.NotTranslated, result.NotTranslated);
            Assert.IsNotNull(result.Predicate);
        }

        [TestMethod]
        [DataRow("([CustomerName] like 'A%')", "'like' is not supported")]
        [DataRow("(isnull([Quantity],(0))>(0))", "function isnull")]
        [DataRow("([Quantity]>(0) OR [ShipDate] IS NULL)", "IS NULL")]
        [DataRow("([Unknown]>(0))", "not mapped")]
        [DataRow("([OrderDate]>'2000-01-01')", "date")]
        [DataRow("([Status]>'A')", "collation")]
        [DataRow("([Quantity]>(0)", "expected")]
        [DataRow("(1=1)", "without a column")]
        [DataRow("([Quantity]+(1)>(0))", "'+'")]
        public void WholeDefinitionIsRefusedWhenAnyPartIsNotUnderstood(string definition, string reasonPart)
        {
            var result = Translate(definition);
            Assert.IsNull(result.Predicate);
            Assert.IsNotNull(result.NotTranslated);
            StringAssert.Contains(result.NotTranslated, reasonPart, StringComparison.OrdinalIgnoreCase);
        }

        [TestMethod]
        public void TextComparisonFollowsTheColumnCollation()
        {
            Assert.IsTrue(((ComparisonPredicate)Translate("([Status]='A')", "SQL_Latin1_General_CP1_CI_AS").Predicate!).IgnoreCase);
            Assert.IsFalse(((ComparisonPredicate)Translate("([Status]='A')", "SQL_Latin1_General_CP1_CS_AS").Predicate!).IgnoreCase);
            Assert.IsFalse(((ComparisonPredicate)Translate("([Status]='A')", "Latin1_General_BIN2").Predicate!).IgnoreCase);
            Assert.IsNotNull(Translate("([Status]='A')", "Latin1_General_CI_AI").NotTranslated, "accent-insensitive collations are not reproduced");
        }

        [TestMethod]
        public void IsNotNullAsAWholeConstraintBecomesARequiredColumn()
        {
            var result = Translate("([Quantity] IS NOT NULL)");
            Assert.AreEqual("Quantity", result.RequiredColumn);
            Assert.IsNull(result.Predicate);
        }

        [TestMethod]
        public void ColumnOfAnotherTypeIsNotCompared()
        {
            Assert.IsNotNull(Translate("([Quantity]>[OrderDate])").NotTranslated);
            Assert.IsNotNull(Translate("([Quantity]='A')").NotTranslated);
        }
    }

    [TestClass]
    public class RulePlannerTests
    {
        private static TableRulePlan Plan(Table table, GenerateCommand? cmd = null)
            => RulePlanner.Plan(cmd ?? new GenerateCommand { Namespace = "Api.Domain", Validation = true }, table);

        [TestMethod]
        public void ColumnsGetNullabilityLengthAndDateRange()
        {
            var plan = Plan(RuleSamples.Orders());

            var name = plan.Columns.Single(c => c.Column.Name == "CustomerName");
            Assert.IsTrue(name.NotNull);
            Assert.AreEqual(100, name.MaxLength);

            Assert.IsFalse(plan.Columns.Any(c => c.Column.Name == "Notes"), "nvarchar(max) and a nullable column need no rule");
            Assert.AreEqual(new DateTime(1753, 1, 1, 0, 0, 0, DateTimeKind.Unspecified), plan.Columns.Single(c => c.Column.Name == "OrderDate").MinDate);
        }

        [TestMethod]
        public void IdentityComputedRowversionAuditAndViewsGetNoRules()
        {
            var table = RuleSamples.Orders();
            table.Columns.Add(RuleSamples.Col("Total", "decimal", "decimal"));
            table.Columns[table.Columns.Count - 1].IsComputed = true;
            table.Columns.Add(RuleSamples.Col("RowVer", "byte[]", "timestamp"));
            table.Columns.Add(RuleSamples.Col("CreatedBy", "string", "nvarchar", max: 20));
            var plan = Plan(table, new GenerateCommand { Namespace = "Api.Domain", Validation = true, AuditColumns = new AuditColumnsConfig() });

            var named = plan.Columns.Select(c => c.Column.Name).ToList();
            CollectionAssert.DoesNotContain(named, "Id");
            CollectionAssert.DoesNotContain(named, "Total");
            CollectionAssert.DoesNotContain(named, "RowVer");
            CollectionAssert.DoesNotContain(named, "CreatedBy");
            CollectionAssert.DoesNotContain(named, "Created");

            table.IsView = true;
            Assert.AreEqual(0, RulePlanner.Plan(new GenerateCommand(), [table]).Count);
        }

        [TestMethod]
        public void IgnoredColumnsAreNotValidatedNorReferencedByChecks()
        {
            var cmd = new GenerateCommand { Namespace = "Api.Domain", Validation = true, IgnoreColumns = "CustomerName" };
            var plan = Plan(RuleSamples.Orders(RuleSamples.Check("CK_Name", "(len([CustomerName])>(0))")), cmd);

            Assert.IsFalse(plan.Columns.Any(c => c.Column.Name == "CustomerName"));
            Assert.AreEqual(1, plan.Skipped.Count);
            StringAssert.Contains(plan.Skipped[0].Reason, "not mapped");
        }

        [TestMethod]
        public void ChecksOnOneColumnAttachToItAndChecksOnSeveralBecomeTableRules()
        {
            var plan = Plan(RuleSamples.Orders(
                RuleSamples.Check("CK_Orders_Quantity", "([Quantity]>(0))", "Quantity"),
                RuleSamples.Check("CK_Orders_Dates", "([ShipDate]>=[OrderDate])")));

            Assert.AreEqual("CK_Orders_Quantity", plan.Columns.Single(c => c.Column.Name == "Quantity").Checks.Single().Name);
            var table = plan.TableChecks.Single();
            Assert.AreEqual("CK_Orders_Dates", table.Rule.Name);
            Assert.AreEqual("ShipDate", table.Columns[0].Name);
        }
    }

    [TestClass]
    public class CSharpRulesWriterTests
    {
        [TestMethod]
        public void WritesOneRulesClassPerTableWithTheShapeTheLibraryExpects()
        {
            var text = RuleSamples.Rules(RuleSamples.Orders(
                RuleSamples.Check("CK_Orders_Quantity", "([Quantity]>(0))", "Quantity"),
                RuleSamples.Check("CK_Orders_Status", "([Status]='A' OR [Status]='I')", "Status"),
                RuleSamples.Check("CK_Orders_Dates", "([ShipDate]>=[OrderDate])"),
                RuleSamples.Check("CK_Orders_Legacy", "([CustomerName] like 'A%')")));

            StringAssert.Contains(text, "public sealed class OrderSchemaRules : CoreSchemaRules<Order>");
            StringAssert.Contains(text, "[GeneratedCode(\"PetaPoco.DBEntityGenerator\", \"1.2.3.4\")]");
            StringAssert.Contains(text, "using FluentValidation;");
            StringAssert.Contains(text, "using Rhino.Lib.Core.Validation;");
            StringAssert.Contains(text, "Column(x => x.CustomerName, r => r");
            StringAssert.Contains(text, ".NotNull()");
            StringAssert.Contains(text, ".MaximumLength(100)");
            StringAssert.Contains(text, "Must(v => v == null || v > 0).WithErrorCode(\"CK_Orders_Quantity\")");
            StringAssert.Contains(text, "string.Equals(v.TrimEnd(' '), \"A\", StringComparison.OrdinalIgnoreCase) || string.Equals(v.TrimEnd(' '), \"I\", StringComparison.OrdinalIgnoreCase)");
            StringAssert.Contains(text, "Table(\"CK_Orders_Dates\", r => r.RuleFor(x => x.ShipDate)");
            StringAssert.Contains(text, ".Must((x, _) => x.ShipDate == null || x.ShipDate >= x.OrderDate)");
            StringAssert.Contains(text, "// CK_Orders_Legacy not translated, enforced by the database only:");
            StringAssert.Contains(text, "v >= new DateTime(1753, 1, 1)");
            Assert.DoesNotContain("x.Id,", text, "the identity column gets no rule");
        }

        [TestMethod]
        public void TableRuleGuardsOnlyTheColumnsThatCanBeNull()
        {
            var text = RuleSamples.Rules(RuleSamples.Orders(RuleSamples.Check("CK_Dates", "([ShipDate]>=[OrderDate])")));

            StringAssert.Contains(text, "x.ShipDate == null || x.ShipDate >= x.OrderDate");
            Assert.DoesNotContain("x.OrderDate == null", text, "OrderDate is NOT NULL");
        }

        [TestMethod]
        public void RulesOfAValueTypeColumnDoNotCompareItWithNull()
        {
            var table = RuleSamples.Orders(RuleSamples.Check("CK_Orders_Quantity", "([Quantity]>(0))", "Quantity"));
            table.Columns.Single(c => c.Name == "Quantity").IsNullable = false;

            StringAssert.Contains(RuleSamples.Rules(table), "Must(v => v > 0)");
        }

        [TestMethod]
        public void NumberLiteralsTakeTheColumnType()
        {
            var table = RuleSamples.Orders(RuleSamples.Check("CK_Price", "([Price]>(0.5))", "Price"));
            table.Columns.Add(RuleSamples.Col("Price", "decimal", "decimal", nullable: true));

            StringAssert.Contains(RuleSamples.Rules(table), "v > 0.5m");
        }

        [TestMethod]
        public void AnIntegerBeyondLongIsNotWrittenAsARuleSoTheFileStillCompiles()
        {
            var table = RuleSamples.Orders(RuleSamples.Check("CK_Qty", "([Quantity]<(99999999999999999999))", "Quantity"));

            var text = RuleSamples.Rules(table);
            Assert.DoesNotContain("99999999999999999999m", text);
            StringAssert.Contains(text, "CK_Qty");
        }

        [TestMethod]
        public void TrimmedLengthAndBitChecksAreWritten()
        {
            var table = RuleSamples.Orders(RuleSamples.Check("CK_Name", "(len(ltrim(rtrim([CustomerName])))>(0))", "CustomerName"));
            table.Columns.Add(RuleSamples.Col("Active", "bool", "bit"));
            table.CheckConstraints.Add(RuleSamples.Check("CK_Active", "([Active]=(1))", "Active"));

            var text = RuleSamples.Rules(table);
            StringAssert.Contains(text, "v == null || v.Trim(' ').Length > 0");
            StringAssert.Contains(text, "Must(v => v == true)");
        }

        [TestMethod]
        public void TableWithoutRulesWritesNoClass()
        {
            var table = new Table { Schema = "dbo", Name = "Tags", ClassName = "Tag", Columns = [RuleSamples.Col("Id", "int", "int", identity: true)] };

            Assert.DoesNotContain("CoreSchemaRules<", RuleSamples.Rules(table));
        }

        [TestMethod]
        public void StringsAreEscapedInTheGeneratedCode()
        {
            var table = RuleSamples.Orders(RuleSamples.Check("CK_Status", "([Status]='a\"b\\c')", "Status"));

            StringAssert.Contains(RuleSamples.Rules(table), "\"a\\\"b\\\\c\"");
        }

        [TestMethod]
        public void RulesNamespaceDefaultsToTheDomainAndCanBeChanged()
        {
            var table = RuleSamples.Orders();

            var same = RuleSamples.Rules(table);
            StringAssert.Contains(same, "namespace Api.Domain");
            Assert.DoesNotContain("using Api.Domain;", same);

            var other = RuleSamples.Rules(table, new GenerateCommand { Namespace = "Api.Domain", ValidationNamespace = "Api.Rules", Validation = true });
            StringAssert.Contains(other, "namespace Api.Rules");
            StringAssert.Contains(other, "using Api.Domain;");
        }
    }

    [TestClass]
    public class GeneratedFileHeaderTests
    {
        [TestMethod]
        public void EveryGeneratedCSharpFileSaysItIsGeneratedAndMustNotBeEdited()
        {
            var cmd = new GenerateCommand { Namespace = "Api.Domain", ConnectionString = "server=s;user id=u;pwd=Secret;Initial Catalog=Shop", ProviderName = "SqlServer", Validation = true };

            var domain = new CapturedOutput();
            new Generator(domain).Generate(cmd);
            var rules = RuleSamples.Rules(RuleSamples.Orders(), cmd);

            foreach (var text in new[] { domain.Text, rules })
            {
                StringAssert.StartsWith(text, "// <auto-generated />");
                StringAssert.Contains(text, "GENERATED CODE - DO NOT EDIT BY HAND");
                StringAssert.Contains(text, "lost the next time the generator runs");
                StringAssert.Contains(text, "Database: `Shop`");
                Assert.DoesNotContain("Secret", text);
            }

            StringAssert.Contains(domain.Text, "partial classes");
            StringAssert.Contains(rules, "Schema<XxxSchemaRules>");
        }

        [TestMethod]
        public void WithoutValidationNothingElseIsWritten()
        {
            var opened = new List<string>();
            var output = new CapturedOutput();
            new Generator(output) { OpenFile = path => { opened.Add(path); return new CapturedOutput(); } }.Generate(new GenerateCommand { Namespace = "Api.Domain" });

            Assert.AreEqual(0, opened.Count);
            Assert.DoesNotContain("SchemaRules", output.Text);
        }

        [TestMethod]
        [DataRow("Domain.cs", "Domain.Validation.cs")]
        [DataRow("./Data/Domain.cs", "./Data/Domain.Validation.cs")]
        public void RulesFileDefaultsToTheDomainFileName(string outputFile, string expected)
        {
            var command = new GenerateCommand { Validation = true };
            Program.DefaultValidationFile(new ProgramOptions { Output = "file", OutputFile = outputFile }, command);
            Assert.AreEqual(expected, command.ValidationOutputFile);

            var explicitName = new GenerateCommand { Validation = true, ValidationOutputFile = "Rules.cs" };
            Program.DefaultValidationFile(new ProgramOptions { Output = "file", OutputFile = outputFile }, explicitName);
            Assert.AreEqual("Rules.cs", explicitName.ValidationOutputFile);

            var console = new GenerateCommand { Validation = true };
            Program.DefaultValidationFile(new ProgramOptions { Output = "console", OutputFile = outputFile }, console);
            Assert.IsNull(console.ValidationOutputFile);
        }
    }
}
