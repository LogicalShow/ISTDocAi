using System.Reflection;
using ISTDocAi.Provisioning;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
public sealed class KitDatabaseTests
{
    private const string WebPassword = "never-display-web-password";
    private const string NewPassword = "never-display-new-password";
    private const string WebConnection = "Server=example;Database=company;User ID=kit-user;Password=" + WebPassword + ";Authentication=Sql Password;Encrypt=True;TrustServerCertificate=True";
    private static readonly string[] DatabaseCommand = ["database", "--path", @"C:\fake-kit", "--product", "FWD", "--tenant", "CPW"];
    private const string PasteTransport = ";Encrypt=False;TrustServerCertificate=False;MultiSubnetFailover=True;Connect Timeout=27;Application Name=Kit Test";
    private const string PasteWindows = "Server=other;Database=Company West-1;Integrated Security=True" + PasteTransport;
    private const string PasteSql = "Server=other;Database=Company West-1;User ID=installer" + PasteTransport;
    private const string PasteWithPassword = PasteSql + ";Password=" + NewPassword;
    private const string RetryPrompt = "SQL connection test failed: 1) paste again 2) cancel [1]";
    private const string RegistrationPassword = "never-display-registration-password";
    private const string RegistrationConnection = "Server=example;Database=company;User ID=docai;Password=" + RegistrationPassword + ";Persist Security Info=False";

