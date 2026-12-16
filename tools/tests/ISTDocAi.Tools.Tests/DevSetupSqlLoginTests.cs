using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ISTDocAi.DevSetup;
using ISTDocAi.Provisioning;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
public sealed class DevSetupSqlLoginTests
{
    private const string Login = "docai.dev@example";
    private const string WindowsConnection = "Server=SQL01;Database=ISTDocAi;Trusted_Connection=True";
    private string folder = null!;
    private string kit = null!;
    private string localPath = null!;
    private string password = null!;

    [SetUp]
    public void CreateFixture()
    {
        folder = Path.Combine(RepositoryPaths.ToolsRoot, "TestResults", "dev-login-" + Guid.NewGuid().ToString("N"));
        kit = Path.Combine(folder, "Forwarding.MvcApp");
        var server = Path.Combine(folder, "ISTDocAi.UI", "ISTDocAi.UI.Server");
        Directory.CreateDirectory(Path.Combine(server, "Properties"));
        Directory.CreateDirectory(kit);
        File.WriteAllText(Path.Combine(folder, "ISTDocAi.sln"), "");
        File.WriteAllText(Path.Combine(server, "Properties", "launchSettings.json"), "{}");
        File.WriteAllText(Path.Combine(server, "appsettings.Development.json"), Settings(WindowsConnection));
        File.WriteAllText(Path.Combine(kit, "Web.config"), WebConfig(WindowsConnection));
        File.WriteAllText(Path.Combine(kit, "Forwarding.MvcApp.csproj.user"), "<Project><IISExpressSSLPort>44324</IISExpressSSLPort></Project>");
        localPath = Path.Combine(server, "appsettings.Local.json");
        password = Guid.NewGuid().ToString("N") + ";'";
    }

    [TearDown]
    public void DeleteFixture() => Directory.Delete(folder, true);

