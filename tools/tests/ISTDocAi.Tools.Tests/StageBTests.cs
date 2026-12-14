using NUnit.Framework;
using Assert = ISTDocAi.Tools.Tests.PortAssert;
using ISTDocAi.DevSetup;
using ISTDocAi.OperatorTool;
using ISTDocAi.Provisioning;
using ISTDocAi.Application.Common.Interfaces.DocAi.Persistence;
using ISTDocAi.Infrastructure.Services.DocAi.Intake;
using ISTDocAi.Infrastructure.Services.DocAi.Secrets;
using ISTDocAi.Infrastructure.Configuration.DocAi;
using ISTDocAi.Domain.Dtos.DocAi;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Tools.Tests.Provisioning;

public sealed class StageBCliTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [TestCase("prepare", "--unknown")]
    [TestCase("prepare", "--pairing-code")]
    [TestCase("prepare", "--path")]
    public void Unknown_or_incomplete_arguments_refused(string command, string option) => Assert.Throws<CliRefusal>(() => CliArguments.Parse([command, option], true));
    [Test]
    public void Help_and_yes_are_explicit_and_yes_does_not_skip_validation()
    {
        Assert.True(CliArguments.Parse(["--help"], true).Help);
        Assert.True(CliArguments.Parse(["apply", "--help"], false).Help);
        Assert.True(CliArguments.Parse(["prepare", "--yes"], true).Yes);
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["prepare", "--yes", "--path", "C:\\test"], true));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["status", "--pages", "10", "--yes"], false));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["apply", "--pairing-code", "secret"], false));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["apply", "--pages", "1", "--pages", "2"], false));
    }
    [Test]
    public void Hidden_pasted_characters_and_backspace_are_not_echoed()
    {
        var console = new FakeConsole("abc\bD\r");
        Assert.Equal("abD", CliPrompts.Hidden(console)); Assert.Equal(Environment.NewLine, console.Output.ToString());
        console = new FakeConsole("abc\bD\r");
        Assert.Equal("abD", CliPrompts.Password(console, "PFX password"));
        const string erase = "\b \b";
        Assert.Equal("PFX password (visible while you type): abc" + erase + "D" + erase + erase + erase + "********" + Environment.NewLine, console.Output.ToString());
        console = new FakeConsole(new string('x', 70) + "\r");
        Assert.Equal(new string('x', 70), CliPrompts.Password(console, "PFX password"));
        Assert.Contains(new string('x', 60) + new string('*', 10) + erase, console.Output.ToString());
    }
    [Test]
    public void Prompt_defaults_and_cancellation()
    {
        var console = new FakeConsole("") { Line = "" };
        Assert.Equal("default", CliPrompts.Ask(console, "Name", "default"));
        Assert.Throws<CliCancelled>(() => CliPrompts.Confirm(console, false));
        CliPrompts.Confirm(console, true);
    }
    internal sealed class FakeConsole(string keys) : IProvisionConsole
    {
        private int index;
        public string? Line { get; init; }
        public StringBuilder Output { get; } = new();
        public string? ReadLine() => Line;
        public ConsoleKeyInfo ReadKey()
        {
            var character = keys[index++];
            return new(character, character switch { '\r' => ConsoleKey.Enter, '\b' => ConsoleKey.Backspace, _ => ConsoleKey.A }, false, false, false);
        }
        public void Write(string text) => Output.Append(text);
        public void WriteLine(string text) => Output.AppendLine(text);
    }
}
public sealed class StageBDiscoveryTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [TestCase("ApplicationPoolIdentity", "IIS AppPool\\Pool")]
    [TestCase("NetworkService", "NT AUTHORITY\\NETWORK SERVICE")]
    [TestCase("LocalService", "NT AUTHORITY\\LOCAL SERVICE")]
    [TestCase("LocalSystem", "NT AUTHORITY\\SYSTEM")]
    [TestCase("SpecificUser", "DOMAIN\\Service")]
    [TestCase("4", "IIS AppPool\\Pool")]
    [TestCase("3", "DOMAIN\\Service")]
    public void Xml_parses_identity_without_retaining_password(string identity, string expected)
    {
        var result = IisDiscovery.Parse("<appcmd><APP APP.NAME='Site/App' APPPOOL.NAME='Pool'/></appcmd>",
            "<appcmd><VDIR VDIR.NAME='Site/App/' physicalPath='%SystemRoot%\\Example'/></appcmd>",
            $"<appcmd><APPPOOL APPPOOL.NAME='Pool'><add><processModel identityType='{identity}' userName='DOMAIN\\Service' password='NEVER-RETAIN'/></add></APPPOOL></appcmd>",
            "<appcmd><SITE SITE.NAME='Site' bindings='http/*:80:,https/*:443:kit.example'/></appcmd>").Single();
        Assert.Equal(expected, IisDiscovery.RequireAccount(result).Account);
        Assert.Equal(Environment.ExpandEnvironmentVariables("%SystemRoot%\\Example"), result.Folder);
        Assert.Equal("https://kit.example/App/api/DocAi/Webhook", result.Callback);
        Assert.DoesNotContain("NEVER-RETAIN", result.ToString());
    }
    [TestCase("https/*:8443:kit.example", "/App", "https://kit.example:8443/App/api/DocAi/Webhook")]
    [TestCase("https/*:443:kit.example", "/", "https://kit.example/api/DocAi/Webhook")]
    [TestCase("http/*:80:kit.example,https/*:443:", "/App", null)]
    public void Callback_suggestions(string bindings, string app, string? expected) => Assert.Equal(expected, IisDiscovery.Callback(bindings, app));
    [TestCase("<configuration><appSettings file='APP_DATA/DOCAI.SECRETS.CONFIG'/></configuration>", true)]
    [TestCase("<configuration><appSettings FILE='App_Data\\docai.secrets.config'/></configuration>", true)]
    [TestCase("<configuration><appSettings file='other.config'/></configuration>", false)]
    public void Kit_reference_attribute_variants(string xml, bool expected) => Assert.Equal(expected, IisDiscovery.KitConfig(xml));
    [Test]
    public void Dtd_refused() => Assert.Throws<XmlException>(() => IisDiscovery.KitConfig("<!DOCTYPE configuration [<!ENTITY x 'bad'>]><configuration/>"));
    [Test]
    public void Status_listing_failure_explains_elevation([Values] bool kit, [Values("app", "vdir", "apppool")] string failedList)
    {
        var args = CliArguments.Parse(["status"], kit);
        var error = Assert.Throws<CliEnvironment>(() => IisDiscovery.Select(args, kit, new StageBCliTests.FakeConsole(""),
            command => command[1] == failedList ? throw new CliEnvironment("IIS command failed. Check IIS configuration and permissions.") : "<appcmd/>",
            () => false));
        Assert.Equal("status needs an administrator terminal: it lists IIS applications and reads protected files.", error.Message);
    }
    [TestCase(true, "IIS command failed. Check IIS configuration and permissions.")]
    [TestCase(false, "IIS appcmd is missing. Install IIS management tools or use --path with --pool-account.")]
    public void Status_preserves_specific_or_elevated_IIS_errors(bool elevated, string message)
    {
        var args = CliArguments.Parse(["status"], true);
        var error = Assert.Throws<CliEnvironment>(() => IisDiscovery.Select(args, true, new StageBCliTests.FakeConsole(""),
            _ => throw new CliEnvironment(message), () => elevated));
        Assert.Equal(message, error.Message);
    }
    [Test, Category("Machine")]
    public void Candidate_checks_only_sample_temp_config()
    {
        var folder = Path.Combine(Path.GetTempPath(), "docai-candidate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.False(IisDiscovery.Candidate(folder, true));
            File.WriteAllText(Path.Combine(folder, "Web.config"), "<configuration><appSettings file='App_Data\\docai.secrets.config'/></configuration>");
            Assert.True(IisDiscovery.Candidate(folder, true));
            File.WriteAllText(Path.Combine(folder, "Web.config"), "<!DOCTYPE configuration><configuration/>");
            Assert.False(IisDiscovery.Candidate(folder, true));
        }
        finally { Directory.Delete(folder, true); }
    }
}
public sealed class StageBStatusTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    private const string AdminMessage = "status needs an administrator terminal: it lists IIS applications and reads protected files.";
    private const string DeniedDetails = "DO-NOT-PRINT";
    private const string KitSecrets = "docai.secrets.config";
    private const string PrimarySettings = "appsettings.json";
    private const string ProductionSettings = "appsettings.Production.json";
    private const string WebhookSecrets = "webhook-secrets.json";
    private DirectoryInfo folder = null!;

    [SetUp]
    public void CreateFolder() => folder = Directory.CreateTempSubdirectory("docai-status-");

    [TearDown]
    public void RemoveFolder() => folder.Delete(true);

    [Test]
    public async Task Status_with_unrecognized_path_explains_elevation_only_when_unelevated([Values] bool kit, [Values] bool elevated)
    {
        var console = new StageBCliTests.FakeConsole("");
        var code = await ProvisionRunner.Run(StatusArguments(Path.Combine(folder.FullName, "unrecognized")), kit, console, new StatusEnvironment(elevated));
        Assert.Equal(elevated ? 1 : 2, code);
        Assert.StartsWith(elevated ? "Wrong application folder. Select the installed application." : AdminMessage, console.Output.ToString());
    }

    [TestCase(KitSecrets, false)]
    [TestCase(PrimarySettings, false)]
    [TestCase(ProductionSettings, false)]
    [TestCase(WebhookSecrets, false)]
    [TestCase(KitSecrets, true)]
    [TestCase(PrimarySettings, true)]
    [TestCase(ProductionSettings, true)]
    [TestCase(WebhookSecrets, true)]
    public async Task Status_handles_denied_file_reads_without_disclosing_details(string fileName, bool elevated)
    {
        var kit = fileName == KitSecrets;
        CreateCandidate(kit);
        var deniedPath = kit ? Path.Combine(folder.FullName, "App_Data", fileName) : Path.Combine(folder.FullName, fileName);
        if (elevated)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(deniedPath)!);
            File.WriteAllText(deniedPath, DeniedDetails);
        }
        var console = new StageBCliTests.FakeConsole("");
        var code = await ProvisionRunner.Run(StatusArguments(folder.FullName), kit, console, new StatusEnvironment(elevated, deniedPath));
        var output = console.Output.ToString();
        Assert.Equal(elevated && kit ? 1 : 2, code);
        var expected = !elevated ? AdminMessage : kit ? "Could not load kit secrets; contents suppressed." : "Run from an administrator terminal.";
        Assert.Contains(expected, output);
        Assert.DoesNotContain(DeniedDetails, output);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Readable_application_with_no_secrets_can_show_status_without_elevation(bool kit)
    {
        CreateCandidate(kit);
        var console = new StageBCliTests.FakeConsole("");
        Assert.Equal(0, await ProvisionRunner.Run(StatusArguments(folder.FullName), kit, console, new StatusEnvironment(false)));
        var output = console.Output.ToString();
        Assert.Contains(kit ? "not provisioned" : "Protected file exists: no", output);
        Assert.DoesNotContain(AdminMessage, output);
    }

    private static string[] StatusArguments(string path) => ["status", "--path", path, "--pool-account", "IIS AppPool\\Test"];

    private void CreateCandidate(bool kit)
    {
        if (kit)
        {
            File.WriteAllText(Path.Combine(folder.FullName, "Web.config"), "<configuration><appSettings file='App_Data/docai.secrets.config'/></configuration>");
        }
        else
        {
            File.WriteAllText(Path.Combine(folder.FullName, IisDiscovery.ServiceAssemblyFileName), "");
            var config = JsonSerializer.Serialize(new { DocAi = new { Secrets = new { ProtectedFile = new { Path = Path.Combine(folder.FullName, WebhookSecrets) } } } });
            File.WriteAllText(Path.Combine(folder.FullName, PrimarySettings), config);
        }
    }

    private sealed class StatusEnvironment(bool elevated, string? deniedPath = null) : ProvisionEnvironment
    {
        public override bool Elevated => elevated;
        public override string Read(string path) => path == deniedPath ? throw new UnauthorizedAccessException(DeniedDetails) : base.Read(path);
        public override byte[] ReadBytes(string path) => path == deniedPath ? throw new UnauthorizedAccessException(DeniedDetails) : base.ReadBytes(path);
    }
}
public sealed class StageBConfigurationTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [Test]
    public void Defaults_and_overlay()
    {
        var defaults = ServerConfiguration.Resolve("{}", null, "C:\\ProgramData");
        Assert.Equal("ProtectedFile", defaults.Provider);
        Assert.Equal("C:\\ProgramData\\DocAi\\secrets\\webhook-secrets.json", defaults.Path);
        Assert.False(defaults.WebhooksEnabled);
        var config = ServerConfiguration.Resolve("{\"DocAi\":{\"Secrets\":{\"ProtectedFile\":{\"Path\":\"C:\\\\old.json\"}}},\"Webhooks\":{\"Enabled\":true}}",
            "{\"DocAi\":{\"Secrets\":{\"ProtectedFile\":{\"Path\":\"C:\\\\new.json\"}}},\"Webhooks\":{\"Enabled\":false}}");
        Assert.Equal("C:\\new.json", config.Path); Assert.False(config.WebhooksEnabled);
    }
    [TestCase("{\"DocAi\":{\"Secrets\":{\"Provider\":\"KeyVault\"}}}")]
    [TestCase("{\"DocAi\":{\"Secrets\":{\"ProtectedFile\":{\"Path\":\"relative.json\"}}}}")]
    public void Unsupported_configuration_refused(string json) => Assert.Throws<CliRefusal>(() => ServerConfiguration.Resolve(json, null));
    [TestCase("Server=example;Database=company", "Optional")]
    [TestCase("Server=example;Encrypt=True", "Mandatory")]
    [TestCase("Server=example;Encrypt=Strict", "Strict")]
    [TestCase("Server=example;Encrypt=False", "Optional")]
    public void Encrypt_preserved_or_optional_and_timeout_short(string original, string encrypt)
    {
        var result = new SqlConnectionStringBuilder(CompanyIdentityCheck.AdjustConnectionString(original));
        Assert.Equal(SqlConnectionEncryptOption.Parse(encrypt), result.Encrypt); Assert.Equal(10, result.ConnectTimeout); Assert.False(result.IntegratedSecurity);
    }
    [TestCase("FWD-UNF", true)]
    [TestCase(null, false)]
    [TestCase("FWD-OTHER", false)]
    public void Company_identity_decisions_without_SQL(string? code, bool allowed)
    {
        var result = CompanyIdentityCheck.Check("<configuration><connectionStrings><add name='connectionstring' connectionString='Server=example;Password=DO-NOT-PRINT;User ID=sqluser'/></connectionStrings></configuration>",
            "FWD", "UNF", (connection, product) =>
            {
                Assert.Equal("FWD", product); Assert.Equal("DO-NOT-PRINT", new SqlConnectionStringBuilder(connection).Password);
                return new("company", "Company", code);
            });
        Assert.Equal(allowed, result.Allowed); Assert.DoesNotContain("DO-NOT-PRINT", result.Message);
    }
    [Test]
    public void Connection_failure_warns_without_exception_text()
    {
        var result = CompanyIdentityCheck.Check("<configuration><connectionStrings><add name='ConnectionString' connectionString='Server=example'/></connectionStrings></configuration>",
            "FWD", "UNF", (_, _) => throw new InvalidOperationException("DO-NOT-PRINT"));
        Assert.True(result.Allowed); Assert.Contains("WARNING", result.Message); Assert.DoesNotContain("DO-NOT-PRINT", result.Message);
    }
}
public sealed class StageBCatalogTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [TestCase(200, "{\"Value\":{\"ConsumerCode\":\"FWD-UNF\",\"Items\":[],\"AutoDetect\":[]},\"IsSuccess\":true,\"IsFailure\":false}", true, 0)]
    [TestCase(200, "{\"Value\":{\"ConsumerCode\":\"FWD-OTHER\"},\"IsSuccess\":true}", false, 1)]
    [TestCase(200, "{\"Value\":{\"ConsumerCode\":\"fwd-unf\"},\"IsSuccess\":true}", false, 1)]
    [TestCase(401, "DO-NOT-PRINT", false, 1)]
    [TestCase(403, "DO-NOT-PRINT", false, 1)]
    [TestCase(500, "DO-NOT-PRINT", false, 2)]
    public async Task Catalog_checks_status_and_exact_consumer(int status, string body, bool accepted, int exit)
    {
        using var client = new HttpClient(new Handler(status, body));
        var result = await CatalogCheck.Verify(client, "https://docai.example/", "DO-NOT-PRINT", "FWD-UNF");
        Assert.Equal(accepted, result.Accepted); Assert.Equal(exit, result.ExitCode); Assert.DoesNotContain("DO-NOT-PRINT", result.Message);
    }
    // KitContractFixtureTests proves that the real service returns exactly this recorded response.
    [TestCase("TEST", 0, "DocAi consumer verified.")]
    [TestCase("OTHER", 1, "DocAi consumer code differs.")]
    public async Task Kit_activation_reads_the_recorded_service_response(string consumer, int exit, string message)
    {
        using var recorded = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ContractFixtures", "catalog.json")));
        using var client = new HttpClient(new Handler(recorded.RootElement.GetProperty("status").GetInt32(), recorded.RootElement.GetProperty("bodyText").GetString()!));
        var result = await CatalogCheck.Verify(client, "https://docai.example/", "DO-NOT-PRINT", consumer);
        Assert.Equal(exit == 0, result.Accepted); Assert.Equal(exit, result.ExitCode); Assert.Contains(message, result.Message);
    }
    [TestCase("malformed DO-NOT-PRINT")]
    [TestCase("[]")]
    [TestCase("{}")]
    [TestCase("{\"consumerCode\":\"FWD-UNF\"}")]
    [TestCase("{\"Value\":{\"ConsumerCode\":\"FWD-UNF\"}}")]
    [TestCase("{\"Value\":{\"ConsumerCode\":\"FWD-UNF\"},\"IsSuccess\":false}")]
    [TestCase("{\"Value\":{\"ConsumerCode\":\"FWD-UNF\"},\"IsSuccess\":\"true\"}")]
    [TestCase("{\"Value\":{\"ConsumerCode\":\"FWD-UNF\"},\"isSuccess\":true}")]
    [TestCase("{\"IsSuccess\":true}")]
    [TestCase("{\"IsSuccess\":true,\"Value\":null}")]
    [TestCase("{\"IsSuccess\":true,\"Value\":[]}")]
    [TestCase("{\"IsSuccess\":true,\"value\":{\"ConsumerCode\":\"FWD-UNF\"}}")]
    [TestCase("{\"IsSuccess\":true,\"Value\":{}}")]
    [TestCase("{\"IsSuccess\":true,\"Value\":{\"ConsumerCode\":null}}")]
    [TestCase("{\"IsSuccess\":true,\"Value\":{\"ConsumerCode\":123}}")]
    [TestCase("{\"IsSuccess\":true,\"Value\":{\"consumerCode\":\"FWD-UNF\"}}")]
    public async Task Invalid_catalog_is_refused_without_response_details(string body)
    {
        using var client = new HttpClient(new Handler(200, body));
        var result = await CatalogCheck.Verify(client, "https://docai.example/", "DO-NOT-PRINT", "FWD-UNF");
        Assert.False(result.Accepted);
        Assert.Equal(2, result.ExitCode);
        Assert.Equal("Invalid catalog response. Ask the DocAi administrator to check the service version.", result.Message);
    }
    private sealed class Handler(int status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://docai.example/api/v2/catalog", request.RequestUri!.AbsoluteUri);
            Assert.Equal("DO-NOT-PRINT", request.Headers.GetValues("X-Api-Key").Single());
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
        }
    }
}
public sealed class StageBSqlWriterTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [Test]
    public void Encoding_has_BOM_and_exact_comparison()
    {
        var bytes = SqlOutputWriter.Encode("-- ????");
        Assert.Equal(new byte[] { 239, 187, 191 }, bytes[..3]);
        Assert.True(SqlOutputWriter.Identical(bytes, "-- ????")); Assert.False(SqlOutputWriter.Identical(bytes, "-- changed"));
    }
    [Test, Category("Machine")]
    public void Writer_creates_keeps_or_refuses()
    {
        var folder = Path.Combine(Path.GetTempPath(), "docai-sql-writer-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "register.sql");
        try
        {
            Assert.True(SqlOutputWriter.Write(path, "SELECT N'????';"));
            var timestamp = File.GetLastWriteTimeUtc(path);
            Assert.False(SqlOutputWriter.Write(path, "SELECT N'????';"));
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(path));
            Assert.Throws<CliRefusal>(() => SqlOutputWriter.Write(path, "SELECT 2;"));
            Assert.True(SqlOutputWriter.Identical(File.ReadAllBytes(path), "SELECT N'????';"));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
}

[NonParallelizable]
public sealed class SqlExportArgumentTests
{
    private DirectoryInfo folder = null!;
    private string previousDirectory = null!;

    [SetUp]
    public void CreateEmptyWorkingDirectory()
    {
        previousDirectory = Directory.GetCurrentDirectory();
        folder = Directory.CreateTempSubdirectory("docai-sql-export-");
        Directory.SetCurrentDirectory(folder.FullName);
    }

    [TearDown]
    public void RestoreWorkingDirectory()
    {
        Directory.SetCurrentDirectory(previousDirectory);
        folder.Delete(true);
    }

    [Test]
    public async Task Export_option_shows_help_or_refuses_without_creating_anything(
        [Values("kit", "server", "operator", "dev")] string tool,
        [Values("--help", "-h", "--unknown")] string option)
    {
        var console = new StageBCliTests.FakeConsole("");
        var code = await Export(tool, option, console);
        Assert.Empty(folder.EnumerateFileSystemInfos());
        var output = console.Output.ToString().TrimEnd();
        if (option is "--help" or "-h")
        {
            var help = tool switch { "kit" => ProvisionHelp.Kit, "server" => ServerSetupRunner.Help, "dev" => DevSetupRunner.Help, _ => OperatorCli.Help };
            Assert.Equal(0, code);
            Assert.StartsWith(help, output);
        }
        else
        {
            var message = tool switch
            {
                "kit" => "Unknown command. Run --help.",
                "server" => "Unknown or duplicate option. Run --help.",
                "dev" => "Unknown or incomplete option. Run --help.",
                _ => "REFUSED: Unknown command. Run --help."
            };
            Assert.Equal(1, code);
            Assert.StartsWith(message, output);
        }
    }

    [Test]
    public async Task Export_accepts_folder_names_containing_dashes(
        [Values("kit", "server", "operator", "dev")] string tool, [Values("export", "export--sql")] string target)
    {
        Assert.Equal(0, await Export(tool, target, new StageBCliTests.FakeConsole("")));
        string[] expected = tool switch
        {
            "kit" => ["CreateAIDocumentTables.sql"],
            "server" => ["app-login.sql"],
            "dev" => ["CreateAIDocumentTables.sql", "ISTDocAi-DevSeed.sql"],
            _ => ["Reverse-TopUp.sql", "TopUp-Pages.sql"]
        };
        Assert.Equal(expected, Directory.EnumerateFiles(target).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
    }

    private static Task<int> Export(string tool, string value, IProvisionConsole console)
    {
        string[] args = ["--export-sql", value];
        return tool switch
        {
            "kit" => ProvisionRunner.Run(args, true, console),
            "server" => ServerSetupRunner.Execute(args, new ServerEnvironment(), console),
            "dev" => DevSetupRunner.Execute(args, new NonElevatedSetupEnvironment(), console),
            _ => OperatorCli.Run(args, console)
        };
    }

    private sealed class NonElevatedSetupEnvironment : SetupEnvironment
    {
        public override bool Elevated => false;
        public override bool PauseAtExit => false;
    }
}


public sealed class StageBWriterDecisionTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [Test]
    public void New_identical_different_and_BOM_using_memory_storage()
    {
        byte[]? stored = null; int writes = 0;
        byte[]? Read() => stored;
        void Create(byte[] bytes) { stored = bytes; writes++; }
        Assert.True(SqlOutputWriter.Write("SELECT N'????';", Read, Create));
        Assert.Equal(new byte[] { 239, 187, 191 }, stored![..3]);
        Assert.False(SqlOutputWriter.Write("SELECT N'????';", Read, Create));
        Assert.Throws<CliRefusal>(() => SqlOutputWriter.Write("SELECT 2;", Read, Create));
        Assert.Equal(1, writes);
    }
    [Test]
    public void Concurrent_creator_is_checked_without_overwrite()
    {
        byte[]? stored = null;
        Assert.False(SqlOutputWriter.Write("same", () => stored, _ => { stored = SqlOutputWriter.Encode("same"); throw new IOException(); }));
        stored = null;
        Assert.Throws<CliRefusal>(() => SqlOutputWriter.Write("same", () => stored, _ => { stored = SqlOutputWriter.Encode("different"); throw new IOException(); }));
    }
}

public sealed class StageBCatalogFailureTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [Test]
    public async Task Connection_failure_prints_type_but_not_exception_details()
    {
        using var client = new HttpClient(new FailureHandler());
        var result = await CatalogCheck.Verify(client, "https://docai.example/", "DO-NOT-PRINT", "FWD-UNF");
        Assert.Equal(2, result.ExitCode); Assert.False(result.Accepted);
        Assert.Contains("HttpRequestException", result.Message); Assert.DoesNotContain("DO-NOT-PRINT", result.Message);
    }
    private sealed class FailureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => throw new HttpRequestException("DO-NOT-PRINT");
    }
}
