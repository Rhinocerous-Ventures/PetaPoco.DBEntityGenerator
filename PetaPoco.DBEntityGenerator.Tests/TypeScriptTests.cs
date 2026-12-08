using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class TypeScriptTests
    {
        private sealed class Files
        {
            public Dictionary<string, CapturedOutput> Written { get; } = new Dictionary<string, CapturedOutput>();
            public List<string> Removed { get; } = new List<string>();
            public string this[string name] => Written[name].Text;

            public IOutput Open(string path)
            {
                var output = new CapturedOutput();
                Written[Path.GetFileName(path)] = output;
                return output;
            }
        }

        private static Files Generate(Table[] tables, TypeScriptConfig? config = null, bool nullable = false, bool sqlServer = true)
        {
            var cmd = new GenerateCommand { Namespace = "Api.Domain", Nullable = nullable, TrackModifiedColumns = true, TypeScript = config ?? new TypeScriptConfig { OutputDir = "out" } };
            var files = new Files();
            var generator = new Generator(new CapturedOutput()) { OpenFile = files.Open, RemoveFile = path => files.Removed.Add(Path.GetFileName(path)) };
            var list = new Tables();
            list.AddRange(tables);
            generator.WriteTypeScript(new GenerateContext { Command = cmd, SupportsRules = sqlServer }, list);
            return files;
        }

        private static Table Orders() => RuleSamples.Orders(
            RuleSamples.Check("CK_Orders_Quantity", "([Quantity]>(0))", "Quantity"),
            RuleSamples.Check("CK_Orders_Dates", "([ShipDate]>=[OrderDate])"),
            RuleSamples.Check("CK_Orders_Legacy", "([CustomerName] like 'A%')"));

        [TestMethod]
        public void ModelsKeepTheShapeOfTheExistingDomainFiles()
        {
            var text = Generate([Orders()])["domain.model.ts"];

            StringAssert.Contains(text, "export interface Record<T> {\n    modifiedColumns?: { [key: string]: boolean; };\n}");
            StringAssert.Contains(text, "export interface Order extends Record<Order> {\n    created: string;\n    customerName: string;\n");
            StringAssert.Contains(text, "    id: number;\n");
            StringAssert.Contains(text, "    quantity: number | null;\n");
            StringAssert.Contains(text, "    shipDate: string | null;\n");
        }

        [TestMethod]
        [DataRow("@class", "_class")]
        [DataRow("@string", "_string")]
        [DataRow("@1st", "_1st")]
        [DataRow("Order", "Order")]
        public void InterfaceNamesThatTypeScriptReservesAreMadeSafeEverywhere(string className, string expected)
        {
            var table = Orders();
            table.ClassName = className;
            var files = Generate([table]);

            StringAssert.Contains(files["domain.model.ts"], "export interface " + expected + " extends Record<" + expected + "> {");
            StringAssert.Contains(files["domain.schema.ts"], "\n  " + expected + ": {");
        }

        [TestMethod]
        public void ADefaultIsOnlyMarkedWhenTheGeneratedEntityApplies()
        {
            Table WithDefaults()
            {
                var table = Orders();
                table.Columns.First(c => c.Name == "CustomerName").DefaultSql = "('x')";
                table.Columns.First(c => c.Name == "Status").DefaultSql = "(newid())";
                return table;
            }

            string Schema(bool defaults)
            {
                var cmd = new GenerateCommand { Namespace = "Api.Domain", TrackModifiedColumns = true, DefaultsFromConstraints = defaults, TypeScript = new TypeScriptConfig { OutputDir = "out" } };
                var files = new Files();
                var generator = new Generator(new CapturedOutput()) { OpenFile = files.Open, RemoveFile = _ => { } };
                generator.WriteTypeScript(new GenerateContext { Command = cmd, SupportsRules = true }, [WithDefaults()]);
                return files["domain.schema.ts"];
            }

            Assert.DoesNotContain("hasDefault: true", Schema(false));
            var on = Schema(true);
            Assert.AreEqual(1, on.Split("hasDefault: true").Length - 1, "only the default ApplyDefaults reproduces; newid() is skipped");
            StringAssert.Contains(on, "customerName: {");
        }

        [TestMethod]
        public void NullableStringsFollowTheNullableOption()
        {
            Assert.Contains("    notes: string;\n", Generate([Orders()], nullable: false)["domain.model.ts"]);
            Assert.Contains("    notes: string | null;\n", Generate([Orders()], nullable: true)["domain.model.ts"]);
        }

        [TestMethod]
        public void PropertyCaseFollowsTheApiJsonByDefaultAndKeepsTheOldNamesOnRequest()
        {
            var table = new Table { Schema = "dbo", Name = "Cities", ClassName = "City", Columns = [RuleSamples.Col("CITY", "string", "nvarchar", max: 10), RuleSamples.Col("Id", "int", "int", identity: true)] };

            Assert.Contains("    city: string;", Generate([table])["domain.model.ts"]);
            Assert.Contains("    cITY: string;", Generate([table], new TypeScriptConfig { OutputDir = "out", PropertyCase = "FirstLetter" })["domain.model.ts"]);
            Assert.Contains("city: { type: 'string', maxLength: 10 }", Generate([table])["domain.schema.ts"], "the schema uses the same names as the model");
        }

        [TestMethod]
        public void ViewsGoToTheirOwnFileAndImportRecord()
        {
            var view = new Table { Schema = "dbo", Name = "OrderSummary", ClassName = "OrderSummary", IsView = true, Columns = [RuleSamples.Col("Total", "decimal", "decimal")] };
            var files = Generate([Orders(), view]);

            Assert.DoesNotContain("OrderSummary", files["domain.model.ts"]);
            StringAssert.Contains(files["domain-view.model.ts"], "import { Record } from './domain.model';");
            StringAssert.Contains(files["domain-view.model.ts"], "export interface OrderSummary extends Record<OrderSummary> {\n    total: number;\n}");
            Assert.DoesNotContain("export interface Record", files["domain-view.model.ts"]);
            Assert.DoesNotContain("OrderSummary", files["domain.schema.ts"], "a view cannot be written, so it has no form schema");
        }

        [TestMethod]
        public void NoViewsRemovesTheStaleViewFile()
        {
            Assert.Contains("domain-view.model.ts", Generate([Orders()]).Removed);
        }

        [TestMethod]
        public void AFailedSchemaReadWritesNoRulesAndNoTypeScript()
        {
            var files = new Files();
            var generator = new Generator(new CapturedOutput()) { OpenFile = files.Open };
            generator.Generate(new GenerateCommand { Namespace = "Api.Domain", Validation = true, TypeScript = new TypeScriptConfig { OutputDir = "out" } });

            Assert.IsTrue(generator.Failed);
            Assert.AreEqual(0, files.Written.Count);
        }

        [TestMethod]
        public void NoViewsMeansNoViewFile()
        {
            Assert.IsFalse(Generate([Orders()]).Written.ContainsKey("domain-view.model.ts"));
        }

        [TestMethod]
        public void SchemaCarriesColumnsAndTranslatedChecksAsData()
        {
            var text = Generate([Orders()])["domain.schema.ts"];

            StringAssert.Contains(text, "  Order: {\n    primaryKey: 'id',");
            StringAssert.Contains(text, "id: { type: 'integer', readOnly: true },");
            StringAssert.Contains(text, "customerName: { type: 'string', maxLength: 100 },");
            StringAssert.Contains(text, "created: { type: 'datetime', readOnly: true },");
            StringAssert.Contains(text, "quantity: { type: 'integer', nullable: true, checks: [{ name: 'CK_Orders_Quantity', description: 'quantity > 0', rule: { op: '>', left: { column: 'quantity' }, right: { value: 0 } } }] },");
            StringAssert.Contains(text, "{ name: 'CK_Orders_Dates', description: 'shipDate >= orderDate', rule: { op: '>=', left: { column: 'shipDate' }, right: { column: 'orderDate' } }, columns: ['shipDate', 'orderDate'] },");
            StringAssert.Contains(text, "serverOnly: ['CK_Orders_Legacy'],");
            StringAssert.Contains(text, "} as const;");
            StringAssert.Contains(text, "export type DomainEntityName = keyof typeof domainSchema;");
            Assert.DoesNotContain("like", text, "the definition of an untranslated check stays in the database");
        }

        [TestMethod]
        public void TextAndBitChecksUseTheirTypeScriptValues()
        {
            var table = RuleSamples.Orders(RuleSamples.Check("CK_Status", "([Status]='A' OR [Status]='I')", "Status"), RuleSamples.Check("CK_Active", "([Active]=(1))", "Active"));
            table.Columns.Add(RuleSamples.Col("Active", "bool", "bit"));

            var text = Generate([table])["domain.schema.ts"];
            StringAssert.Contains(text, "{ any: [{ op: '=', left: { column: 'status' }, right: { text: 'A' }, ignoreCase: true }, { op: '=', left: { column: 'status' }, right: { text: 'I' }, ignoreCase: true }] }");
            StringAssert.Contains(text, "right: { value: true }");
        }

        [TestMethod]
        public void EveryGeneratedTypeScriptFileSaysItIsGeneratedAndMustNotBeEdited()
        {
            var files = Generate([Orders(), new Table { Schema = "dbo", Name = "V", ClassName = "V", IsView = true, Columns = [RuleSamples.Col("A", "int", "int")] }]);

            Assert.AreEqual(4, files.Written.Count);
            foreach (var name in files.Written.Keys)
            {
                StringAssert.StartsWith(files[name], "// <auto-generated />", name);
                StringAssert.Contains(files[name], "GENERATED CODE - DO NOT EDIT BY HAND", name);
                StringAssert.Contains(files[name], "lost the next time the generator runs", name);
            }
        }

        [TestMethod]
        public void FormlyAdapterIsEmittedAndPointsAtTheSchemaFile()
        {
            var text = Generate([Orders()], new TypeScriptConfig { OutputDir = "out", SchemaFile = "orders.schema.ts" })["domain.formly.ts"];

            StringAssert.Contains(text, "from './orders.schema';");
            StringAssert.Contains(text, "export function fieldsFor(");
            StringAssert.Contains(text, "export function applyServerErrors(");
            StringAssert.Contains(text, "export const coreFormlyConfig");
        }

        [TestMethod]
        public void SchemaAndFormlyCanBeSwitchedOffAndAreSkippedOutsideSqlServer()
        {
            var modelsOnly = Generate([Orders()], new TypeScriptConfig { OutputDir = "out", Schema = false });
            CollectionAssert.AreEqual(new[] { "domain.model.ts" }, modelsOnly.Written.Keys.ToArray());

            var noFormly = Generate([Orders()], new TypeScriptConfig { OutputDir = "out", Formly = false });
            CollectionAssert.AreEquivalent(new[] { "domain.model.ts", "domain.schema.ts" }, noFormly.Written.Keys.ToArray());

            var other = Generate([Orders()], sqlServer: false);
            CollectionAssert.AreEqual(new[] { "domain.model.ts" }, other.Written.Keys.ToArray());
        }

        [TestMethod]
        public void FileNamesFromTheConfigAreUsedUnderTheOutputDirectory()
        {
            var opened = new List<string>();
            var generator = new Generator(new CapturedOutput()) { OpenFile = path => { opened.Add(path); return new CapturedOutput(); } };
            var cmd = new GenerateCommand { Namespace = "Api.Domain", TypeScript = new TypeScriptConfig { OutputDir = "../app/src/domain", ModelFile = "x.model.ts", Formly = false, Schema = false } };

            generator.WriteTypeScript(new GenerateContext { Command = cmd, SupportsRules = true }, new Tables { Orders() });

            CollectionAssert.AreEqual(new[] { Path.Combine("../app/src/domain", "x.model.ts") }, opened);
        }

        [TestMethod]
        public void TypeScriptSectionIsReadFromTheConfigFile()
        {
            var json = "{\"TypeScript\":{\"OutputDir\":\"./web\"}}";
            var cmd = Newtonsoft.Json.JsonConvert.DeserializeObject<GenerateCommand>(json)!;

            Assert.AreEqual("./web", cmd.TypeScript.OutputDir);
            Assert.AreEqual("domain.model.ts", cmd.TypeScript.ModelFile);
            Assert.AreEqual("domain-view.model.ts", cmd.TypeScript.ViewFile);
            Assert.IsTrue(cmd.TypeScript.Schema && cmd.TypeScript.Formly);
            Assert.AreEqual("Json", cmd.TypeScript.PropertyCase);
            Assert.IsNull(Newtonsoft.Json.JsonConvert.DeserializeObject<GenerateCommand>("{}")!.TypeScript);
        }
    }
}