    private sealed class Fake(bool refused = false, SqlException? sqlError = null, string webConnection = WebConnection,
        SqlException? identityError = null) : ProvisionEnvironment
    {
        public string? Executed, Connection, IdentityConnection;
        public readonly List<(string Connection, string Database)> Probes = [];
        public Queue<SqlException> ProbeErrors { get; } = new();
        public bool DatabaseExists { get; init; } = true;
        public override string WindowsAccount => @"TEST\operator";
        public override string Read(string path) => $"<configuration><connectionStrings><add name='ConnectionString' connectionString='{webConnection}' /></connectionStrings></configuration>";
        public override bool OpenSqlProbe(string connection, string database)
        {
            Probes.Add((connection, database));
            if (ProbeErrors.TryDequeue(out var failure)) throw failure;
            return DatabaseExists;
        }
        public override void Sql(string connection, string sql)
        {
            Connection = connection; Executed = sql;
            if (sqlError is not null) throw sqlError;
            if (refused) throw Refusal();
        }
        public override CompanyIdentity Identity(string connection, string product)
        {
            IdentityConnection = connection;
            if (identityError is not null) throw identityError;
            return new(new SqlConnectionStringBuilder(connection).InitialCatalog, "Example", "FWD-CPW");
        }
    }
    internal static SqlException Refusal(int number = 50018, string message = "Company identity differs.")
    {
        var ctor = typeof(SqlError).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).First(c => c.GetParameters().Length == 9);
        var parameters = ctor.GetParameters().Select(p => p.ParameterType == typeof(string) ? (object)"" : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        for (var i=0; i<parameters.Length; i++)
        {
            var p = ctor.GetParameters()[i];
            if (p.Name == "infoNumber") parameters[i] = number;
            if (p.Name == "errorClass") parameters[i] = (byte)16;
            if (p.Name == "errorMessage") parameters[i] = message;
        }
        var error = (SqlError)ctor.Invoke(parameters);
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), true)!;
        typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(errors, [error]);
        return (SqlException)typeof(SqlException).GetMethod("CreateException", BindingFlags.Static | BindingFlags.NonPublic, [typeof(SqlErrorCollection), typeof(string)])!.Invoke(null, [errors, "10"])!;
    }
    [Test]
    public void Embedded_sql_uses_kit_names_and_refuses_old_tables()
    {
        // The full schema is compared with the kit's InstallBillWorkflow.sql by Kit-NonCode DocAiSchemaParity.test.cs.
        var sql = KitDatabase.Sql("FWD", "UNF");
        Assert.That(sql, Does.Contain("CREATE TABLE dbo.AIDocumentExtractions"));
        Assert.That(sql, Does.Contain("CONSTRAINT CK_AIDocumentExtractions_ExtractionStatus CHECK (ExtractionStatus IN ('Pending', 'Submitted', 'Completed', 'Failed', 'Cancelled'))"));
        Assert.That(sql, Does.Contain("CREATE TABLE dbo.PortAliases"));
        Assert.That(sql, Does.Contain("CREATE TABLE dbo.ContainerTypeAliases"));
        Assert.That(sql, Does.Contain("FOREIGN KEY (ContainerTypeID) REFERENCES dbo.ContainerTypes(ID)"));
        Assert.That(sql, Does.Contain("IX_Operations_BillWorkflow_HouseNumber"));
        Assert.That(sql, Does.Contain("THROW 50003, 'dbo.AIDocumentExtraction (the old singular table) exists."));
        Assert.That(sql, Does.Contain("THROW 50003, 'dbo.AIDocumentBills has the old review shape"));
        Assert.That(sql, Does.Not.Contain("CK_AIDocumentExtraction_"));
        Assert.That(sql, Does.Not.Match(@"(?m)^\s*GO\s*$"));
    }

    [Test]
    public void Runtime_sql_replaces_both_customer_declarations()
    {
        var sql = KitDatabase.Sql("ABC", "XYZ");
        Assert.That(sql, Does.Contain("@ProductCode varchar(100) = 'ABC'").And.Contain("@TenantCode  varchar(100) = 'XYZ'").And.Not.Contain("@ProductCode varchar(100) = 'FWD'").And.Not.Contain("@TenantCode  varchar(100) = 'UNF'"));
    }
    [TestCase("missing")][TestCase("duplicate")]
    public void Changed_embedded_format_is_refused(string change)
    {
        var sql = System.Text.Encoding.UTF8.GetString(KitDatabase.Bytes());
        sql = change == "missing" ? sql.Replace("@TenantCode  varchar(100) = 'UNF'", "changed") : sql + "@ProductCode varchar(100) = 'FWD'";
        Assert.That(Assert.Throws<CliRefusal>(() => KitDatabase.Sql("ABC", "XYZ", sql))!.Message, Is.EqualTo("Embedded kit SQL format changed; update KitSetup."));
    }
    [Test]
    public void Embedded_and_exported_kit_sql_are_byte_identical()
    {
        Assert.That(KitDatabase.Bytes(), Is.EqualTo(File.ReadAllBytes(Path.Combine(RepositoryPaths.ToolsRoot, "sql", "kit", "CreateAIDocumentTables.sql"))));
        var folder = Path.Combine(RepositoryPaths.ToolsRoot, "TestResults", "kit-export-" + Guid.NewGuid().ToString("N"));
        try
        {
            KitDatabase.Export(folder);
            Assert.That(File.ReadAllBytes(Path.Combine(folder, "CreateAIDocumentTables.sql")), Is.EqualTo(KitDatabase.Bytes()));
            Assert.Throws<CliRefusal>(() => KitDatabase.Export(folder));
        }
        finally { Directory.Delete(folder, true); }
    }
    [TestCase(false, 0)][TestCase(true, 1)]
    public async Task Database_never_prints_connection_credentials_and_reports_refused_sql(bool refused, int code)
    {
        var env = new Fake(refused); var console = new ServerSetupTests.Input();
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--yes"], true, console, env), Is.EqualTo(code));
        Assert.That(console.RenderedOutput, Does.Contain("Company SQL Server: example; database: company; login: SQL login kit-user").And.Not.Contain("WARNING: The kit site uses"));
        AssertPasswordsHidden(console);
        var target = new SqlConnectionStringBuilder(env.Connection!);
        AssertConnection(target, "example", "company", false, "kit-user");
        Assert.That(target.Authentication, Is.EqualTo(SqlAuthenticationMethod.SqlPassword));
        Assert.That(target.Password == WebPassword, Is.True);
        Assert.That(env.Executed, Does.Contain("@TenantCode  varchar(100) = 'CPW'"));
        if (refused) Assert.That(console.Output, Does.Contain("REFUSED: Company identity differs."));
        else Assert.That(env.IdentityConnection == env.Connection, Is.True);
    }

    [Test]
    public async Task Database_yes_defaults_to_windows_when_the_kit_uses_windows()
    {
        var env = new Fake(webConnection: WebConnection.Replace("Authentication=Sql Password", "Integrated Security=True"));
        var console = new ServerSetupTests.Input();
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--yes"], true, console, env), Is.Zero);
        AssertConnection(new(env.Connection!), "example", "company", true, "");
        Assert.That(env.IdentityConnection == env.Connection, Is.True);
        Assert.That(console.RenderedOutput, Does.Contain(@"login: Windows (TEST\operator)"));
        AssertPasswordsHidden(console);
    }

    [Test]
    public async Task Database_options_override_web_config_and_yes_still_prompts_for_a_password()
    {
        var env = new Fake(); var console = new ServerSetupTests.Input() { Passwords = new([NewPassword]) };
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--yes", "--sql-server", @"other\instance", "--database", "newCompany", "--sql-user", "installer"], true, console, env), Is.Zero);
        var target = new SqlConnectionStringBuilder(env.Connection!);
        AssertConnection(target, @"other\instance", "newCompany", false, "installer");
        Assert.That(target.Password == NewPassword && !target.PersistSecurityInfo, Is.True);
        Assert.That(target.Authentication, Is.EqualTo(SqlAuthenticationMethod.NotSpecified));
        Assert.That(env.IdentityConnection == env.Connection, Is.True);
        Assert.That(console.Passwords, Is.Empty);
        Assert.That(console.RenderedOutput, Does.Contain(@"WARNING: The kit site uses example/company from Web.config. Tables created on other\instance/newCompany are not used until Web.config points there.")
            .And.Contain("SQL login password (visible while you type): ********").And.Contain("login: SQL login installer"));
        AssertPasswordsHidden(console);
    }

    [TestCase(true, "", false, "kit-user")]
    [TestCase(true, "2", true, "")]
    [TestCase(true, "3", false, "installer")]
    [TestCase(false, "", true, "")]
    [TestCase(false, "2", false, "installer")]
    public async Task Database_prompts_override_the_target_and_choose_the_login(bool webSql, string choice, bool windows, string user)
    {
        var env = new Fake(webConnection: webSql ? WebConnection : WebConnection.Replace("Authentication=Sql Password", "Integrated Security=True"));
        var lines = user == "installer" ? new[] { "other", "newCompany", choice, user, "yes" } : ["other", "newCompany", choice, "yes"];
        var console = new ServerSetupTests.Input(lines) { Secret = NewPassword };
        Assert.That(await ProvisionRunner.Run(DatabaseCommand, true, console, env), Is.Zero);
        var target = new SqlConnectionStringBuilder(env.Connection!);
        AssertConnection(target, "other", "newCompany", windows, user);
        var expectedPassword = windows ? "" : user == "kit-user" ? WebPassword : NewPassword;
        Assert.That(target.Password == expectedPassword, Is.True);
        Assert.That(env.IdentityConnection == env.Connection, Is.True);
        Assert.That(console.RenderedOutput, Does.Contain("SQL Server [example]").And.Contain("Database [company]")
            .And.Contain(webSql ? "1) the SQL login in Web.config (kit-user) 2) my Windows login 3) another SQL login" : "1) my Windows login 2) another SQL login")
            .And.Contain("WARNING: The kit site uses example/company from Web.config.").And.Contain("Continue? yes/no"));
        AssertPasswordsHidden(console);
        Assert.That(env.Probes, Is.Empty);
    }

    [TestCase(false, "3")]
    [TestCase(true, "4")]
    public async Task Menu_paste_replaces_the_web_connection_and_probes_before_confirmation(bool webSql, string choice)
    {
        var env = new Fake(webConnection: webSql ? WebConnection : "Server=example;Database=company;Integrated Security=True")
        {
            DatabaseExists = !webSql
        };
        var input = webSql ? PasteWithPassword : PasteWindows;
        var console = new ServerSetupTests.Input("", "", choice, "yes") { Passwords = new([input]) };
        Assert.That(await ProvisionRunner.Run(DatabaseCommand, true, console, env), Is.Zero);

        var probe = env.Probes.Single();
        Assert.That(probe.Database, Is.EqualTo("Company West-1"));
        AssertPaste(probe.Connection, "master", webSql);
        AssertPaste(env.Connection!, "Company West-1", webSql);
        Assert.That(env.Connection == env.IdentityConnection, Is.True);
        Assert.That(console.Passwords, Is.Empty);
        Assert.That(env.Executed!.Contains(NewPassword, StringComparison.Ordinal), Is.False);
        var output = console.RenderedOutput;
        Assert.That(output, Does.Contain(choice + ") paste a connection string")
            .And.Contain("WARNING: The kit site uses example/company from Web.config. Tables created on other/Company West-1")
            .And.Contain(webSql ? "Database Company West-1 does not exist yet." : "Database Company West-1 exists.")
            .And.Contain("The password shows while you paste and becomes ******** after Enter. It is kept in memory only and never saved."));
        Assert.That(output.IndexOf("Paste the connection string on ONE line", StringComparison.Ordinal),
            Is.InRange(0, output.IndexOf("SQL connection string (visible while you type)", StringComparison.Ordinal) - 1));
        Assert.That(output.IndexOf("OK SQL connection test passed", StringComparison.Ordinal),
            Is.InRange(0, output.IndexOf("Continue? yes/no", StringComparison.Ordinal) - 1));
        if (webSql) Assert.That(output, Does.Contain("Password=********"));
        AssertPasteSecretsHidden(console);
    }

    [Test]
    public async Task Cli_connection_string_prompts_for_sql_password_even_with_yes()
    {
        var env = new Fake();
        var console = new ServerSetupTests.Input { Passwords = new([NewPassword]) };
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--yes", "--connection-string", PasteSql], true, console, env), Is.Zero);
        AssertPaste(env.Probes.Single().Connection, "master", true);
        AssertPaste(env.Connection!, "Company West-1", true);
        Assert.That(env.IdentityConnection == env.Connection, Is.True);
        Assert.That(console.RenderedOutput, Does.Contain("SQL login password (visible while you type): ********").And.Not.Contain("SQL Server ["));
        AssertPasteSecretsHidden(console);
    }

    [TestCase("Password", NewPassword)]
    [TestCase("pWd", "")]
    public async Task Cli_connection_string_refuses_password_keywords_before_asking_questions(string keyword, string password)
    {
        var env = new Fake();
        var console = new ServerSetupTests.Input();
        Assert.That(await ProvisionRunner.Run(["database", "--connection-string", PasteSql + ";" + keyword + "=" + password], true, console, env), Is.EqualTo(1));
        Assert.That(console.RenderedOutput, Does.Contain("Remove the password from --connection-string. The tool asks for it, so it never appears in the command history or process list."));
        Assert.That(env.Probes, Is.Empty);
        Assert.That(env.Connection, Is.Null);
        AssertPasteSecretsHidden(console);
    }

    [TestCase("--sql-server", "server")]
    [TestCase("--database", "database")]
    [TestCase("--sql-user", "installer")]
    [TestCase("--trust-server-certificate", null)]
    public async Task Cli_connection_string_conflicts_with_other_sql_options(string option, string? value)
    {
        var console = new ServerSetupTests.Input();
        var args = new[] { "database", "--connection-string", PasteWindows, option };
        if (value is not null) args = [.. args, value];
        Assert.That(await ProvisionRunner.Run(args, true, console, new Fake()), Is.EqualTo(1));
        Assert.That(console.RenderedOutput, Does.Contain("Use --connection-string or the separate SQL options, not both."));
        Assert.That(console.RenderedOutput.Contains(PasteWindows, StringComparison.Ordinal), Is.False);
    }

    [TestCase("", 0)]
    [TestCase("2", 3)]
    public async Task Menu_paste_refused_login_can_retry_or_cancel(string answer, int exit)
    {
        var console = new ServerSetupTests.Input("", "", "4", answer, "yes")
        {
            Passwords = new(exit == 0 ? [PasteWithPassword, PasteWindows] : [PasteWithPassword])
        };
        var env = new Fake();
        env.ProbeErrors.Enqueue(Refusal(18456, PasteWithPassword));

        Assert.That(await ProvisionRunner.Run(DatabaseCommand, true, console, env), Is.EqualTo(exit));
        Assert.That(console.RenderedOutput, Does.Contain(RetryPrompt).And.Contain("SQL Server refused the login or its password."));
        Assert.That(env.Probes, Has.Count.EqualTo(exit == 0 ? 2 : 1));
        if (exit == 0) AssertPaste(env.Connection!, "Company West-1", false);
        else
        {
            Assert.That(env.Connection, Is.Null);
            Assert.That(env.IdentityConnection, Is.Null);
            Assert.That(console.RenderedOutput, Does.Not.Contain("Continue? yes/no"));
        }
        AssertPasteSecretsHidden(console);
    }

    [TestCase(18456, "SQL Server refused the login or its password.")]
    [TestCase(53, "Cannot reach SQL Server other (SQL error 53).")]
    public async Task Cli_connection_string_probe_failure_exits_without_confirmation(int sqlError, string reason)
    {
        var console = new ServerSetupTests.Input { Passwords = new([NewPassword]) };
        var env = new Fake();
        env.ProbeErrors.Enqueue(Refusal(sqlError, PasteWithPassword));
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--connection-string", PasteSql], true, console, env), Is.EqualTo(2));
        Assert.That(console.RenderedOutput, Does.Contain(reason).And.Not.Contain(RetryPrompt).And.Not.Contain("Continue? yes/no"));
        Assert.That(env.Connection, Is.Null);
        AssertPasteSecretsHidden(console);
    }

    [Test]
    public async Task Cli_connection_string_keeps_company_database_name_validation()
    {
        var console = new ServerSetupTests.Input();
        var env = new Fake();
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--connection-string", PasteWindows.Replace("Company West-1", "invalid]name", StringComparison.Ordinal)],
            true, console, env), Is.EqualTo(1));
        Assert.That(console.RenderedOutput, Does.Contain("Enter a valid database name"));
        Assert.That(env.Probes, Is.Empty);
    }

    [Test]
    public async Task Pasted_connection_suppresses_custom_sql_error_text()
    {
        var console = new ServerSetupTests.Input("", "", "4", "yes") { Passwords = new([PasteWithPassword]) };
        var env = new Fake(sqlError: Refusal(50018, PasteWithPassword));
        Assert.That(await ProvisionRunner.Run(DatabaseCommand, true, console, env), Is.EqualTo(1));
        Assert.That(console.RenderedOutput, Does.Contain("SQL Server refused the company database setup (SQL error 50018)."));
        AssertPasteSecretsHidden(console);
    }

    [TestCase(18456, false, "SQL Server example refused the login or its password.")]
    [TestCase(4060, false, "Database company does not exist on example, or the login cannot open it.")]
    [TestCase(4060, true, "Database company does not exist on example, or the login cannot open it.")]
    [TestCase(229, false, "The login cannot create tables in company. It needs db_owner (or db_ddladmin plus the grants in the SQL file).")]
    [TestCase(262, false, "The login cannot create tables in company.")]
    [TestCase(1031, false, "The login cannot create tables in company.")]
    [TestCase(2760, false, "The login cannot create tables in company.")]
    public async Task Database_maps_sql_errors_without_printing_exception_details(int number, bool identity, string message)
    {
        var error = Refusal(number, WebConnection);
        var env = new Fake(sqlError: identity ? null : error, identityError: identity ? error : null);
        var console = new ServerSetupTests.Input();
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--yes"], true, console, env), Is.EqualTo(1));
        Assert.That(console.RenderedOutput, Does.Contain(message).And.Not.Contain("DONE"));
        AssertPasswordsHidden(console);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Database_refuses_an_empty_instance_from_an_option_or_kept_prompt_default(bool option)
    {
        var env = new Fake(webConnection: WebConnection.Replace("Server=example", @"Server=.\"));
        var console = new ServerSetupTests.Input(option ? [] : [""]);
        var args = option ? [.. DatabaseCommand, "--sql-server", @".\", "--yes"] : DatabaseCommand;
        Assert.That(await ProvisionRunner.Run(args, true, console, env), Is.EqualTo(1));
        Assert.That(console.RenderedOutput, Does.Contain("SQL Server name \".\\\" has an empty instance name. Use . or localhost for the default instance, or .\\NAME for a named instance."));
        Assert.That(env.Connection, Is.Null);
    }

    [Test]
    public async Task Database_yes_uses_the_existing_web_config_server_without_revalidating_it()
    {
        var env = new Fake(webConnection: WebConnection.Replace("Server=example", @"Server=.\"));
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--yes"], true, new ServerSetupTests.Input(), env), Is.Zero);
        Assert.That(new SqlConnectionStringBuilder(env.Connection!).DataSource, Is.EqualTo(@".\"));
    }

    [TestCase("--database", "bad]name")]
    [TestCase("--sql-user", "bad;login")]
    [TestCase("--sql-password", "unused")]
    public async Task Database_refuses_invalid_options_before_running_sql(string option, string value)
    {
        var env = new Fake();
        Assert.That(await ProvisionRunner.Run([.. DatabaseCommand, "--yes", option, value], true, new ServerSetupTests.Input(), env), Is.EqualTo(1));
        Assert.That(env.Connection, Is.Null);
    }

    private static void AssertConnection(SqlConnectionStringBuilder target, string server, string database, bool windows, string user)
    {
        Assert.That(target.DataSource, Is.EqualTo(server));
        Assert.That(target.InitialCatalog, Is.EqualTo(database));
        Assert.That(target.IntegratedSecurity, Is.EqualTo(windows));
        Assert.That(target.UserID, Is.EqualTo(user));
        Assert.That(target.Encrypt, Is.EqualTo(SqlConnectionEncryptOption.Mandatory));
        Assert.That(target.TrustServerCertificate, Is.True);
    }

    private static void AssertPaste(string connection, string database, bool sqlLogin)
    {
        var target = new SqlConnectionStringBuilder(connection);
        Assert.That(target.DataSource, Is.EqualTo("other"));
        Assert.That(target.InitialCatalog, Is.EqualTo(database));
        Assert.That(target.IntegratedSecurity, Is.EqualTo(!sqlLogin));
        Assert.That(target.UserID, Is.EqualTo(sqlLogin ? "installer" : ""));
        Assert.That(target.Password == (sqlLogin ? NewPassword : ""), Is.True);
        Assert.That(target.PersistSecurityInfo, Is.False);
        Assert.That(target.Authentication, Is.EqualTo(SqlAuthenticationMethod.NotSpecified));
        Assert.That(target.Encrypt, Is.EqualTo(SqlConnectionEncryptOption.Optional));
        Assert.That(target.TrustServerCertificate, Is.False);
        Assert.That(target.MultiSubnetFailover, Is.True);
        Assert.That(target.ConnectTimeout, Is.EqualTo(27));
        Assert.That(target.ApplicationName, Is.EqualTo("Kit Test"));
    }

    private static void AssertPasteSecretsHidden(ServerSetupTests.Input console)
    {
        var output = console.RenderedOutput;
        Assert.That(output.Contains(WebPassword, StringComparison.Ordinal) || output.Contains(NewPassword, StringComparison.Ordinal)
            || output.Contains(PasteWithPassword, StringComparison.Ordinal), Is.False);
    }

    private static void AssertPasswordsHidden(ServerSetupTests.Input console)
    {
        var output = console.RenderedOutput;
        Assert.That(!output.Contains(WebPassword, StringComparison.Ordinal) && !output.Contains(NewPassword, StringComparison.Ordinal), Is.True);
        Assert.That(output.Contains("Password=", StringComparison.Ordinal), Is.False);
    }
    [TestCase("yes", true)]
    [TestCase("no", false)]
    [TestCase("", false)]
    public void Windows_registration_keeps_yes_no_confirmation(string answer, bool execute)
    {
        var env = new Fake(); var console = new ServerSetupTests.Input(answer);
        Assert.That(ConsumerRegistration.RunNow(RegistrationConnection + ";Integrated Security=True", "SQL", env, console), Is.EqualTo(execute));
        Assert.That(env.Executed, Is.EqualTo(execute ? "SQL" : null));
        var output = string.Join('\n', console.Output);
        Assert.That(output, Does.Contain("with your Windows login (needs db_owner on the DocAi database)? yes/no [no]")
            .And.Not.Contain(RegistrationPassword).And.Not.Contain("Password="));
        if (execute) AssertWindowsConnection(env.Connection!);
    }

    [TestCase("1", true)]
    [TestCase("2", true)]
    [TestCase("3", false)]
    [TestCase("", false)]
    public void Sql_registration_uses_the_selected_connection_or_defers(string answer, bool execute)
    {
        var env = new Fake(); var console = new ServerSetupTests.Input(answer);
        Assert.That(ConsumerRegistration.RunNow(RegistrationConnection, "SQL", env, console), Is.EqualTo(execute));
        Assert.That(env.Executed, Is.EqualTo(execute ? "SQL" : null));
        var output = string.Join('\n', console.Output);
        Assert.That(output, Does.Contain("Run the registration SQL on example/company: 1) with the DocAi service SQL login from the configuration 2) with my Windows login 3) not now (give the SQL file to the DBA) [3]")
            .And.Not.Contain(RegistrationPassword).And.Not.Contain("Password="));
        if (answer == "1") Assert.That(env.Connection, Is.EqualTo(RegistrationConnection));
        if (answer == "2") AssertWindowsConnection(env.Connection!);
        if (!execute) Assert.That(env.Connection, Is.Null);
    }

    [TestCase(18456, typeof(CliRefusal))]
    [TestCase(50018, typeof(CliRefusal))]
    [TestCase(53, typeof(CliEnvironment))]
    public void Service_login_errors_suppress_sql_details(int sqlError, Type expectedException)
    {
        var env = new Fake(sqlError: Refusal(sqlError, RegistrationConnection));
        var console = new ServerSetupTests.Input("1");
        var error = Assert.Throws(expectedException, () => ConsumerRegistration.RunNow(RegistrationConnection, "SQL", env, console));
        Assert.That(error!.ToString(), Does.Not.Contain(RegistrationPassword).And.Not.Contain("Password="));
        Assert.That(string.Join('\n', console.Output), Does.Not.Contain(RegistrationPassword).And.Not.Contain("Password=").And.Not.Contain("DONE"));
    }

    private static void AssertWindowsConnection(string connection)
    {
        var target = new SqlConnectionStringBuilder(connection);
        Assert.That(target.IntegratedSecurity, Is.True);
        Assert.That(target.Password, Is.Empty);
        Assert.That(target.UserID, Is.Empty);
    }
}
