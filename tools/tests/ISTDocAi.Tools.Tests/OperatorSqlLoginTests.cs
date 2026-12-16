using System.Text;
using System.Text.Json.Nodes;
using ISTDocAi.OperatorTool;
using ISTDocAi.Provisioning;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
[NonParallelizable]
public sealed class OperatorSqlLoginTests
{
    private const string Login = "operator.dba@example";
    private const string Password = "Fixture;Pwd='81";

    [TearDown]
    public void ClearSession() => SqlLoginSession.Select("", new Input([]));

    [Test]
    public async Task Cli_reads_one_password_for_the_login_and_builds_sql_authentication()
    {
        var console = new Input([], Password);
        string[] args = ["prices", "show", "--sql-user", Login];

        // Stop at the SQL Server prompt so these commands cannot connect to a server.
        Assert.That(await OperatorCli.Run(args, console), Is.EqualTo(3));
        Assert.That(await OperatorCli.Run(args, console), Is.EqualTo(3));

        var connection = new SqlConnectionStringBuilder(SqlRunner.ConnectionString("SQL01", "ISTDocAi", true));
        Assert.That(connection.IntegratedSecurity, Is.False);
        Assert.That(connection.UserID, Is.EqualTo(Login));
        Assert.That(string.Equals(connection.Password, Password, StringComparison.Ordinal), Is.True);
        Assert.That(connection.PersistSecurityInfo, Is.False);
        Assert.That(connection.ShouldSerialize("Persist Security Info"), Is.True);
        Assert.That(connection.TrustServerCertificate, Is.True);
        Assert.That(connection.Encrypt, Is.EqualTo(SqlConnectionEncryptOption.Mandatory));
        Assert.That(console.PasswordsRead, Is.EqualTo(1));
        AssertPasswordCleared(console);
    }

    [Test]
    public async Task Cli_refuses_password_option_without_echoing_the_value()
    {
        var console = new Input([]);
        Assert.That(await OperatorCli.Run(["prices", "show", "--sql-user", Login, "--sql-password", Password], console), Is.EqualTo(1));
        Assert.That(console.Output.ToString(), Does.Contain("Unknown argument."));
        Assert.That(console.PasswordsRead, Is.Zero);
        Assert.That(console.Output.ToString().Contains(Password, StringComparison.Ordinal), Is.False);
    }

    [Test]
    public async Task Server_option_is_refused_before_prompting_for_the_sql_login_password()
    {
        var console = new Input([]);

        Assert.That(await OperatorCli.Run(["prices", "show", "--sql-server", @"  .\  ", "--sql-user", Login], console), Is.EqualTo(1));
        Assert.That(console.Output.ToString(), Does.Contain("""REFUSED: SQL Server name ".\" has an empty instance name. Use . or localhost for the default instance, or .\NAME for a named instance."""));
        Assert.That(console.PasswordsRead, Is.Zero);
    }

    [Test]
    public async Task Server_prompt_refuses_a_missing_server_part()
    {
        var console = new Input([@"\NAME"]);

        Assert.That(await OperatorCli.Run(["prices", "show"], console), Is.EqualTo(1));
        Assert.That(console.Output.ToString(), Does.Contain("""REFUSED: SQL Server name "\NAME" has an empty instance name."""));
        Assert.That(console.Output.ToString(), Does.Not.Contain("Database"));
    }

    [Test]
    public void Login_failure_uses_the_authentication_message()
    {
        Assert.That(SqlRunner.ConnectionError("SQL01", 18456), Is.EqualTo("SQL Server refused the login or password."));
    }

    [Test]
    public void Windows_connection_string_has_the_original_bytes()
    {
        var original = new SqlConnectionStringBuilder
        {
            DataSource = "SQL01", InitialCatalog = "ISTDocAi", IntegratedSecurity = true, Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = false, ConnectTimeout = 10, ApplicationName = "ISTDocAi.OperatorTool"
        }.ConnectionString;

        Assert.That(SqlRunner.ConnectionString("SQL01", "ISTDocAi", false), Is.EqualTo(original));
    }

    [Test]
    public async Task Menu_passes_login_to_each_route_and_blank_switches_to_windows()
    {
        var console = new Input([
            "c", "1", "SQL01", "", "yes", Login, "",
            "1", "1", "TEST", "", "1", "", "", "0",
            "c", "", "SQL02", "", "no", "", "",
            "1", "1", "", "", "0", "0"
        ], Password);
        var args = new List<OperatorArguments>();
        var windows = new List<bool>();
        var menu = new OperatorMenu(console) { PriceStatusReader = (_, _, _) => Task.FromResult(new AzurePriceStatus(new JsonObject())) };

        Assert.That(await menu.Run(values =>
        {
            args.Add(OperatorArguments.Parse(values));
            Assert.That(values.Contains(Password), Is.False);
            windows.Add(new SqlConnectionStringBuilder(SqlRunner.ConnectionString("SQL01", "ISTDocAi", true)).IntegratedSecurity);
            return Task.FromResult(0);
        }), Is.Zero);

        Assert.That(args.Select(call => call.Get("sql-user")), Is.EqualTo(new[] { Login, Login, "" }));
        Assert.That(windows, Is.EqualTo(new[] { false, false, true }));
        Assert.That(console.PasswordsRead, Is.EqualTo(1));
        AssertPasswordCleared(console);
    }

