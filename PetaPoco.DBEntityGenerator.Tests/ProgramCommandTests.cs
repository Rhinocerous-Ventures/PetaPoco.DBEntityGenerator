using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PetaPoco.DBEntityGenerator.Tests
{
    [TestClass]
    public class ProgramCommandTests
    {
        private static string WriteConfig(string json)
        {
            var path = Path.Combine(Path.GetTempPath(), "petapoco-config-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, json);
            return path;
        }

        [TestMethod]
        public void WithAConfigFile_ANonEmptyConnectionStringAndProviderOnTheCommandLineWin()
        {
            var path = WriteConfig("""{ "ProviderName": "SqlServer", "ConnectionString": "Server=committed", "Namespace": "Api.Domain", "AuditColumns": {} }""");
            try
            {
                var command = Program.BuildCommand(new ProgramOptions { ConfigFile = path, ConnectionString = "Server=from-env", ProviderName = "SqlServer" });

                Assert.AreEqual("Server=from-env", command.ConnectionString);
                Assert.AreEqual("Api.Domain", command.Namespace, "everything else still comes from the file");
                Assert.IsNotNull(command.AuditColumns);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestMethod]
        public void WithAConfigFile_AnAbsentOrBlankOption_LeavesTheFileValues()
        {
            var path = WriteConfig("""{ "ProviderName": "SqlServer", "ConnectionString": "Server=file" }""");
            try
            {
                var command = Program.BuildCommand(new ProgramOptions { ConfigFile = path, ConnectionString = "  ", ProviderName = null });

                Assert.AreEqual("Server=file", command.ConnectionString);
                Assert.AreEqual("SqlServer", command.ProviderName);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestMethod]
        public void WithAConfigFileThatHoldsNoConnectionString_TheOptionSuppliesIt()
        {
            var path = WriteConfig("""{ "ProviderName": "SqlServer", "AuditColumns": {} }""");
            try
            {
                Assert.AreEqual("Server=env", Program.BuildCommand(new ProgramOptions { ConfigFile = path, ConnectionString = "Server=env" }).ConnectionString);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [TestMethod]
        public void WithoutAConfigFile_TheOptionsBuildTheCommand()
        {
            var command = Program.BuildCommand(new ProgramOptions { ConnectionString = "Server=x", ProviderName = "SqlServer", Namespace = "N", ExplicitColumns = true });

            Assert.AreEqual("Server=x", command.ConnectionString);
            Assert.AreEqual("N", command.Namespace);
        }
    }
}
