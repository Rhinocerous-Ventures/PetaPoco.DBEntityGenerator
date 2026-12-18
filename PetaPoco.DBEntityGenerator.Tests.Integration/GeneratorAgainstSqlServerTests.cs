using Microsoft.Data.SqlClient;
using PetaPoco.DBEntityGenerator.SchemaReaders;
using PetaPoco.DBEntityGenerator.Validation;

namespace PetaPoco.DBEntityGenerator.Tests.Integration;

[TestClass]
public class GeneratorAgainstSqlServerTests
{
    private sealed class Capture : IOutput
    {
        public List<string> Lines { get; } = [];
        public string Text => string.Join("\n", Lines);
        public void WriteLine(string text) => Lines.Add(text);
        public void Dispose() { }
    }

    private static async Task<Tables> ReadSchemaAsync(bool readChecks)
    {
        await using var connection = await TestDatabase.OpenAsync();
        return new SqlServerSchemaReader { ReadCheckConstraints = readChecks }.ReadSchema(connection, SqlClientFactory.Instance);
    }

    private static async Task<Table> WidgetsAsync() => (await ReadSchemaAsync(true)).Single(t => t.Name == "Widgets");

    private static GenerateCommand Command() => new()
    {
        ProviderName = "SqlServer",
        ConnectionString = TestDatabase.ConnectionString,
        Namespace = "Api.Domain",
        IncludeViews = true,
        TrackModifiedColumns = true,
        Validation = true,
        TypeScript = new TypeScriptConfig { OutputDir = "out" }
    };

    [TestMethod]
    public async Task ReaderReadsLengthsCollationsAndOnlyEnabledChecks()
    {
        var table = await WidgetsAsync();
        Column Col(string name) => table.Columns.Single(c => c.Name == name);

        Assert.AreEqual(50, Col("Name").MaxLength);
        Assert.AreEqual(-1, Col("Notes").MaxLength);
        Assert.AreEqual("nvarchar", Col("Name").DataType);
        Assert.AreEqual(9, Col("Price").NumericPrecision);
        Assert.AreEqual(2, Col("Price").NumericScale);
        Assert.IsTrue(Col("Total").IsComputed);
        Assert.IsTrue(Col("Id").IsAutoIncrement);
        Assert.AreEqual("Latin1_General_CS_AS", Col("Label").Collation);
        Assert.IsNull(Col("Qty").Collation);

        var names = table.CheckConstraints.Select(c => c.Name).Order().ToList();
        CollectionAssert.DoesNotContain(names, "CK_Widgets_Disabled", "a disabled constraint is not enforced");
        CollectionAssert.Contains(names, "CK_Widgets_Dates");
        Assert.IsNull(table.CheckConstraints.Single(c => c.Name == "CK_Widgets_Dates").ColumnName, "table-level");
        Assert.AreEqual("Qty", table.CheckConstraints.Single(c => c.Name == "CK_Widgets_Qty").ColumnName);
    }

    [TestMethod]
    public async Task ChecksAreNotReadUnlessAsked()
    {
        var table = (await ReadSchemaAsync(false)).Single(t => t.Name == "Widgets");

        Assert.AreEqual(0, table.CheckConstraints.Count);
    }

    [TestMethod]
    public async Task EveryCheckTheDatabaseStoresIsTranslatedOrExplained()
    {
        var table = await WidgetsAsync();
        var plan = RulePlanner.Plan(new GenerateCommand { Namespace = "Api.Domain" }, table);

        // LIKE and an accent-insensitive collation are the two this translator does not reproduce.
        CollectionAssert.AreEquivalent(new[] { "CK_Widgets_Legacy", "CK_Widgets_Region" }, plan.Skipped.Select(s => s.Name).ToList(), string.Join("; ", plan.Skipped.Select(s => s.Name + ": " + s.Reason)));

        var translated = plan.Columns.SelectMany(c => c.Checks).Select(c => c.Name).Concat(plan.TableChecks.Select(t => t.Rule.Name)).Order().ToList();
        CollectionAssert.AreEqual(
            new[] { "CK_Widgets_Active", "CK_Widgets_Dates", "CK_Widgets_Label", "CK_Widgets_NameNotBlank", "CK_Widgets_Price", "CK_Widgets_Qty", "CK_Widgets_Reversed", "CK_Widgets_Status", "CK_Widgets_Temperature" },
            translated);
    }