    [Test]
    public async Task Sql_login_is_saved_and_used_for_the_service_connection()
    {
        var console = new Input(["", "2", Login], password);
        var environment = await ReachServiceConnection(console);

        AssertSqlSettings(ReadLocalConnection());
        AssertSqlSettings(new(environment.ServiceConnection));
        Assert.That(string.Equals(environment.ServiceConnection, ReadLocalConnection().ConnectionString, StringComparison.Ordinal), Is.True);
        Assert.That(console.PasswordEntries, Is.EqualTo(1));
        AssertNoPassword(console);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Enter_on_windows_defaults_preserves_local_settings_bytes(bool localHasConnection)
    {
        File.WriteAllText(localPath, localHasConnection ? Settings(WindowsConnection) : "{  \"Unrelated\" : true  }\n");
        var before = File.ReadAllBytes(localPath);
        var console = new Input(["", ""]);
        var environment = await ReachServiceConnection(console);

        Assert.That(File.ReadAllBytes(localPath), Is.EqualTo(before));
        Assert.That(new SqlConnectionStringBuilder(environment.ServiceConnection).IntegratedSecurity, Is.True);
        Assert.That(console.Output.ToString().Contains("ISTDocAi database login: 1) Windows 2) SQL login [1]", StringComparison.Ordinal), Is.True);
        Assert.That(console.PasswordEntries, Is.Zero);
    }

    [Test]
    public async Task Enter_does_not_keep_a_saved_server_with_an_empty_instance()
    {
        var saved = new SqlConnectionStringBuilder(WindowsConnection) { DataSource = @".\" };
        File.WriteAllText(localPath, Settings(saved.ConnectionString));
        var before = File.ReadAllBytes(localPath);
        var console = new Input([""]);
        var environment = new ServiceEnvironment();

        Assert.That(await DevSetupRunner.Execute(Arguments(), environment, console), Is.EqualTo(1));
        Assert.That(console.Output.ToString(), Does.Contain("""SQL Server name ".\" has an empty instance name. Use . or localhost for the default instance, or .\NAME for a named instance."""));
        Assert.That(File.ReadAllBytes(localPath), Is.EqualTo(before));
        Assert.That(environment.ServiceConnection, Is.Null);
    }

    [TestCase(@"  .\  ")]
    [TestCase(@"  \NAME  ")]
    public async Task Malformed_server_option_is_refused_before_any_prompt(string server)
    {
        var console = new Input([]);
        var environment = new ServiceEnvironment();

        Assert.That(await DevSetupRunner.Execute(Arguments("--sql-server", server), environment, console), Is.EqualTo(1));
        Assert.That(console.Output.ToString(), Does.Contain($"""SQL Server name "{server.Trim()}" has an empty instance name."""));
        Assert.That(console.LineReads, Is.Zero);
        Assert.That(environment.ServiceConnection, Is.Null);
    }

    [Test]
    public async Task Enter_on_windows_login_with_a_new_server_matches_the_previous_settings_bytes()
    {
        File.WriteAllText(localPath, Settings(WindowsConnection));
        var json = JsonNode.Parse(File.ReadAllText(localPath))!.AsObject();
        var previous = new SqlConnectionStringBuilder(WindowsConnection) { DataSource = "SQL02" };
        json["ConnectionStrings"]!["DefaultConnection"] = previous.ConnectionString;
        var expected = Encoding.UTF8.GetBytes(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);

        var console = new Input([""]);
        var environment = await ReachServiceConnection(console, "--sql-server", "SQL02");

        Assert.That(File.ReadAllBytes(localPath), Is.EqualTo(expected));
        Assert.That(environment.ServiceConnection, Is.EqualTo(previous.ConnectionString));
        Assert.That(console.PasswordEntries, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Selecting_windows_removes_sql_credentials(bool explicitSqlAuthentication)
    {
        var current = SqlConnection();
        if (explicitSqlAuthentication) current.Authentication = SqlAuthenticationMethod.SqlPassword;
        File.WriteAllText(localPath, Settings(current.ConnectionString));
        var console = new Input(["", "1"]);
        var environment = await ReachServiceConnection(console);

        foreach (var connection in new[] { ReadLocalConnection(), new SqlConnectionStringBuilder(environment.ServiceConnection) })
        {
            Assert.That(connection.IntegratedSecurity, Is.True);
            Assert.That(connection.ShouldSerialize("User ID"), Is.False);
            Assert.That(connection.ShouldSerialize("Password"), Is.False);
            Assert.That(connection.Authentication, Is.EqualTo(SqlAuthenticationMethod.NotSpecified));
        }
        Assert.That(console.PasswordEntries, Is.Zero);
        AssertNoPassword(console);
    }

    [Test]
    public async Task Blank_keeps_the_existing_password_for_the_default_login_without_rewriting_the_file()
    {
        File.WriteAllText(localPath, Settings(SqlConnection().ConnectionString));
        var before = File.ReadAllBytes(localPath);
        var console = new Input(["", "", ""], "");
        var environment = await ReachServiceConnection(console);

        Assert.That(File.ReadAllBytes(localPath).SequenceEqual(before), Is.True);
        Assert.That(console.Output.ToString().Contains("ISTDocAi database login: 1) Windows 2) SQL login [2]", StringComparison.Ordinal), Is.True);
        Assert.That(console.Output.ToString().Contains($"SQL login name [{Login}]", StringComparison.Ordinal), Is.True);
        Assert.That(console.Output.ToString().Contains("(blank = keep current)", StringComparison.Ordinal), Is.True);
        AssertSqlSettings(new(environment.ServiceConnection));
        Assert.That(console.PasswordEntries, Is.EqualTo(1));
        AssertNoPassword(console);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Blank_is_refused_for_a_login_without_a_saved_password_even_with_yes(bool anotherLoginHasPassword)
    {
        File.WriteAllText(localPath, Settings(anotherLoginHasPassword ? SqlConnection().ConnectionString : WindowsConnection));
        var before = File.ReadAllBytes(localPath);
        var console = new Input(["", "2", "different_login"], "");
        var environment = new ServiceEnvironment();

        Assert.That(await DevSetupRunner.Execute(Arguments(), environment, console), Is.EqualTo(1));
        Assert.That(environment.ServiceConnection is null, Is.True);
        Assert.That(File.ReadAllBytes(localPath).SequenceEqual(before), Is.True);
        Assert.That(console.Output.ToString().Contains("(blank = keep current)", StringComparison.Ordinal), Is.False);
        Assert.That(console.PasswordEntries, Is.EqualTo(1));
        AssertNoPassword(console);
    }

    [Test]
    public async Task Sql_user_and_server_options_still_read_the_password_interactively_with_yes()
    {
        var console = new Input([], password);
        var environment = await ReachServiceConnection(console, "--sql-server", "SQL02", "--sql-user", Login);

        AssertSqlSettings(ReadLocalConnection());
        AssertSqlSettings(new(environment.ServiceConnection));
        Assert.That(ReadLocalConnection().DataSource, Is.EqualTo("SQL02"));
        Assert.That(console.LineReads, Is.Zero);
        Assert.That(console.PasswordEntries, Is.EqualTo(1));
        AssertNoPassword(console);
    }

    [Test]
    public async Task Sql_password_option_is_refused_as_unknown()
    {
        var console = new Input([]);
        var environment = new ServiceEnvironment();

        Assert.That(await DevSetupRunner.Execute(Arguments("--sql-password", "unused-option-value"), environment, console), Is.EqualTo(1));
        Assert.That(console.Output.ToString().Contains("Unknown or incomplete option.", StringComparison.Ordinal), Is.True);
        Assert.That(environment.ServiceConnection is null, Is.True);
        Assert.That(console.PasswordEntries, Is.Zero);
        AssertNoPassword(console);
    }

    [Test]
    public async Task Kit_identity_query_uses_the_original_adjusted_sql_login_after_open()
    {
        var company = SqlConnection();
        company.InitialCatalog = "Forwarding";
        var environment = new CompanyEnvironment();

        var result = await DevSetupRunner.ConfigureCompany(WebConfig(company.ConnectionString), environment);

        Assert.That(result.Allowed, Is.True);
        Assert.That(environment.QueryProduct, Is.EqualTo("FWD"));
        Assert.That(environment.SchemaAppliedBeforeQuery, Is.True);
        Assert.That(string.Equals(environment.QueryConnection, CompanyIdentityCheck.AdjustConnectionString(company.ConnectionString), StringComparison.Ordinal), Is.True);
        Assert.That(string.Equals(new SqlConnectionStringBuilder(environment.QueryConnection).Password, password, StringComparison.Ordinal), Is.True);
    }

    private string[] Arguments(params string[] extra) => ["--istdocai", folder, "--kit", kit, "--skip-azure", "--yes", .. extra];

    private async Task<ServiceEnvironment> ReachServiceConnection(Input console, params string[] extra)
    {
        var environment = new ServiceEnvironment();
        Assert.That(await DevSetupRunner.Execute(Arguments(extra), environment, console), Is.EqualTo(2));
        Assert.That(console.Output.ToString().Contains(ServiceEnvironment.Stop, StringComparison.Ordinal), Is.True);
        return environment;
    }

    private SqlConnectionStringBuilder SqlConnection() => new()
    {
        DataSource = "SQL01", InitialCatalog = "ISTDocAi", UserID = Login, Password = password, PersistSecurityInfo = false
    };

    private SqlConnectionStringBuilder ReadLocalConnection() => new(DevSetupRunner.ReadJson(localPath)["ConnectionStrings"]?["DefaultConnection"]?.GetValue<string>());

    private void AssertSqlSettings(SqlConnectionStringBuilder connection)
    {
        Assert.That(connection.IntegratedSecurity, Is.False);
        Assert.That(connection.UserID, Is.EqualTo(Login));
        Assert.That(string.Equals(connection.Password, password, StringComparison.Ordinal), Is.True);
        Assert.That(connection.PersistSecurityInfo, Is.False);
        Assert.That(connection.ShouldSerialize("Persist Security Info"), Is.True);
    }

    private void AssertNoPassword(Input console) => Assert.That(console.Output.ToString().Contains(password, StringComparison.Ordinal), Is.False);

    private static string Settings(string connection) => "{ \"ConnectionStrings\" : { \"DefaultConnection\" : " + JsonSerializer.Serialize(connection) + " }, \"Unrelated\": true }\n";

    private static string WebConfig(string connection) => new XElement("configuration",
        new XElement("appSettings", new XAttribute("file", @"App_Data\docai.secrets.config")),
        new XElement("connectionStrings", new XElement("add", new XAttribute("name", "ConnectionString"),
            new XAttribute("connectionString", connection)))).ToString();

    private sealed class ServiceEnvironment : SetupEnvironment
    {
        public const string Stop = "Stopped at the fake service connection.";
        public string? ServiceConnection { get; private set; }
        public override bool Elevated => true;
        public override bool PauseAtExit => false;

        public override ProcessResult Process(string executable, params string[] arguments) => executable switch
        {
            "git" or "dotnet" => new(0, []),
            _ => throw new AssertionException("Unexpected process.")
        };

        public override SqlConnection Connection(string connection)
        {
            ServiceConnection = connection;
            throw new CliEnvironment(Stop);
        }
    }

    private sealed class CompanyEnvironment : SetupEnvironment
    {
        private bool schemaApplied;
        public string? QueryConnection { get; private set; }
        public string? QueryProduct { get; private set; }
        public bool SchemaAppliedBeforeQuery { get; private set; }

        public override Task ApplyCompanySchema(SqlConnection company, string sql)
        {
            // Simulate what SqlClient exposes from ConnectionString after opening this SQL login.
            var redacted = new SqlConnectionStringBuilder(company.ConnectionString);
            redacted.Remove("Password");
            company.ConnectionString = redacted.ConnectionString;
            schemaApplied = true;
            return Task.CompletedTask;
        }

        public override CompanyIdentity QueryCompanyIdentity(string connectionString, string product)
        {
            QueryConnection = connectionString;
            QueryProduct = product;
            SchemaAppliedBeforeQuery = schemaApplied;
            return new("Forwarding", "Fixture", "FWD-UNF");
        }
    }

    private sealed class Input(string[] answers, string? password = null) : IProvisionConsole
    {
        private readonly Queue<string> lines = new(answers);
        private int index;

        public StringBuilder Output { get; } = new();
        public int LineReads { get; private set; }
        public int PasswordEntries { get; private set; }

        public string? ReadLine()
        {
            LineReads++;
            return lines.TryDequeue(out var answer) ? answer : null;
        }

        public ConsoleKeyInfo ReadKey()
        {
            if (password is null || PasswordEntries > 0) throw new AssertionException("Unexpected password prompt.");
            if (index < password.Length) return new(password[index++], ConsoleKey.A, false, false, false);
            PasswordEntries++;
            return new('\r', ConsoleKey.Enter, false, false, false);
        }

        // Renders like a terminal: a backspace removes the previous character, so a password that is
        // visible while typed and replaced by stars after Enter does not stay on the screen.
        public void Write(string text)
        {
            foreach (var character in text)
            {
                if (character != '\b') Output.Append(character);
                else if (Output.Length > 0) Output.Length--;
            }
        }
        public void WriteLine(string text) => Output.AppendLine(text);
        public void ReplaceInput(int echoedLength, string replacement)
        {
            Output.Length -= echoedLength;
            Output.Append(replacement);
        }
    }
}