    [Test]
    public async Task Guided_upgrade_forwards_the_login_to_draft_and_apply()
    {
        var folder = ModelVerdictTests.Folder();
        try
        {
            var console = new Input([
                "4", "2", "MANIFEST", "new", ModelReviewTests.Endpoint, "", "", "", "SQL01", "", "no", Login,
                "", "0.99", "TEST", "1", "", "0", "0"
            ], Password);
            var commands = new List<OperatorArguments>();
            var menu = new OperatorMenu(console)
            {
                PriceStatusReader = (_, _, _) => Task.FromResult(new AzurePriceStatus(new JsonObject())),
                ReviewFolder = () => folder,
                DraftRunner = (draftArgs, _) =>
                {
                    commands.Add(draftArgs);
                    var (_, draft, review) = ModelVerdictTests.Data();
                    ModelVerdictTests.Save(folder, draft, review);
                    return Task.FromResult(0);
                }
            };

            Assert.That(await menu.Run(values =>
            {
                commands.Add(OperatorArguments.Parse(values));
                return Task.FromResult(0);
            }), Is.Zero);

            Assert.That(commands.Select(args => args.Action), Is.EqualTo(new[] { "draft", "upgrade-extract" }));
            Assert.That(commands.Select(args => args.Get("sql-user")), Is.EqualTo(new[] { Login, Login }));
            Assert.That(commands.SelectMany(args => args.Values.Values).Any(value => value.Contains(Password, StringComparison.Ordinal)), Is.False);
            Assert.That(console.PasswordsRead, Is.EqualTo(1));
            AssertPasswordCleared(console);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Menu_paste_keeps_authentication_and_transport_in_price_and_report_routes(bool windows)
    {
        var folder = ModelVerdictTests.Folder();
        try
        {
            var sqlFolder = Path.Combine(folder, "sql");
            var auth = windows ? "Integrated Security=True" : $"User ID={Login};Password=\"{Password}\"";
            var raw = $"Server=SQL01;Database=DocAiTest;{auth};Encrypt=False;TrustServerCertificate=True;MultiSubnetFailover=True;Connect Timeout=37";
            if (!windows) raw += ";Application Name=Operator test";

            var console = new Input([
                "c", "2", "", "3", "4", "", "0",
                "2", "1", "TEST", "1", "2026-11-01", "2026-11-02", Path.Combine(folder, "range.pdf"), "", "0",
                "1", "2", "", "100", "reason", "", "2", sqlFolder, "", "0", "0"
            ], pastes: [raw]);
            var probes = new List<(SqlConnectionStringBuilder Connection, string Database)>();
            var priceConnections = new List<SqlConnectionStringBuilder>();
            var routeConnections = new List<SqlConnectionStringBuilder>();
            var menu = new OperatorMenu(console)
            {
                SqlProbe = (connection, database) =>
                {
                    probes.Add((new(connection), database));
                    return false;
                },
                PriceStatusReader = (server, database, trust) =>
                {
                    priceConnections.Add(new(SqlRunner.ConnectionString(server, database, trust)));
                    return Task.FromResult(new AzurePriceStatus(new JsonObject()));
                }
            };
            Assert.That(await menu.Run(async values =>
            {
                Assert.That(values.Any(value => value.Contains(Password, StringComparison.Ordinal)), Is.False);
                var args = OperatorArguments.Parse(values);
                if (args.Has("generate-sql")) return await OperatorCli.Run(values, console);
                routeConnections.Add(new(SqlRunner.ConnectionString(args.Get("sql-server"), args.Get("database"), args.Has("trust-server-certificate"))));
                if (args.Has("pdf"))
                {
                    // Normal command dispatch reuses the menu login before refusing the invalid file extension.
                    values[Array.IndexOf(values, "--pdf") + 1] = Path.Combine(folder, "refused.txt");
                    Assert.That(await OperatorCli.Run(values, console), Is.EqualTo(1));
                }
                return 0;
            }), Is.Zero);

            var probe = probes.Single();
            Assert.That(probe.Connection.InitialCatalog, Is.EqualTo("master"));
            Assert.That(probe.Database, Is.EqualTo("DocAiTest"));
            Assert.That(routeConnections, Has.Count.EqualTo(2));
            Assert.That(priceConnections, Has.Count.EqualTo(2));
            foreach (var settings in routeConnections.Concat(priceConnections).Append(probe.Connection))
            {
                Assert.That(settings.DataSource, Is.EqualTo("SQL01"));
                Assert.That(settings.IntegratedSecurity, Is.EqualTo(windows));
                Assert.That(settings.UserID, Is.EqualTo(windows ? "" : Login));
                Assert.That(string.Equals(settings.Password, windows ? "" : Password, StringComparison.Ordinal), Is.True);
                Assert.That(settings.Encrypt, Is.EqualTo(SqlConnectionEncryptOption.Optional));
                Assert.That(settings.TrustServerCertificate, Is.True);
                Assert.That(settings.MultiSubnetFailover, Is.True);
                Assert.That(settings.ConnectTimeout, Is.EqualTo(37));
                Assert.That(settings.ApplicationName, Is.EqualTo(windows ? "ISTDocAi.OperatorTool" : "Operator test"));
            }
            var output = console.Output.ToString();
            Assert.That(output, Does.Contain("Database DocAiTest does not exist yet."));
            var instructions = output.IndexOf("Paste the connection string on ONE line", StringComparison.Ordinal);
            var prompt = output.IndexOf("SQL connection string (visible while you type):", StringComparison.Ordinal);
            Assert.That(instructions, Is.GreaterThanOrEqualTo(0).And.LessThan(prompt));
            Assert.That(output, Does.Contain("The password shows while you paste and becomes ******** after Enter. It is kept in memory only and never saved."));
            Assert.That(output, Does.Not.Contain(Password));
            if (!windows) Assert.That(output, Does.Contain("Password=********"));
            Assert.That(console.PasswordsRead, Is.Zero);
            Assert.That(Directory.GetFiles(sqlFolder), Is.Not.Empty);
            foreach (var file in Directory.GetFiles(sqlFolder))
                Assert.That(File.ReadAllText(file), Does.Not.Contain(Password).And.Not.Contain(raw));
        }
        finally { Directory.Delete(folder, true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Menu_retries_or_cancels_after_a_refused_login(bool retry)
    {
        const string first = "Server=SQL01;Database=ISTDocAi;User ID=test;Password=wrong-login-password";
        const string second = "Server=SQL02;Database=ISTDocAi;Integrated Security=True";
        var c = new Input(["c", "2", retry ? "" : "2", "", "0"], pastes: retry ? [first, second] : [first]);
        var tested = new List<string>();
        var menu = new OperatorMenu(c)
        {
            PriceStatusReader = (_, _, _) => Task.FromResult(new AzurePriceStatus(new JsonObject())),
            SqlProbe = (connection, _) =>
            {
                var server = new SqlConnectionStringBuilder(connection).DataSource;
                tested.Add(server);
                if (server == "SQL01") throw KitDatabaseTests.Refusal(18456, "secret SQL exception text");
                return true;
            }
        };

        Assert.That(await menu.Run(_ => throw new AssertionException("Menu command executed")), Is.Zero);
        Assert.That(tested, Is.EqualTo(retry ? new[] { "SQL01", "SQL02" } : new[] { "SQL01" }));
        var output = c.Output.ToString();
        Assert.That(output, Does.Contain("SQL Server refused the login or its password.")
            .And.Contain("SQL connection test failed: 1) paste again 2) cancel [1]")
            .And.Not.Contain("secret SQL exception text").And.Not.Contain("wrong-login-password"));
        Assert.That(output, Does.Contain(retry ? "Database ISTDocAi exists." : "CANCELLED: No further action taken."));
    }

    [Test]
    public async Task Cli_paste_prompts_for_password_and_fails_with_exit_two()
    {
        const string raw = "Server=SQL01;Database=ISTDocAi;User ID=operator.dba@example;Encrypt=False;Connect Timeout=12";
        var c = new Input([], Password);
        Assert.That(await OperatorCli.Run(["prices", "show", "--connection-string", raw], c, (connection, database) =>
        {
            var settings = new SqlConnectionStringBuilder(connection);
            Assert.That(database, Is.EqualTo("ISTDocAi"));
            Assert.That(settings.InitialCatalog, Is.EqualTo("master"));
            Assert.That(settings.UserID, Is.EqualTo(Login));
            Assert.That(string.Equals(settings.Password, Password, StringComparison.Ordinal), Is.True);
            Assert.That(settings.Encrypt, Is.EqualTo(SqlConnectionEncryptOption.Optional));
            Assert.That(settings.ConnectTimeout, Is.EqualTo(12));
            throw KitDatabaseTests.Refusal(18456, "secret SQL exception text");
        }), Is.EqualTo(2));
        Assert.That(c.PasswordsRead, Is.EqualTo(1));
        AssertPasswordCleared(c);
        Assert.That(c.Output.ToString(), Does.Contain("SQL Server refused the login or its password.")
            .And.Not.Contain("paste again").And.Not.Contain(raw).And.Not.Contain("secret SQL exception text"));
    }

    [TestCase("Password")]
    [TestCase("pWd")]
    [TestCase("sql-server")]
    [TestCase("database")]
    [TestCase("sql-user")]
    [TestCase("trust-server-certificate")]
    public async Task Cli_paste_rejects_passwords_and_conflicting_options(string option)
    {
        var c = new Input([]);
        var args = new List<string> { "prices", "show", "--connection-string", "Server=SQL01;Database=ISTDocAi;User ID=fixture" };
        var hasPassword = option is "Password" or "pWd";
        if (hasPassword) args[^1] += $";{option}={Password}";
        else
        {
            args.Add("--" + option);
            if (option != "trust-server-certificate") args.Add("separate-value");
        }
        Assert.That(await OperatorCli.Run(args.ToArray(), c, (_, _) => throw new AssertionException("SQL probe reached")), Is.EqualTo(1));
        Assert.That(c.Output.ToString(), Does.Contain(hasPassword
            ? "Remove the password from --connection-string. The tool asks for it, so it never appears in the command history or process list."
            : "Use --connection-string or the separate SQL options, not both.").And.Not.Contain(Password));
        Assert.That(c.PasswordsRead, Is.Zero);
    }

    [TestCase("Server=SQL01;Database=DocAiTest")]
    [TestCase("Server=SQL01;Database=DocAiTest;User ID=fixture;Encrypt=False")]
    public async Task Cli_script_generation_does_not_prompt_or_probe_and_omits_the_connection_string(string raw)
    {
        var folder = ModelVerdictTests.Folder();
        var c = new Input([]);
        try
        {
            Assert.That(await OperatorCli.Run(["pages", "status", "--consumer", "TEST", "--generate-sql", folder, "--connection-string", raw],
                c, (_, _) => throw new AssertionException("SQL probe reached")), Is.Zero);
            Assert.That(c.PasswordsRead, Is.Zero);
            Assert.That(c.Output.ToString(), Does.Not.Contain(raw).And.Not.Contain("connection test"));
            Assert.That(Directory.GetFiles(folder), Is.Not.Empty);
            foreach (var file in Directory.GetFiles(folder))
                Assert.That(File.ReadAllText(file), Does.Not.Contain(raw).And.Not.Contain("User ID"));
        }
        finally { Directory.Delete(folder, true); }
    }

    private static void AssertPasswordCleared(Input console)
    {
        var output = console.Output.ToString();
        Assert.That(output.Contains(Password, StringComparison.Ordinal), Is.False);
        Assert.That(output, Does.Contain("SQL login password (visible while you type): ********"));
    }

    private sealed class Input(IEnumerable<string> lines, string? password = null, IEnumerable<string>? pastes = null) : IOperatorConsole
    {
        private readonly Queue<string> lines = new(lines);
        private readonly Queue<string> pasteInputs = new(pastes ?? []);
        private string? keyInput;
        private bool readingPassword;
        private int index;
        private int cursor;
        public bool IsInputRedirected => false;
        public int PasswordsRead { get; private set; }
        public StringBuilder Output { get; } = new();

        public string? ReadLine() => lines.TryDequeue(out var line) ? line : null;

        public ConsoleKeyInfo ReadKey()
        {
            if (keyInput is null) throw new AssertionException("Unexpected key prompt.");
            if (index < keyInput.Length) return new(keyInput[index++], ConsoleKey.A, false, false, false);
            if (readingPassword) PasswordsRead++;
            keyInput = null;
            return new('\r', ConsoleKey.Enter, false, false, false);
        }

        public void Write(string text)
        {
            if (text.StartsWith("SQL connection string (visible while you type):", StringComparison.Ordinal))
            {
                keyInput = pasteInputs.Dequeue();
                readingPassword = false;
                index = 0;
            }
            if (text.StartsWith("SQL login password (visible while you type):", StringComparison.Ordinal))
            {
                keyInput = PasswordsRead == 0 ? password : null;
                readingPassword = true;
                index = 0;
            }
            // Model overwrite and backspace so the capture reflects the visible terminal after Enter.
            foreach (var character in text)
            {
                if (character == '\b') { cursor--; continue; }
                if (cursor < Output.Length) Output[cursor] = character;
                else Output.Append(character);
                cursor++;
            }
        }

        public void WriteLine(string text) => Write(text + "\n");
        public void ReplaceInput(int echoedLength, string replacement)
        {
            cursor -= echoedLength;
            Output.Length = cursor;
            Write(replacement);
        }
    }
}