    /// <summary>
    /// The point of the whole translator: for each value, the database accepts the row exactly when the translated rule does not say "definitely false".
    /// A rule stricter than the database would reject good data; a laxer one is only tolerable for several columns (see the table-level guard).
    /// </summary>
    [TestMethod]
    public async Task TranslatedChecksAgreeWithTheDatabaseOnEveryValue()
    {
        var table = await WidgetsAsync();
        var plan = RulePlanner.Plan(new GenerateCommand { Namespace = "Api.Domain" }, table);
        var checks = plan.Columns.SelectMany(c => c.Checks).Concat(plan.TableChecks.Select(t => t.Rule)).ToDictionary(c => c.Name);

        var samples = new (string Check, string[] Columns, object?[][] Rows)[]
        {
            ("CK_Widgets_Qty", ["Qty"], [[null], [-1], [0], [1], [100], [101]]),
            ("CK_Widgets_Status", ["Status"], [[null], ["A"], ["a"], ["I"], ["C"], ["x"], [""]]),
            ("CK_Widgets_Price", ["Price"], [[null], [-0.01m], [0m], [5.5m]]),
            ("CK_Widgets_Active", ["Active"], [[true], [false]]),
            ("CK_Widgets_Label", ["Label"], [[null], ["x"], ["X"], ["y"], ["x "]]),
            ("CK_Widgets_Temperature", ["Temperature"], [[null], [-41], [-40], [0]]),
            ("CK_Widgets_Reversed", ["Reversed"], [[null], [-1], [0], [1]]),
            ("CK_Widgets_NameNotBlank", ["Name"], [[" "], ["a"], ["  b  "], ["   "], ["\t"]]),
            ("CK_Widgets_Dates", ["StartDate", "EndDate"], [[D(2), null], [D(2), D(1)], [D(2), D(2)], [D(2), D(3)]]),
        };

        var failures = new List<string>();
        foreach (var (checkName, columns, rows) in samples)
        {
            var rule = checks[checkName];
            foreach (var row in rows)
            {
                var values = columns.Zip(row, (c, v) => (c, v)).ToDictionary(p => p.c, p => p.v);
                var accepted = await DatabaseAcceptsAsync(values);
                var result = Evaluate(rule.Predicate, values, table);
                var rulePasses = result != false;

                // A table-level rule may be laxer (it skips a row with a NULL), never stricter.
                var tableLevel = columns.Length > 1;
                var agrees = tableLevel ? !(accepted && !rulePasses) : accepted == rulePasses;
                if (!agrees) failures.Add($"{checkName} {string.Join(", ", row.Select(v => v ?? "NULL"))}: database {(accepted ? "accepts" : "rejects")}, rule {(rulePasses ? "passes" : "fails")}");
            }
        }

        Assert.AreEqual(0, failures.Count, string.Join("\n", failures));
    }

    private static bool? Combine(IEnumerable<bool?> results, bool decisive, bool otherwise)
    {
        var list = results.ToList();
        if (list.Contains(decisive)) return decisive;
        return list.Contains(null) ? null : otherwise;
    }

    private static DateTime D(int day) => new(2024, 1, day, 0, 0, 0, DateTimeKind.Unspecified);

