using System.Security.Cryptography;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace PetaPoco.DBEntityGenerator.Tests.Integration;

/// <summary>
/// The SQL Server container the integration tests run against. Reused between runs by default (only the first run pays the startup cost);
/// set <c>RHINO_TESTS_FRESH_DB=1</c> for a throwaway container. The SA password is random and never committed: reused containers keep it under the
/// user's local application data folder.
/// </summary>
public static class TestDatabase
{
    public const string DatabaseName = "GeneratorTests";
    private const string Image = "mcr.microsoft.com/mssql/server:2025-latest";
    private const string FreshDatabaseVariable = "RHINO_TESTS_FRESH_DB";

    private static MsSqlContainer? _container;
    private static SqlConnectionStringBuilder? _connection;

    private static bool UseFreshContainer => Environment.GetEnvironmentVariable(FreshDatabaseVariable) == "1";

    public static string ConnectionString => (_connection ?? throw new InvalidOperationException("The test database has not been started.")).ConnectionString;

    public static async Task StartAsync()
    {
        _container = new MsSqlBuilder(Image)
            .WithCreateParameterModifier(parameters => parameters.Platform = "linux/amd64")
            .WithPassword(UseFreshContainer ? GeneratePassword() : LoadOrCreatePassword())
            .WithReuse(!UseFreshContainer)
            .Build();
        await _container.StartAsync();

        var master = new SqlConnectionStringBuilder(_container.GetConnectionString()) { TrustServerCertificate = true, Encrypt = false };
        await using (var connection = new SqlConnection(master.ConnectionString))
        {
            await connection.OpenAsync();
            await using var create = connection.CreateCommand();
            create.CommandText = $"IF DB_ID('{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}]";
            await create.ExecuteNonQueryAsync();
        }

        _connection = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = DatabaseName };
        await ApplySchemaAsync();
    }

    public static async Task StopAsync()
    {
        if (_container is not null && UseFreshContainer) await _container.DisposeAsync();
    }

    public static async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ApplySchemaAsync()
    {
        using var stream = typeof(TestDatabase).Assembly.GetManifestResourceStream("PetaPoco.DBEntityGenerator.Tests.Integration.Schema.sql")!;
        var script = await new StreamReader(stream).ReadToEndAsync();

        await using var connection = await OpenAsync();
        foreach (var batch in System.Text.RegularExpressions.Regex.Split(script, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            await using var command = connection.CreateCommand();
            command.CommandText = batch;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static string LoadOrCreatePassword()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rhino.PetaPoco.DBEntityGenerator.Tests");
        var file = Path.Combine(directory, "sql-password.txt");
        if (File.Exists(file)) return File.ReadAllText(file).Trim();

        Directory.CreateDirectory(directory);
        var password = GeneratePassword();
        File.WriteAllText(file, password);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return password;
    }

    // The suffix guarantees SQL Server's complexity rules (upper, lower, digit, symbol).
    private static string GeneratePassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "aZ9!";
}

[TestClass]
public static class DatabaseFixture
{
    [AssemblyInitialize]
    public static async Task Initialize(TestContext _)
    {
        // Program.Main registers the provider names; a test that calls the generator directly has to do it itself.
        System.Data.Common.DbProviderFactories.RegisterFactory("SqlServer", Microsoft.Data.SqlClient.SqlClientFactory.Instance);
        await TestDatabase.StartAsync();
    }

    [AssemblyCleanup]
    public static async Task Cleanup() => await TestDatabase.StopAsync();
}