    private static async Task<bool> DatabaseAcceptsAsync(Dictionary<string, object?> values)
    {
        var all = new Dictionary<string, object?> { ["Name"] = "ok", ["StartDate"] = D(1) };
        foreach (var (key, value) in values) all[key] = value;

        await using var connection = await TestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT dbo.Widgets ({string.Join(", ", all.Keys)}) VALUES ({string.Join(", ", all.Keys.Select(k => "@" + k))})";
        foreach (var (key, value) in all) command.Parameters.AddWithValue("@" + key, value ?? DBNull.Value);

        try
        {
            await command.ExecuteNonQueryAsync();
            return true;
        }
        catch (SqlException ex) when (ex.Number == 547)
        {
            return false;
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }

    // --- an independent reading of the rule model, with SQL's three-valued logic ---

    private static bool? Evaluate(ICheckPredicate predicate, Dictionary<string, object?> row, Table table)
    {
        switch (predicate)
        {
            case JunctionPredicate { IsAnd: true } and:
                var results = and.Items.Select(i => Evaluate(i, row, table)).ToList();
                return Combine(results, false, true);
            case JunctionPredicate or:
                var anyResults = or.Items.Select(i => Evaluate(i, row, table)).ToList();
                return Combine(anyResults, true, false);
            case NotPredicate not:
                return Evaluate(not.Inner, row, table) is { } inner ? !inner : null;
            default:
                return Compare((ComparisonPredicate)predicate, row, table);
        }
    }

    private static bool? Compare(ComparisonPredicate cmp, Dictionary<string, object?> row, Table table)
    {
        var left = Value(cmp.Left, row, table, cmp.Right);
        var right = Value(cmp.Right, row, table, cmp.Left);
        if (left is null || right is null) return null;

        int order;
        if (left is string a && right is string b)
        {
            order = string.Compare(a.TrimEnd(' '), b.TrimEnd(' '), cmp.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        else if (left is bool x && right is bool y)
        {
            order = x.CompareTo(y);
        }
        else if (left is DateTime d1 && right is DateTime d2)
        {
            order = d1.CompareTo(d2);
        }
        else
        {
            order = Convert.ToDecimal(left).CompareTo(Convert.ToDecimal(right));
        }

        return cmp.Op switch
        {
            CompareOp.Eq => order == 0,
            CompareOp.Ne => order != 0,
            CompareOp.Gt => order > 0,
            CompareOp.Ge => order >= 0,
            CompareOp.Lt => order < 0,
            _ => order <= 0
        };
    }

    private static object? Value(Operand operand, Dictionary<string, object?> row, Table table, Operand other)
    {
        switch (operand.Kind)
        {
            case OperandKind.Text:
                return operand.Literal;
            case OperandKind.Number:
                var isBit = other.Kind == OperandKind.Column && table.Columns.Single(c => c.Name == other.Column).PropertyType == "bool";
                return isBit ? operand.Literal == "1" : decimal.Parse(operand.Literal, System.Globalization.CultureInfo.InvariantCulture);
            case OperandKind.Length:
                var text = row.GetValueOrDefault(operand.Column) as string;
                if (text is null) return null;
                text = text.TrimEnd(' ');
                return (decimal)(operand.TrimLeading ? text.TrimStart(' ') : text).Length;
            default:
                return row.GetValueOrDefault(operand.Column);
        }
    }

    // --- facts about SQL Server the generated rules rely on ---

    [TestMethod]
    public async Task DatetimeRejectsDatesBefore1753AndSmalldatetimeAfter2079()
    {
        Assert.IsTrue(await InsertAsync(new() { ["LegacyDate"] = new DateTime(1753, 1, 1, 0, 0, 0, DateTimeKind.Unspecified) }));
        Assert.IsFalse(await InsertAsync(new() { ["LegacyDate"] = new DateTime(1752, 12, 31, 0, 0, 0, DateTimeKind.Unspecified) }, expectError: 242));
        Assert.IsTrue(await InsertAsync(new() { ["SmallDate"] = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified) }));
        Assert.IsFalse(await InsertAsync(new() { ["SmallDate"] = new DateTime(1899, 12, 31, 0, 0, 0, DateTimeKind.Unspecified) }, expectError: 242));
        Assert.IsFalse(await InsertAsync(new() { ["SmallDate"] = new DateTime(2079, 6, 7, 0, 0, 0, DateTimeKind.Unspecified) }, expectError: 242));
    }

    [TestMethod]
    public async Task TooLongTextIsRejectedAndTrailingSpacesAreTrimmedNotCounted()
    {
        Assert.IsTrue(await InsertAsync(new() { ["Name"] = new string('a', 50) }));
        Assert.IsFalse(await InsertAsync(new() { ["Name"] = new string('a', 51) }, expectError: 2628));

        // Documented in AGENTS.md: SQL Server trims trailing spaces silently, while the generated MaximumLength counts them.
        Assert.IsTrue(await InsertAsync(new() { ["Name"] = "a" + new string(' ', 60) }));
    }

    // datetime2 on the wire, so the client does not refuse a date the server should judge (datetime and smalldatetime columns convert it).
    private static SqlParameter Parameter(string name, object? value) =>
        value is DateTime date ? new SqlParameter("@" + name, System.Data.SqlDbType.DateTime2) { Value = date } : new SqlParameter("@" + name, value ?? DBNull.Value);

    private static async Task<bool> InsertAsync(Dictionary<string, object?> values, int? expectError = null)
    {
        var all = new Dictionary<string, object?> { ["Name"] = "ok", ["StartDate"] = D(1) };
        foreach (var (key, value) in values) all[key] = value;

        await using var connection = await TestDatabase.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT dbo.Widgets ({string.Join(", ", all.Keys)}) VALUES ({string.Join(", ", all.Keys.Select(k => "@" + k))})";
        foreach (var (key, value) in all) command.Parameters.Add(Parameter(key, value));

        try
        {
            await command.ExecuteNonQueryAsync();
            return true;
        }
        catch (SqlException ex) when (expectError is not null && ex.Number == expectError)
        {
            return false;
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }

    // --- a whole run against the real database ---

    [TestMethod]
    public async Task GeneratingFromTheDatabaseWritesTheDomainRulesAndTypeScript()
    {
        var domain = new Capture();
        var files = new Dictionary<string, Capture>();
        var generator = new Generator(domain)
        {
            OpenFile = path => files[Path.GetFileName(path)] = new Capture()
        };

        await Task.Run(() => generator.Generate(Command()));

        StringAssert.Contains(domain.Text, "public partial class Widget");
        StringAssert.Contains(domain.Text, "GENERATED CODE - DO NOT EDIT BY HAND");
        Assert.DoesNotContain(TestDatabase.ConnectionString.Split("Password=")[1].Split(';')[0], domain.Text, "the password must never reach a generated file");

        CollectionAssert.AreEquivalent(new[] { "domain.model.ts", "domain-view.model.ts", "domain.schema.ts", "domain.formly.ts" }, files.Keys.ToList());

        var rules = files["domain.model.ts"].Text;
        StringAssert.Contains(rules, "export interface Widget extends Record<Widget> {");
        StringAssert.Contains(files["domain-view.model.ts"].Text, "export interface WidgetName extends Record<WidgetName> {");

        var schema = files["domain.schema.ts"].Text;
        StringAssert.Contains(schema, "id: { type: 'integer', readOnly: true }");
        StringAssert.Contains(schema, "total: { type: 'integer', nullable: true, readOnly: true }");
        StringAssert.Contains(schema, "price: { type: 'number', nullable: true, precision: 9, scale: 2,");
        StringAssert.Contains(schema, "serverOnly: ['CK_Widgets_Legacy', 'CK_Widgets_Region']");
        Assert.DoesNotContain("CK_Widgets_Disabled", schema);
        StringAssert.Contains(schema, "name: 'CK_Widgets_Dates'");
    }

    [TestMethod]
    public async Task TheRulesFileIsWrittenBesideTheDomainWhenAPathIsGiven()
    {
        var domain = new Capture();
        var files = new Dictionary<string, Capture>();
        var generator = new Generator(domain) { OpenFile = path => files[path] = new Capture() };
        var command = Command();
        command.TypeScript = null;
        command.ValidationOutputFile = "Domain.Validation.cs";

        await Task.Run(() => generator.Generate(command));

        var rules = files["Domain.Validation.cs"].Text;
        StringAssert.Contains(rules, "public sealed class WidgetSchemaRules : CoreSchemaRules<Widget>");
        StringAssert.Contains(rules, ".MaximumLength(50)");
        StringAssert.Contains(rules, "Table(\"CK_Widgets_Dates\"");
        StringAssert.Contains(rules, "// CK_Widgets_Legacy not translated, enforced by the database only:");
        StringAssert.Contains(rules, "// CK_Widgets_Region not translated");
        Assert.DoesNotContain("x.Id,", rules, "identity column");
        Assert.DoesNotContain("x.Total", rules, "computed column");
        Assert.DoesNotContain("x.RowVer", rules, "rowversion");
        Assert.DoesNotContain("x.Created", rules, "audit column");
        StringAssert.Contains(rules, "GENERATED CODE - DO NOT EDIT BY HAND");
    }

    [TestMethod]
    public async Task ACompressedVarbinaryIsAStringAndAComputedColumnAResultColumn()
    {
        var domain = new Capture();
        var files = new Dictionary<string, Capture>();
        var generator = new Generator(domain) { OpenFile = path => files[Path.GetFileName(path)] = new Capture() };
        var command = Command();
        command.ValidationOutputFile = "Domain.Validation.cs";
        command.Tables["dbo.Widgets"].Columns["Payload"] = new GenerateColumnCommand { Compressed = true };
        command.Tables["dbo.Widgets"].Columns["Thumb"] = new GenerateColumnCommand { Compressed = true };

        await Task.Run(() => generator.Generate(command));

        var text = domain.Text;
        StringAssert.Contains(text, "        [Column]\n        [Rhino.Lib.Core.Compression.CoreCompressed]\n        public string Payload");
        StringAssert.Contains(text, "// compressed: Thumb is binary, not varbinary, so it is not compressed");
        StringAssert.Contains(text, "public byte[] Thumb");
        StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes)]\n        public int? Total");
        StringAssert.Contains(text, "        [ResultColumn(IncludeInAutoSelect.Yes)]\n        public byte[] RowVer", "rowversion is never written");
        Assert.DoesNotContain("CoreRowVersion", text, "concurrency is opt-in");
        Assert.DoesNotContain("x.Payload", files["Domain.Validation.cs"].Text, "no length rule from the compressed bytes");
        StringAssert.Contains(files["domain.model.ts"].Text, "payload: string;");
        StringAssert.Contains(files["domain.schema.ts"].Text, "payload: { type: 'string', nullable: true }");
    }

    [TestMethod]
    public async Task RowVersionConcurrency_MarksTheRowversionColumn()
    {
        var domain = new Capture();
        var generator = new Generator(domain) { OpenFile = _ => new Capture() };
        var command = Command();
        command.RowVersionConcurrency = true;

        await Task.Run(() => generator.Generate(command));

        StringAssert.Contains(domain.Text, "        [ResultColumn(IncludeInAutoSelect.Yes)]\n        [Rhino.Lib.Core.Concurrency.CoreRowVersion]\n        public byte[] RowVer");
    }
}
