using System.Reflection;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ISTDocAi.Provisioning;
using ISTDocAi.DevSetup;
using Microsoft.Data.SqlClient;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
public sealed class ServerSetupTests
{
    [Test]
    public async Task Production_enables_price_refresh_with_approved_defaults()
    {
        var env = new Fake(); await Install(env);
        var root = JsonNode.Parse(env.Files[@"C:\install\appsettings.Production.json"])!;
        Assert.That((bool)root["AzurePriceRefresh"]!["Enabled"]!, Is.True);
        Assert.That((string)root["AzurePriceRefresh"]!["Interval"]!, Is.EqualTo("12:00:00"));
        Assert.That((string)root["AzurePriceRefresh"]!["StartupDelay"]!, Is.EqualTo("00:01:00"));
    }
    internal sealed class Input(params string[] lines) : IProvisionConsole
    {
        private readonly Queue<string> input = new(lines);
        public readonly List<string> Output = [];
        public string Secret = "";
        public Queue<string>? Passwords;
        private int secretPosition;
        private readonly StringBuilder terminal = new();
        private int cursor;
        public string RenderedOutput => terminal.ToString();
        public string? ReadLine() => input.Count > 0 ? input.Dequeue() : throw new AssertionException("Unexpected question: " + string.Join("\n", Output));
        public ConsoleKeyInfo ReadKey()
        {
            var value = Passwords is null ? Secret : Passwords.Peek();
            if (secretPosition < value.Length) return new(value[secretPosition++], ConsoleKey.A, false, false, false);
            Passwords?.Dequeue();
            secretPosition = 0; return new('\r', ConsoleKey.Enter, false, false, false);
        }
        public void Write(string text)
        {
            Output.Add(text);
            foreach (var character in text)
            {
                if (character == '\b') { cursor--; continue; }
                if (cursor == terminal.Length) terminal.Append(character);
                else terminal[cursor] = character;
                cursor++;
            }
        }
        public void WriteLine(string text)
        {
            Output.Add(text);
            terminal.AppendLine(text);
            cursor = terminal.Length;
        }
        public void ReplaceInput(int echoedLength, string replacement)
        {
            Output.RemoveRange(Output.Count - echoedLength, echoedLength);
            cursor -= echoedLength;
            terminal.Length = cursor;
            if (replacement.Length > 0) Write(replacement);
        }
    }
    internal sealed class Fake : ServerEnvironment
    {
        public override string StateRoot => @"C:\fake-state";
        public override string ExecutableFolder => @"C:\package";
        public override bool Elevated => IsElevated;
        public readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Resources = [];
        public readonly List<string> Calls = [];
        public readonly List<string[]> Saved = [];
        public bool IsElevated = true, Hosting = true, Login, Binding, FailPfx, MissingIis, FailCopy;
        public int HttpCode = 200;
        public bool ReadKey, ReadSecrets;
        public DateTimeOffset Expiry = DateTimeOffset.UtcNow.AddYears(1);
        public Fake()
        {
            Files[Path.Combine(ExecutableFolder, "app", "ISTDocAi.UI.Server.dll")] = "dll";
            Files[Path.Combine(ExecutableFolder, "app", "appsettings.json")] = "{\"Keep\":true}";
            Files[Path.Combine(ExecutableFolder, "server-settings.json")] = JsonSerializer.Serialize(Settings, ServerSetupRunner.Json);
        }
        public static ServerSettings Settings => new(Guid.Empty.ToString(), Guid.Empty.ToString(), new string('A', 40), DateTimeOffset.UtcNow.AddYears(1), "https://blob.example/", "https://di.example/", "1", DateTimeOffset.UtcNow);
        public override bool Exists(string path) => Files.ContainsKey(path);
        public bool DenyRead, FailLogin, FailSql;
        public int LoginCreationError, AppLoginError;
        public Exception? ProbeError;
        public bool ProbeDatabaseExists = true;
        public readonly List<string> SqlProbes = [];
        public readonly List<string> ProbedDatabases = [];
        public readonly List<(string Action, string Connection, string Login)> LoginActions = [];
        public readonly List<(string Connection, string Text, SqlParameter[] Parameters)> SqlCommands = [];
        public readonly List<string> AppChecks = [];
        public string? ModelConnection;
        public readonly List<(string Path, string Account)> ProtectedConfigurations = [];
        public int AzureCode;
        public string[]? AzureCall;
        public ServerInstall? AzureInstall;
        public override Task<int> AzureIdentity(string[] args, ServerInstall? installed, IProvisionConsole console)
        {
            (AzureCall, AzureInstall) = (args, installed);
            return Task.FromResult(AzureCode);
        }
        public override string Read(string path) => DenyRead ? throw new UnauthorizedAccessException() : Files[path];
        public override byte[] ReadBytes(string path) => System.Text.Encoding.UTF8.GetBytes(Read(path));
        public override void WriteBytes(string path, byte[] bytes) => Write(path, System.Text.Encoding.UTF8.GetString(bytes));
        public override IEnumerable<string> EnumerateFiles(string folder) => this.Files.Keys.Where(p => p.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)).ToArray();
        public override void Write(string path, string content) { Calls.Add("write:" + path); Files[path] = content; }
        public override void WriteProtectedConfiguration(string path, byte[] bytes, string account)
        {
            ProtectedConfigurations.Add((path, account));
            Write(path, Encoding.UTF8.GetString(bytes));
        }
        public override void Plain(string path) { }
        private sealed class NoLock : IDisposable { public void Dispose() { } }
        public int Locks;
        public override IDisposable Lock() { Locks++; return new NoLock(); }
        public override void Save(ServerJournal journal) { Saved.Add(journal.Started.ToArray()); Files[JournalPath] = JsonSerializer.Serialize(journal); }
        public override void DeleteJournal() { Calls.Add("delete-journal"); Files.Remove(JournalPath); }
        public override void CreateFolder(string path) { Calls.Add("folder:" + path); Files[path] = ""; }
        public override void CopyExecutable(string path) { Calls.Add("exe"); Files[path] = "exe"; }
        public override void CopyApp(string source, string target, bool update)
        {
            Calls.Add(update ? "update" : "copy");
            if (FailCopy) throw new CliEnvironment("simulated interruption");
            Files[target] = "";
            foreach (var item in Files.Where(f => f.Key.StartsWith(source + "\\", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                var name = item.Key[(source.Length + 1)..];
                if (update && name == "appsettings.Production.json") continue;
                Files[Path.Combine(target, name)] = item.Value;
            }
        }
        public override void DeleteFolder(string folder) { Calls.Add("delete-folder:" + folder); Files.Remove(folder); }
        public override bool ResourceExists(string type, string name) => Resources.Contains(type + ":" + name);
        public override bool BindingExists(ServerInstall i) => Binding;
        public override bool BindingMatches(ServerInstall i) => Binding;
        public override bool IisBindingExists(ServerInstall i) => false;
        public override string Iis(params string[] args)
        {
            if (args[0] != "list" || args.Contains("/xml")) Calls.Add(string.Join(" ", args));
            if (args[0] == "add" && args[1] == "apppool") Resources.Add("apppool:" + args[2][6..]);
            if (args[0] == "add" && args[1] == "site") Resources.Add("site:" + args[2][6..]);
            return "Started";
        }
        public override SetupProcess Process(string executable, params string[] args)
        {
            Calls.Add(executable + " " + string.Join(" ", args));
            if (executable == "netsh.exe") Binding = args.Contains("add");
            return new(0, "");
        }
        public readonly List<(string Pool, string Account)> PoolIdentities = [];
        public override void SetPoolIdentity(string pool, string account, string password)
        {
            PoolIdentities.Add((pool, account));
        }
        public override string[] MissingFeatures() => MissingIis ? ["IIS-ApplicationInit"] : [];
        public override void EnableFeatures(string[] features) => Calls.Add("dism:" + string.Join(',', features));
        public override bool HostingReady() => Hosting;
        public TlsCertificate HttpsCertificate = new("CN=docai.example", DateTimeOffset.UtcNow.AddYears(1), new string('B', 40), true, "docai.example", false);
        public override IReadOnlyList<TlsCertificate> Certificates() => [HttpsCertificate];
        public override string ValidatePfx(string path, string password) => FailPfx ? throw new CliRefusal("PFX password is wrong or the file is not a valid PFX.") : Settings.Thumbprint;
        public override void ImportPfx(string path, string password) => Calls.Add("import");
        public bool CertPresent;
        public override bool CertificatePresent(string thumbprint) => CertPresent;
        public override bool KeyRead(string thumb, string account) => ReadKey;
        public override bool SecretsAcl(string path, string account) => ReadSecrets;
        public override DateTimeOffset CertificateExpiry(string thumb) => Expiry;
        public override void KeyRule(string thumb, string account, bool remove) => Calls.Add(remove ? "remove-key-read" : "key-read");
        public override void FolderAcl(string folder, string account, bool modify) => Calls.Add("acl:" + folder + ":" + modify);
        public override void IsolateEnvironment(string folder) => Calls.Add("isolate:" + folder);
        public bool? LoginRole = true;
        public override bool? LoginDbCreator(string connectionString, string login)
        {
            LoginActions.Add(("dbcreator", connectionString, login));
            return LoginRole;
        }
        public override bool LoginExists(string connectionString, string login)
        {
            LoginActions.Add(("exists", connectionString, login));
            return FailLogin ? throw KitDatabaseTests.Refusal(53) : Login;
        }
        public override void Sql(string connection, string sql) => Sql(connection, sql, []);
        public override void Sql(string connectionString, string sql, params SqlParameter[] parameters)
        {
            Calls.Add("sql");
            SqlCommands.Add((connectionString, sql, parameters));
            if (FailSql) throw KitDatabaseTests.Refusal(18456);
            if (LoginCreationError != 0) throw KitDatabaseTests.Refusal(LoginCreationError);
            Login = true;
        }
        public override void VerifyAppLogin(string connectionString)
        {
            Calls.Add("verify-app-login");
            AppChecks.Add(connectionString);
            if (AppLoginError != 0) throw KitDatabaseTests.Refusal(AppLoginError);
        }
        public override bool OpenSqlProbe(string connectionString, string database)
        {
            SqlProbes.Add(connectionString);
            ProbedDatabases.Add(database);
            if (SqlProbes.Count == 1 && ProbeError is not null) throw ProbeError;
            return ProbeDatabaseExists;
        }
        public override Task<int> Http(string url) => Task.FromResult(HttpCode);
        public HttpsTrust HttpsResult = new(true, "CN=docai.example", "Example CA", DateTimeOffset.UtcNow.AddYears(1), true, true, "");
        public override Task<HttpsTrust> HttpsTrust(string url) => Task.FromResult(HttpsResult);
        public List<ActiveModel>? Models = [new("bl-v4", "BL", false), new("manifest-v4", "MANIFEST", false), new("IST-Classifier-v8", "AUTO", true)];
        public readonly Dictionary<string, int> AzureStatus = [];
        public override IReadOnlyList<ActiveModel> ActiveModels(string connectionString)
        {
            ModelConnection = connectionString;
            return Models ?? throw KitDatabaseTests.Refusal(4060);
        }
        public override Task<int> ModelOnAzure(ServerInstall i, string endpoint, ActiveModel model)
        { Assert.That(endpoint, Is.EqualTo("https://di.example/")); return Task.FromResult(AzureStatus.GetValueOrDefault(model.Id, 200)); }
        public override Task Delay() => Task.CompletedTask;
    }
    private static Input InstallInput(string sql = "1") => new("", "", "docai.example", "", "", @"C:\install", "", "", "sql.example", "", "no", "", @"C:\identity.pfx", "", sql);
    private static async Task Install(Fake env)
    {
        var c = InstallInput(); Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.Zero, string.Join('\n', c.Output));
    }
    [Test]
    public async Task Domain_identity_targets_only_selected_pool_without_password_in_arguments_output_or_journal()
    {
        var env = new Fake();
        var c = new Input("", "", "docai.example", "", "", @"C:\install", @"DOMAIN\service", "", "sql.example", "", "no", "", @"C:\identity.pfx", "", "1") { Secret = "secret<&value" };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.Zero, string.Join('\n', c.Output));
        Assert.That(env.PoolIdentities, Is.EqualTo(new[] { ("ISTDocAi", @"DOMAIN\service") }));
        Assert.That(env.Calls.Any(call => call.Contains("applicationPools", StringComparison.Ordinal) &&
            (call.Contains("/in", StringComparison.Ordinal) || call.StartsWith("list config", StringComparison.Ordinal))), Is.False);
        Assert.That(string.Join('\n', env.Calls.Concat(c.Output).Concat(env.Files.Values)), Does.Not.Contain(c.Secret));
        Assert.That(string.Join('\n', env.Calls), Does.Not.Contain("/processModel.password:"));
        Assert.That(string.Join('\n', env.Calls), Does.Not.Contain("/processModel.identityType:SpecificUser"));
    }
    public sealed class IdentityProperty(object value)
    {
        public object Value { get; set; } = value;
    }
    public sealed class IdentityElement(string name)
    {
        public readonly Dictionary<string, IdentityProperty> Properties = new()
        {
            ["name"] = new(name), ["identityType"] = new(4), ["userName"] = new(""), ["password"] = new("")
        };
        public IdentityProperty GetPropertyByName(string key) => Properties[key];
        public IdentityElement GetElementByName(string key)
        {
            Assert.That(key, Is.EqualTo("processModel")); return this;
        }
    }
    public sealed class IdentityCollection(params string[] names)
    {
        public IdentityElement[] Elements { get; } = names.Select(name => new IdentityElement(name)).ToArray();
        public int Count => Elements.Length;
        public IdentityElement Item(int index) => Elements[index];
    }
    public sealed class IdentityManager(params string[] names)
    {
        public string CommitPath { get; set; } = "";
        public IdentityCollection Collection { get; } = new(names);
        public int Commits;
        public bool Fail;
        public IdentityManager GetAdminSection(string section, string path)
        {
            Assert.That(section, Is.EqualTo("system.applicationHost/applicationPools"));
            Assert.That(path, Is.EqualTo("MACHINE/WEBROOT/APPHOST")); return this;
        }
        public void CommitChanges()
        {
            if (Fail) throw new System.Runtime.InteropServices.COMException("secret<&value");
            Commits++;
        }
    }
    private sealed class IdentityTransport(params string[] names) : ServerEnvironment
    {
        public IdentityManager Manager { get; } = new(names);
        protected override object CreateIisManager() => Manager;
        public override SetupProcess Process(string executable, params string[] args) => throw new AssertionException("Identity must not launch a process.");
    }
    [TestCase(false)][TestCase(true)]
    public void Identity_transport_sends_only_target_pool_and_suppresses_failure_details(bool fail)
    {
        var env = new IdentityTransport("OtherPool", "chosenpool"); env.Manager.Fail = fail;
        const string password = "secret<&value";
        if (fail)
        {
            var error = Assert.Throws<CliEnvironment>(() => env.SetPoolIdentity("ChosenPool", @"DOMAIN\service", password));
            Assert.That(error!.ToString(), Does.Not.Contain(password));
        }
        else env.SetPoolIdentity("ChosenPool", @"DOMAIN\service", password);
        Assert.That(env.Manager.CommitPath, Is.EqualTo("MACHINE/WEBROOT/APPHOST"));
        Assert.That(env.Manager.Commits, Is.EqualTo(fail ? 0 : 1));
        var other = env.Manager.Collection.Elements[0];
        Assert.That(other.Properties["identityType"].Value, Is.EqualTo(4));
        Assert.That(other.Properties["userName"].Value, Is.EqualTo(""));
        Assert.That(other.Properties["password"].Value, Is.EqualTo(""));
        var model = env.Manager.Collection.Elements[1];
        Assert.That(model.Properties["identityType"].Value, Is.EqualTo(3));
        Assert.That(model.Properties["userName"].Value, Is.EqualTo(@"DOMAIN\service"));
        Assert.That(model.Properties["password"].Value, Is.EqualTo(password));
    }
    [TestCase(false)][TestCase(true)]
    public void Identity_transport_refuses_missing_or_duplicate_pool_without_commit(bool duplicate)
    {
        var env = duplicate ? new IdentityTransport("ChosenPool", "CHOSENPOOL") : new IdentityTransport("OtherPool");
        Assert.Throws<CliEnvironment>(() => env.SetPoolIdentity("ChosenPool", @"DOMAIN\service", "secret<&value"));
        Assert.That(env.Manager.Commits, Is.Zero);
        Assert.That(env.Manager.Collection.Elements.All(element => (int)element.Properties["identityType"].Value == 4), Is.True);
    }
    [Test]
    public async Task Application_pool_identity_does_not_use_specific_user_api()
    {
        var env = new Fake(); await Install(env);
        Assert.That(env.PoolIdentities, Is.Empty);
        Assert.That(string.Join(' ', env.Calls), Does.Contain("/processModel.identityType:ApplicationPoolIdentity"));
    }
    [TestCase(true, 0)][TestCase(null, 0)][TestCase(false, 1)]
    public async Task Dba_confirmation_verifies_when_visible_and_records_acceptance(bool? role, int code)
    {
        var env = new Fake { LoginRole = role };
        var c = InstallInput("2");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.EqualTo(code));
        Assert.That(env.Calls, Does.Not.Contain("sql"));
        Assert.That(ServerSetupRunner.Load(env)!.LoginDbaConfirmed, Is.EqualTo(code == 0));
        if (role is null) Assert.That(string.Join('\n', c.Output), Does.Contain("could not be verified"));
    }
    [TestCase(false)][TestCase(true)]
    public async Task Sql_connection_failures_have_actionable_safe_message(bool duringRun)
    {
        var env = new Fake { FailLogin = !duringRun, FailSql = duringRun }; var c = InstallInput();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.EqualTo(duringRun ? 1 : 2));
        Assert.That(string.Join('\n', c.Output), Does.Contain(duringRun
            ? "SQL Server refused the setup login or its password."
            : "Cannot connect to SQL Server 'sql.example' with the chosen setup login.").And.Not.Contain("details suppressed").And.Not.Contain("ConnectionString"));
    }
    [TestCase("check")][TestCase("apply")]
    public async Task Private_journal_denied_has_administrator_message(string command)
    {
        var env = new Fake(); await Install(env); env.DenyRead = true; var c = new Input();
        Assert.That(await ServerSetupRunner.Execute([command], env, c), Is.EqualTo(2));
        Assert.That(c.Output, Does.Contain("Run from an administrator terminal."));
    }
    [Test]
    public async Task Check_requires_elevation()
    {
        var c = new Input();
        Assert.That(await ServerSetupRunner.Execute(["check"], new Fake { IsElevated = false }, c), Is.EqualTo(2));
        Assert.That(string.Join('\n', c.Output), Does.Contain("Run from an administrator terminal."));
    }
    [Test]
    public async Task Fresh_install_has_write_ahead_sequence_and_production_settings()
    {
        var env = new Fake(); await Install(env); var j = ServerSetupRunner.Load(env)!;
        Assert.That(j.Started, Is.EqualTo(ServerSetupModel.InstallSteps)); Assert.That(j.Done, Is.EqualTo(j.Started)); Assert.That(j.Complete, Is.True);
        Assert.That(env.Saved.Where(s => s.Length > 0).Select(s => s[^1]).Distinct(), Is.EqualTo(ServerSetupModel.InstallSteps));
        var json = JsonNode.Parse(env.Files[Path.Combine(j.Install.Folder, "appsettings.Production.json")])!;
        Assert.That(json["Keep"]!.GetValue<bool>(), Is.True);
        Assert.That(json["DocAi"]!["Identity"]!["StoreLocation"]!.GetValue<string>(), Is.EqualTo("LocalMachine"));
        Assert.That(json["DocAi"]!["Blob"]!["AccountUrl"]!.GetValue<string>(), Is.EqualTo(Fake.Settings.BlobEndpoint));
        Assert.That(json["DocAi"]!["Database"]!["MigrateOnStartup"]!.GetValue<bool>(), Is.True);
        var connection = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(json["ConnectionStrings"]!["DefaultConnection"]!.GetValue<string>());
        Assert.That(connection.IntegratedSecurity, Is.True); Assert.That(connection.TrustServerCertificate, Is.False); Assert.That(connection.Password, Is.Empty);
        Assert.That(string.Join('\n', env.Calls), Does.Contain("shutdownTimeLimit:00:03:30").And.Contain("idleTimeout:00:00:00").And.Contain("ASPNETCORE_ENVIRONMENT").And.Contain("preloadEnabled:true"));
    }
    [Test]
    public async Task Complete_rerun_has_no_mutations()
    {
        var env = new Fake(); await Install(env); env.Calls.Clear(); env.Saved.Clear();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, new Input()), Is.Zero);
        Assert.That(env.Calls, Is.Empty); Assert.That(env.Saved, Is.Empty);
    }
    [Test]
    public async Task Install_and_update_isolate_the_site_from_inherited_IIS_environment_variables()
    {
        var env = new Fake(); await Install(env);
        Assert.That(env.Calls, Has.Member(@"isolate:C:\install"));
        env.Calls.Clear();
        var c = new Input(""); Assert.That(await ServerSetupRunner.Execute(["update", "--yes"], env, c), Is.Zero, string.Join('\n', c.Output));
        Assert.That(env.Calls, Has.Member(@"isolate:C:\install"));
    }
    [Test]
    public void IsolateEnvironment_adds_one_clear_and_keeps_the_handler()
    {
        var folder = Path.Combine(Path.GetTempPath(), "IsolateTest_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "web.config");
            File.WriteAllText(path, """
                <?xml version="1.0" encoding="utf-8"?>
                <configuration><location path="." inheritInChildApplications="false"><system.webServer>
                <handlers><add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" /></handlers>
                <aspNetCore processPath="dotnet" arguments=".\ISTDocAi.UI.Server.dll" hostingModel="inprocess" />
                </system.webServer></location></configuration>
                """);
            new ServerEnvironment().IsolateEnvironment(folder); new ServerEnvironment().IsolateEnvironment(folder);
            var document = System.Xml.Linq.XDocument.Load(path);
            var variables = document.Descendants("aspNetCore").Single().Element("environmentVariables")!;
            Assert.That(variables.Elements().Select(e => e.Name.LocalName), Is.EqualTo(new[] { "clear" }));
            Assert.That(document.Descendants("add").Single().Attribute("modules")!.Value, Is.EqualTo("AspNetCoreModuleV2"));
        }
        finally { Directory.Delete(folder, true); }
    }
    [Test]
    public async Task Check_reports_missing_secrets_file_as_not_created_yet()
    {
        var env = new Fake { ReadKey = true }; await Install(env);
        var c = new Input(""); var code = await ServerSetupRunner.Execute(["check"], env, c);
        Assert.That(c.Output, Has.Some.Contains("secrets file: not created yet"));
        Assert.That(code, Is.Zero, string.Join('\n', c.Output));
    }
    [Test]
    public async Task Existing_identity_certificate_is_not_reimported_and_no_pfx_password_is_asked()
    {
        var env = new Fake { CertPresent = true, FailPfx = true };
        var c = InstallInput();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.Zero, string.Join('\n', c.Output));
        Assert.That(env.Calls, Does.Not.Contain("import"));
        Assert.That(c.Output, Has.Some.Contains("will not be imported again"));
        Assert.That(c.Output, Has.None.Contains("PFX password"));
        Assert.That(JsonSerializer.Deserialize<ServerJournal>(env.Files[env.JournalPath])!.CertificatePreexisting, Is.True);
    }
    [Test]
    public async Task Reinstall_after_remove_reuses_tool_owned_state_folders()
    {
        var env = new Fake(); await Install(env);
        Assert.That(env.Files.Keys, Has.Member(Path.Combine(env.StateRoot, "secrets", ServerSetupRunner.OwnedMarker)));
        Assert.That(env.Files.Keys, Has.Member(Path.Combine(env.StateRoot, "logs", ServerSetupRunner.OwnedMarker)));
        env.Files[Path.Combine(env.StateRoot, "secrets")] = ""; env.Files[Path.Combine(env.StateRoot, "logs")] = "";
        var r = new Input(""); Assert.That(await ServerSetupRunner.Execute(["remove", "--yes"], env, r), Is.Zero, string.Join('\n', r.Output));
        env.Resources.Clear(); env.Login = false; env.Binding = false;
        var c = InstallInput(); Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.Zero, string.Join('\n', c.Output));
    }
    [TestCase("secrets")][TestCase("logs")]
    public async Task Unowned_state_folders_are_refused(string folder)
    {
        var env = new Fake();
        env.Files[Path.Combine(env.StateRoot, folder)] = "";
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, InstallInput()), Is.EqualTo(1));
        Assert.That(env.Calls, Is.Empty); Assert.That(env.Saved, Is.Empty);
    }
    [Test]
    public async Task Partial_install_resumes_remaining_steps()
    {
        var env = new Fake { FailCopy = true };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, InstallInput()), Is.EqualTo(2));
        env.FailCopy = false; env.Calls.Clear();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, new Input("", "1")), Is.Zero);
        Assert.That(env.Calls, Does.Not.Contain("import").And.Not.Contain("key-read"));
    }
    [TestCase("site")][TestCase("apppool")][TestCase("folder")][TestCase("login")][TestCase("binding")]
    public async Task Unowned_resources_are_refused(string type)
    {
        var env = new Fake();
        if (type == "folder") env.Files[@"C:\install"] = "";
        else if (type == "login") env.Login = true;
        else if (type == "binding") env.Binding = true;
        else env.Resources.Add(type + ":ISTDocAi");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, InstallInput()), Is.EqualTo(1));
        Assert.That(env.Calls, Is.Empty); Assert.That(env.Saved, Is.Empty);
    }
    [Test]
    public async Task Dba_handoff_stops_before_start_and_can_resume_after_external_login()
    {
        var env = new Fake(); Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, InstallInput("3")), Is.EqualTo(2));
        Assert.That(env.Files.Keys, Has.Some.EndsWith("app-login.sql")); Assert.That(env.Calls, Has.None.StartsWith("start "));
        env.Login = true;
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, new Input("2", "")), Is.Zero);
        Assert.That(ServerSetupRunner.Load(env)!.LoginCreated, Is.False);
    }
    [Test]
    public async Task Wrong_pfx_has_clear_message_and_no_journal()
    {
        var env = new Fake { FailPfx = true }; var c = InstallInput();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.EqualTo(1));
        Assert.That(c.Output, Does.Contain("PFX password is wrong or the file is not a valid PFX.")); Assert.That(env.Saved, Is.Empty);
    }
    [Test]
    public async Task Missing_hosting_bundle_is_action_needed()
    {
        var env = new Fake { Hosting = false }; var c = new Input();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.EqualTo(2));
        Assert.That(string.Join('\n', c.Output), Does.Contain("https://dotnet.microsoft.com/download/dotnet/10.0")); Assert.That(env.Saved, Is.Empty);
    }
    [Test]
    public async Task Missing_iis_requires_separate_confirmation_despite_yes()
    {
        var env = new Fake { MissingIis = true, Hosting = false };
        var input = new Input("yes", "", "", "docai.example", "", "", InstallFolder, "", "", "sql.example", "", "no", "", @"C:\identity.pfx");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(2));
        Assert.That(env.Calls, Does.Contain("dism:IIS-ApplicationInit"));
    }
    [Test]
    public async Task Declining_iis_installation_does_not_enable_features()
    {
        var env = new Fake { MissingIis = true };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, new Input("no")), Is.EqualTo(2));
        Assert.That(env.Calls, Is.Empty);
    }
    [Test]
    public async Task Declining_certificate_warnings_leaves_IIS_and_setup_state_untouched()
    {
        var env = new Fake { MissingIis = true };
        env.HttpsCertificate = env.HttpsCertificate with { MachineTrusted = false, Development = true, Names = "localhost" };
        var c = new Input("yes", "", "", "docai.example", "", "", "");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.EqualTo(1));
        Assert.That(c.Output, Has.Some.Contains("names: localhost | expires").And.Some.EndsWith("NOT trusted by this machine | development certificate"));
        Assert.That(c.Output, Has.Some.EndsWith("It is a development certificate."));
        Assert.That(c.Output, Has.Member("WARNING: The certificate names do not include docai.example."));
        Assert.That(c.Output.Count(line => line.StartsWith("Use this certificate anyway?", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(c.Output, Does.Contain("Choose a trusted HTTPS certificate and rerun install."));
        Assert.That(env.Calls, Is.Empty);
        Assert.That(env.Saved, Is.Empty);
        Assert.That(env.Locks, Is.Zero);
    }
    [TestCase("docai.example", false)]
    [TestCase("kit.docai.example", true)]
    [TestCase("example", true)]
    public async Task Certificate_wildcard_matches_exactly_one_label(string host, bool mismatch)
    {
        var env = new Fake();
        env.HttpsCertificate = env.HttpsCertificate with { Names = "other.example, *.EXAMPLE" };
        string[] answers = ["", "", host, "", "", .. (mismatch ? new[] { "yes" } : Array.Empty<string>()),
            InstallFolder, "", "", "sql.example", "", "no", "", @"C:\identity.pfx", "", "1"];
        var c = new Input(answers);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.Zero);
        Assert.That(c.Output.Contains($"WARNING: The certificate names do not include {host}."), Is.EqualTo(mismatch));
    }
    [TestCase(@".\")]
    [TestCase(@"\instance")]
    public async Task Install_refuses_empty_SQL_server_or_instance_before_changes(string server)
    {
        var env = new Fake();
        var c = new Input("", "", "docai.example", "", "", InstallFolder, "", "", server);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.EqualTo(1));
        Assert.That(c.Output, Has.Member($"SQL Server name \"{server}\" has an empty instance name. Use . or localhost for the default instance, or .\\NAME for a named instance."));
        Assert.That(env.Saved, Is.Empty);
        Assert.That(env.Locks, Is.Zero);
    }
    [Test]
    public async Task Partial_remove_only_touches_started_resources()
    {
        var env = new Fake { FailCopy = true };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, InstallInput()), Is.EqualTo(2)); env.Calls.Clear();
        Assert.That(await ServerSetupRunner.Execute(["remove", "--yes"], env, new Input("")), Is.Zero);
        Assert.That(env.Calls, Has.None.StartsWith("netsh.exe").And.None.EqualTo("sql").And.None.StartsWith("delete site"));
        Assert.That(env.Calls, Does.Contain("remove-key-read").And.Contain(@"delete-folder:C:\install"));
    }
    [Test]
    public async Task Failed_health_check_is_resumable_without_recreating_resources()
    {
        var env = new Fake { HttpCode = 0 }; var c = InstallInput();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, c), Is.EqualTo(2));
        Assert.That(string.Join('\n', c.Output), Does.Contain("trust, DNS"));
        env.HttpCode = 200; env.Calls.Clear();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, new Input()), Is.Zero); Assert.That(env.Calls, Is.Empty);
    }
    [TestCase("package")][TestCase("install")][TestCase("update")][TestCase("remove")][TestCase("check")][TestCase("apply")][TestCase("status")]
    public async Task Every_server_command_supports_nonelevated_help(string command)
    {
        var env = new Fake { IsElevated = false };
        Assert.That(await ServerSetupRunner.Execute([command, "--help", "--yes"], env, new Input()), Is.Zero); Assert.That(env.Calls, Is.Empty);
    }
    [TestCase("install")][TestCase("update")][TestCase("remove")]
    public async Task Server_mutations_require_elevation(string command)
    {
        var env = new Fake { IsElevated = false };
        Assert.That(await ServerSetupRunner.Execute([command, "--yes"], env, new Input()), Is.EqualTo(2)); Assert.That(env.Calls, Is.Empty);
    }
    [Test]
    public async Task Remove_keeps_certificate_secrets_and_database()
    {
        var env = new Fake(); await Install(env); env.Calls.Clear();
        Assert.That(await ServerSetupRunner.Execute(["remove", "--yes"], env, new Input("")), Is.Zero);
        Assert.That(env.Calls, Does.Contain("remove-key-read").And.Contain(@"delete-folder:C:\install").And.Contain("delete-journal"));
        Assert.That(env.Calls, Has.None.Contains("delete-folder:C:\\fake-state"));
    }
    [TestCase("REMOVE NOW")]
    [TestCase("remove")]
    public async Task Menu_removal_with_wrong_token_leaves_the_journal_and_service_untouched(string token)
    {
        var env = new Fake(); await Install(env); env.Calls.Clear(); env.Saved.Clear();
        var c = new Input(token);
        Assert.That(await ServerSetupRunner.Execute(["remove"], env, c, requireRemovalToken: true), Is.EqualTo(3));
        Assert.That(env.Calls.Concat(env.Saved.SelectMany(x => x)), Is.Empty);
        var warning = string.Join('\n', c.Output);
        Assert.That(warning, Does.Contain(@"Install folder: C:\install").And.Contain("everything in it"));
        Assert.That(warning, Does.Contain("IIS site, pool and HTTPS binding").And.Contain("Secrets and logs outside"));
        Assert.That(warning, Does.Contain("Type REMOVE to continue").And.Not.Contain("Continue? yes/no"));
    }
    [TestCase(false)]
    [TestCase(true)]
    public async Task Remove_shows_the_install_folder_and_does_not_skip_the_existing_confirmation(bool fromMenu)
    {
        var env = new Fake(); await Install(env); env.Calls.Clear(); env.Saved.Clear();
        var c = fromMenu ? new Input("REMOVE", "no") : new Input("no");
        Assert.That(await ServerSetupRunner.Execute(["remove"], env, c, requireRemovalToken: fromMenu), Is.EqualTo(3));
        Assert.That(env.Calls, Is.Empty);
        Assert.That(env.Saved, Is.Empty);
        var warning = string.Join('\n', c.Output);
        Assert.That(warning, Does.Contain(@"Install folder: C:\install").And.Contain("Continue? yes/no"));
        Assert.That(warning.Contains("Type REMOVE to continue", StringComparison.Ordinal), Is.EqualTo(fromMenu));
    }
    [Test]
    public async Task Menu_removal_leaves_missing_journal_diagnostics_to_the_runner()
    {
        var env = new Fake();
        var c = new Input();
        Assert.That(await ServerSetupRunner.Execute(["remove"], env, c, requireRemovalToken: true), Is.EqualTo(1));
        Assert.That(c.Output, Is.EqualTo(new[] { "Not installed by this tool." }));
        Assert.That(env.Calls, Is.Empty);
    }
    [Test]
    public async Task Update_preserves_production_configuration()
    {
        var env = new Fake(); await Install(env); var path = @"C:\install\appsettings.Production.json"; var before = env.Files[path];
        env.Files[@"C:\package\app\appsettings.Production.json"] = "{\"marker\":true}";
        Assert.That(await ServerSetupRunner.Execute(["update", "--yes"], env, new Input("")), Is.Zero);
        Assert.That(env.Files[path], Is.EqualTo(before));
    }
    [TestCase("appsettings.Development.json")][TestCase("appsettings.Local.json")]
    public async Task Package_refuses_development_configuration(string name)
    {
        var env = PackageEnvironment(); env.Files[@"C:\output\app\" + name] = "{}";
        Assert.That(await ServerSetupRunner.Execute(["package", "--yes"], env, PackageInput()), Is.EqualTo(1));
        Assert.That(env.Files.ContainsKey(@"C:\output\server-settings.json"), Is.False);
    }
    [TestCase("identity.pfx", "fake-pfx")][TestCase("appsettings.json", "{\"ApiKey\":\"never-ship\"}")]
    public async Task Package_refuses_secret_material(string name, string content)
    {
        var env = PackageEnvironment(); env.Files[@"C:\output\app\" + name] = content;
        var c = PackageInput();
        Assert.That(await ServerSetupRunner.Execute(["package", "--yes"], env, c), Is.EqualTo(1));
        Assert.That(string.Join('\n', c.Output), Does.Not.Contain("never-ship").And.Not.Contain("fake-pfx"));
    }
    private static Fake PackageEnvironment()
    {
        var env = new Fake(); env.Files[@"C:\source\ISTDocAi.sln"] = ""; env.Files[@"C:\source\ISTDocAi.UI\ISTDocAi.UI.Server"] = "";
        env.Files[@"C:\identity.json"] = JsonSerializer.Serialize(new { tenantId = Fake.Settings.TenantId, clientId = Fake.Settings.ClientId, thumbprint = Fake.Settings.Thumbprint, notAfter = Fake.Settings.NotAfter }); return env;
    }
    private static Input PackageInput() => new(@"C:\source", @"C:\output", @"C:\identity.json", "", "https://blob.example/", "https://di.example/");
    [Test]
    public async Task Package_outputs_only_selected_nonsecret_metadata()
    {
        var env = PackageEnvironment();
        Assert.That(await ServerSetupRunner.Execute(["package", "--yes"], env, PackageInput()), Is.Zero);
        var json = JsonNode.Parse(env.Files[@"C:\output\server-settings.json"])!.AsObject();
        Assert.That(json.Select(p => p.Key), Is.EquivalentTo(new[] { "tenantId", "clientId", "thumbprint", "notAfter", "blobEndpoint", "documentIntelligenceEndpoint", "version", "packagedAt" }));
    }
    [Test]
    public async Task Package_refuses_existing_output()
    {
        var env = PackageEnvironment(); env.Files[@"C:\output"] = "";
        Assert.That(await ServerSetupRunner.Execute(["package", "--yes"], env, new Input(@"C:\source", @"C:\output")), Is.EqualTo(1)); Assert.That(env.Calls, Is.Empty);
    }
    [TestCase(false, false, "OK development seed already applied")]
    [TestCase(true, false, "DONE development seed")]
    [TestCase(true, true, "DONE development seed (opening pages added)")]
    public void Seed_message_uses_sql_result(bool changed, bool opening, string expected) => Assert.That(DevSetupRunner.SeedMessage(changed, opening), Is.EqualTo(expected));
    [Test]
    public void Login_sql_has_only_windows_login_and_dbcreator()
    {
        var sql = ServerSetupModel.AppLoginSql(@"DOMAIN\account");
        Assert.That(sql, Does.Contain("FROM WINDOWS").And.Contain("ALTER SERVER ROLE [dbcreator]").And.Not.Contain("CREATE USER").And.Not.Contain("PASSWORD"));
        Assert.Throws<CliRefusal>(() => ServerSetupModel.AppLoginSql("account'];DROP"));
    }
    [Test]
    public async Task Update_and_remove_require_ownership()
    {
        var env = new Fake();
        foreach (var command in new[] { "update", "identity-renew", "check", "remove" })
        {
            var c = new Input();
            Assert.That(await ServerSetupRunner.Execute([command, "--yes"], env, c), Is.EqualTo(1));
            Assert.That(NextStep(c), command == "remove" ? Is.Empty : Does.Contain("Choose: 2) Install"));
        }
        Assert.That(env.Calls, Is.Empty);
    }
    [TestCase(365, 200, true, 0)][TestCase(10, 503, true, 2)][TestCase(-1, 200, true, 2)][TestCase(365, 200, false, 2)]
    public async Task Check_is_readonly_and_reports_health_expiry_and_acl(int days, int http, bool acl, int code)
    {
        var env = new Fake(); await Install(env); env.Calls.Clear(); env.Saved.Clear();
        env.Expiry = DateTimeOffset.UtcNow.AddDays(days); env.HttpCode = http; env.ReadKey = true; env.ReadSecrets = acl;
        env.Files[Path.Combine(env.StateRoot, "secrets", "webhook-secrets.json")] = "{}"; // apply already created it
        var c = new Input(""); Assert.That(await ServerSetupRunner.Execute(["check", "--yes"], env, c), Is.EqualTo(code));
        Assert.That(env.Calls, Is.Empty); Assert.That(env.Saved, Is.Empty);
        if (days < 30) Assert.That(string.Join('\n', c.Output), Does.Contain("fewer than 30 days"));
        Assert.That(NextStep(c), Does.StartWith(code == 0 ? "SETUP COMPLETE" : "NEXT STEP\n  After fixing the problem above, run again: 4) Health check"));
    }
    [Test]
    public async Task Admin_live_check_can_pass_while_machine_trust_fails_check()
    {
        var env = new Fake { ReadKey = true };
        const string thumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";
        const string fingerprint = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        env.HttpsResult = env.HttpsResult with
        {
            MachineTrusted = false,
            Problem = "not trusted by this machine (UntrustedRoot)",
            Thumbprint = thumbprint,
            Sha256 = fingerprint
        };
        var install = InstallInput();
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, install), Is.Zero);
        var update = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["update", "--yes"], env, update), Is.Zero);
        var check = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["check"], env, check), Is.EqualTo(2));
        Assert.That(check.Output, Has.Member($"HTTPS certificate thumbprint (SHA-1): {thumbprint} | SHA-256: {fingerprint}"));
        foreach (var c in new[] { install, update, check })
        {
            Assert.That(c.Output, Has.Member("HTTPS certificate: CN=docai.example | trusted by this machine: no | name matches docai.example: yes"));
            Assert.That(c.Output, Has.Some.StartsWith("WARNING: Only accounts that trust this certificate personally can call DocAi."));
        }
    }
    [TestCase(@".\", ".")]
    [TestCase(".", @"sql.example\")]
    [TestCase(@".\", @".\")]
    [TestCase(@".\", @"sql.example\")]
    public async Task Check_warns_for_legacy_names_in_config_and_journal_without_failing(string journalName, string installedName)
    {
        var env = new Fake { ReadKey = true };
        await Install(env);
        var journal = ServerSetupRunner.Load(env)!;
        journal.Install = journal.Install with { SqlServer = journalName };
        env.Save(journal);
        env.Saved.Clear();
        var config = JsonNode.Parse(env.Files[ConfigPath])!;
        var builder = new SqlConnectionStringBuilder(ConfigConnection(env)) { DataSource = installedName };
        config["ConnectionStrings"]!["DefaultConnection"] = builder.ConnectionString;
        env.Files[ConfigPath] = config.ToJsonString();
        var c = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["check"], env, c), Is.Zero);
        var expected = new[] { journalName, installedName }.Distinct().Where(name => name.EndsWith('\\')).Select(name =>
            $"WARNING: The SQL Server name \"{name}\" has an empty instance name. The service may fail to connect. Change it to . (default instance) or .\\NAME in appsettings.Production.json, then recycle the application pool.");
        Assert.That(c.Output.Where(line => line.StartsWith("WARNING: The SQL Server name", StringComparison.Ordinal)), Is.EquivalentTo(expected));
        Assert.That(env.Saved, Is.Empty);
    }

    [TestCase(200, 0, "found on Azure")]
    [TestCase(404, 2, "MISSING on Azure")]
    [TestCase(401, 0, "not checked: the service identity could not sign in to Azure")]
    [TestCase(403, 0, "not checked: the service identity needs the Cognitive Services User role")]
    [TestCase(0, 0, "not checked: Azure did not answer")]
    [TestCase(503, 0, "not checked: Azure answered HTTP 503")]
    public async Task Check_reports_every_active_model_and_fails_only_for_a_missing_one(int status, int code, string expected)
    {
        var env = new Fake { ReadKey = true }; await Install(env); env.AzureStatus["manifest-v4"] = status;
        var c = new Input(""); Assert.That(await ServerSetupRunner.Execute(["check"], env, c), Is.EqualTo(code));
        Assert.That(c.Output, Has.Member("  bl-v4 (BL): found on Azure").And.Member("  manifest-v4 (MANIFEST): " + expected).And.Member("  IST-Classifier-v8 (AUTO): found on Azure"));
        Assert.That(c.Output.Any(line => line.StartsWith("Copy each missing model")), Is.EqualTo(status == 404));
        Assert.That(c.Output.Where(line => line.StartsWith("  ") || line.StartsWith("AI models")).All(line => line.Length <= 100 && line.All(char.IsAscii)), Is.True);
        if (code != 0) Assert.That(NextStep(c), Does.StartWith("NEXT STEP\n  After fixing the problem above, run again: 4) Health check"));
    }

    [Test]
    public async Task Check_never_claims_models_it_could_not_verify()
    {
        var env = new Fake { ReadKey = true }; await Install(env);
        env.Models = null; var unreadable = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["check"], env, unreadable), Is.Zero);
        Assert.That(unreadable.Output, Has.Member("AI models: not checked: your Windows login cannot read the DocAi database."));

        env.Models = []; var none = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["check"], env, none), Is.EqualTo(2));
        Assert.That(none.Output, Has.Member("No active AI model. Extraction cannot work."));

        env.Models = [new("bl-v4", "BL", false)]; env.Files[@"C:\install\appsettings.Production.json"] = "{}"; var endpoint = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["check"], env, endpoint), Is.Zero);
        Assert.That(endpoint.Output, Has.Member("AI models: not checked: no valid Document Intelligence endpoint in appsettings.Production.json."));
    }

    private const string InstallFolder = @"C:\install";
    private const string ConfigPath = InstallFolder + @"\appsettings.Production.json";
    private const string AppLogin = "docai.service-prod";
    private const string SetupLogin = "setup@example.test";
    private const string AppPassword = "Example-ApP'\";=9";
    private const string AdminPassword = "Example-admin!=8";
    private const string Replacement = "Example-corrected%7";
    private const string PoolAccount = @"IIS APPPOOL\ISTDocAi";
    private const string SqlLoginConnection = "Server=sql.example;Database=ISTDocAi;UID=" + AppLogin;
    private const string WindowsConnection = "Server=sql.example;Database=ISTDocAi;Trusted_Connection=SSPI";
    private const string PastePassword = "Fixture's;pasted=9";
    private const string PastedSqlConnection = SqlLoginConnection + ";Password=\"Fixture's;pasted=9\"";
    private const string SqlChoicePrompt = "SQL connection for the DocAi service: 1) answer questions 2) paste connection string [1]: ";
    private const string SqlFailurePrompt = "SQL connection test failed: 1) change the SQL answers 2) continue anyway 3) cancel [1]: ";
    private const string WindowsProbeNote = "NOTE: Tested with your Windows account. The application pool account is verified before the site starts.";

    private static string[] InstallBeforeSql() => ["", "", "docai.example", "", "", InstallFolder, ""];

    private static Input PasteInput(string text, string loginAction = "1", params string[] passwords) =>
        new([.. InstallBeforeSql(), "2", @"C:\identity.pfx", "", loginAction]) { Passwords = new([text, .. passwords]) };

    [Test]
    public async Task Paste_shows_ServerSetup_instructions_then_preserves_the_original_echo_with_only_the_password_masked()
    {
        const string pasted = """  'Server=.\\SQLEXPRESS;Database=ISTDocAi;UID=docai.service-prod;Password=&quot;left;private=paste&quot;;App=Test&amp;Trace'  """;
        const string masked = """  'Server=.\\SQLEXPRESS;Database=ISTDocAi;UID=docai.service-prod;Password=********;App=Test&amp;Trace'  """;
        string[] instructions =
        [
            "Paste the connection string on ONE line, then press Enter.",
            "Copy only the value, for example:",
            "  Server=sqlhost;Database=ISTDocAi;User ID=docai;Password=YourPassword;Encrypt=True",
            @"  Server=.\SQLEXPRESS;Database=ISTDocAi;Integrated Security=True;TrustServerCertificate=True",
            """Quotes around the whole value are fine: "Server=...;..." works too.""",
            @"From appsettings.json, copy what is between the quotes; a \\ there means one \ (setup fixes it in the server name).",
            """From Web.config, copy what is inside connectionString="..."; &amp; there means & (setup fixes it).""",
            """If the password contains ; or =, put it in quotes: Password="a;b".""",
            "Allowed keywords: Server, Database, Integrated Security, User ID, Password, TrustServerCertificate, Encrypt, MultiSubnetFailover, Connect Timeout, Application Name.",
            "The password shows while you paste and becomes ******** after Enter. It is saved only in appsettings.Production.json."
        ];
        var env = new Fake { CertPresent = true };
        var input = PasteInput(pasted, "2");

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        var lines = input.Output.SelectMany(entry => entry.ReplaceLineEndings("\n").Split('\n')).ToArray();
        var prompt = Array.FindIndex(lines, line => line.StartsWith("DocAi SQL connection string", StringComparison.Ordinal));
        Assert.That(prompt, Is.GreaterThanOrEqualTo(instructions.Length));
        Assert.That(lines.Skip(prompt - instructions.Length).Take(instructions.Length), Is.EqualTo(instructions));
        Assert.That(input.Output, Has.Member(masked));
        Assert.That(input.RenderedOutput, Does.Not.Contain("private=paste"));
        // The JSON-style double backslash in the pasted server name is fixed to one.
        AssertCredentials(env.SqlProbes.Single(), "master", AppLogin, "left;private=paste", server: @".\SQLEXPRESS");
        Assert.That(input.RenderedOutput, Does.Contain(@"NOTE: Replaced \\ with \ in the server name"));
    }

    [TestCase("\"DefaultConnection\": ")]
    [TestCase("DefaultConnection: ")]
    [TestCase("connectionString=")]
    public async Task Copying_the_setting_key_is_refused_without_showing_the_copied_value(string key)
    {
        const string privateValue = "\"Server=private.example;Database=ISTDocAi;User ID=service;Password=private-value\"";
        var env = new Fake();
        var input = PasteInput(key + privateValue);

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(1));
        Assert.That(input.Output, Has.Member("Copy only the value, without the setting name."));
        Assert.That(input.RenderedOutput, Does.Not.Contain("private.example").And.Not.Contain("private-value"));
        Assert.That(env.SqlProbes, Is.Empty);
        Assert.That(env.Saved, Is.Empty);
    }

    [TestCase("False", "Optional")]
    [TestCase("Strict", "Strict")]
    public async Task Pasted_password_and_transport_options_reach_the_service_and_the_right_SQL_connections(string encrypt, string expected)
    {
        var env = new Fake { CertPresent = true };
        var text = PastedSqlConnection + $";Encrypt={encrypt};TrustServerCertificate=true;MultiSubnetFailover=true;Connect Timeout=47;Application Name=DocAi Install;Persist Security Info=false";
        var input = PasteInput(text, "2");

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        Assert.That(string.Join("", input.Output), Does.Contain("Password=********"));
        Assert.That(string.Concat(input.Output).Contains(PastePassword, StringComparison.Ordinal), Is.False);
        Assert.That(string.Concat(input.Output).Contains(text, StringComparison.Ordinal), Is.False);
        Assert.That(input.RenderedOutput.Contains(PastePassword, StringComparison.Ordinal), Is.False);
        Assert.That(input.Output, Has.None.StartsWith("DocAi SQL login password"));
        Assert.That(input.Output, Has.Member($"OK SQL connection test passed (server sql.example, database ISTDocAi, login {AppLogin})."));
        Assert.That(env.ProbedDatabases, Is.EqualTo(new[] { "ISTDocAi" }));
        Assert.That(input.Output, Has.Member($"SQL from connection string: server sql.example | database ISTDocAi | login SQL login {AppLogin} | Encrypt {expected} | TrustServerCertificate yes | MultiSubnetFailover yes | Connect Timeout 47"));
        Assert.That(input.Output.Any(line => line.StartsWith("WARNING: Encrypt=False sends SQL traffic without encryption", StringComparison.Ordinal)),
            Is.EqualTo(encrypt == "False"));
        var journalText = env.Files[env.JournalPath];
        Assert.That(journalText, Does.Not.Contain("password").IgnoreCase.And.Not.Contain(PastePassword).And.Not.Contain(text));
        var journal = JsonNode.Parse(journalText)!["Install"]!;
        Assert.That(journal["sqlEncrypt"]!.GetValue<string>(), Is.EqualTo(expected));
        Assert.That(journal["multiSubnetFailover"]!.GetValue<bool>(), Is.True);
        Assert.That(journal["sqlConnectTimeout"]!.GetValue<int>(), Is.EqualTo(47));
        Assert.That(journal["sqlApplicationName"]!.GetValue<string>(), Is.EqualTo("DocAi Install"));
        Assert.That(env.ProtectedConfigurations, Has.Member((ConfigPath, PoolAccount)));
        AssertCredentials(ConfigConnection(env), "ISTDocAi", AppLogin, PastePassword);
        AssertCredentials(env.SqlProbes.Single(), "master", AppLogin, PastePassword);
        AssertCredentials(env.AppChecks.Single(), "master", AppLogin, PastePassword);
        var adminConnection = env.LoginActions.Single(action => action.Action == "dbcreator").Connection;
        AssertCredentials(adminConnection, "master");
        foreach (var connection in new[] { ConfigConnection(env), env.SqlProbes.Single(), env.AppChecks.Single(), adminConnection })
        {
            var options = new SqlConnectionStringBuilder(connection);
            Assert.That(options.Encrypt, Is.EqualTo(SqlConnectionEncryptOption.Parse(expected)));
            Assert.That(options.TrustServerCertificate, Is.True);
            Assert.That(options.MultiSubnetFailover, Is.True);
            Assert.That(options.ConnectTimeout, Is.EqualTo(47));
            Assert.That(options.ApplicationName, Is.EqualTo("DocAi Install"));
        }
    }

    [Test]
    public async Task Pasted_password_creates_the_login_without_a_confirmation_prompt()
    {
        var env = new Fake { CertPresent = true, ProbeError = KitDatabaseTests.Refusal(18456, "PRIVATE SQL provider message") };
        var input = PasteInput(PastedSqlConnection, "1");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        // The password was pasted, not typed, so there is no typing mistake to confirm.
        Assert.That(input.Output, Has.None.StartsWith("Confirm DocAi SQL login password"));
        Assert.That(input.Output, Has.Member("NOTE: SQL Server is reachable but refused the DocAi SQL login. That is expected if setup creates the login in the App-login step (choice 1). If your DBA already created it, the name or password is wrong."));
        Assert.That(input.Output, Has.None.StartsWith(SqlFailurePrompt));
        Assert.That(input.RenderedOutput, Does.Not.Contain(PastePassword).And.Not.Contain("PRIVATE SQL provider message"));
        Assert.That(Equals(env.SqlCommands.Single().Parameters.Single(parameter => parameter.ParameterName == "@password").Value, PastePassword), Is.True);
    }

    [Test]
    public async Task Windows_paste_uses_the_pool_login_and_probes_as_the_installer()
    {
        var env = new Fake { CertPresent = true };
        var input = PasteInput(WindowsConnection);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        Assert.That(ServerSetupRunner.Load(env)!.Install.SqlLogin, Is.Null);
        Assert.That(input.Output, Has.Some.Contains("remote SQL Server needs a domain account").And.Some.Contains("login Windows (pool identity)"));
        AssertCredentials(env.SqlProbes.Single(), "master");
        AssertCredentials(ConfigConnection(env), "ISTDocAi");
        Assert.That(env.SqlCommands.Single().Text, Does.Contain(PoolAccount));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SQL_login_with_no_password_uses_the_existing_prompt(bool commandLine)
    {
        var env = new Fake { CertPresent = true };
        var input = commandLine
            ? new Input([.. InstallBeforeSql(), @"C:\identity.pfx", "", "2"]) { Passwords = new([AppPassword]) }
            : PasteInput(SqlLoginConnection, "2", AppPassword);
        string[] args = commandLine ? ["install", "--connection-string", SqlLoginConnection, "--yes"] : ["install", "--yes"];
        Assert.That(await ServerSetupRunner.Execute(args, env, input), Is.Zero);
        Assert.That(input.Output, Has.Some.StartsWith("DocAi SQL login password"));
        Assert.That(input.Output.Any(line => line.StartsWith("SQL connection for the DocAi service:", StringComparison.Ordinal)), Is.EqualTo(!commandLine));
        AssertCredentials(env.SqlProbes.Single(), "master", AppLogin, AppPassword);
        AssertCredentials(ConfigConnection(env), "ISTDocAi", AppLogin, AppPassword);
        AssertCredentials(env.AppChecks.Single(), "master", AppLogin, AppPassword);
    }

    [Test]
    public async Task Partial_paste_install_reprompts_on_resume()
    {
        var env = new Fake { CertPresent = true };
        var first = PasteInput(PastedSqlConnection, "3");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, first), Is.EqualTo(2));
        Assert.That(env.Files[env.JournalPath], Does.Not.Contain(PastePassword));
        Assert.That(env.Files[Path.Combine(env.ExecutableFolder, "sql", "app-login.sql")], Does.Not.Contain(PastePassword));

        var resume = new Input("2", "") { Passwords = new([Replacement]) };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, resume), Is.Zero);
        Assert.That(resume.Output, Has.Some.StartsWith("DocAi SQL login password"));
        Assert.That(env.SqlProbes, Has.Count.EqualTo(1));
        AssertCredentials(ConfigConnection(env), "ISTDocAi", AppLogin, Replacement);
    }

    [TestCase("AttachDBFilename", "PRIVATE_FILE")]
    [TestCase("User Instance", "true")]
    [TestCase("Authentication", "Active Directory Integrated")]
    [TestCase("Failover Partner", "PRIVATE_SERVER")]
    [TestCase("Persist Security Info", "true")]
    public async Task Disallowed_SQL_keywords_report_only_the_keyword(string keyword, string value)
    {
        var env = new Fake();
        var input = PasteInput(PastedSqlConnection + $";{keyword}={value}");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(1));
        Assert.That(input.Output, Has.Member($"The connection string keyword \"{keyword}\" is not supported by ServerSetup. Remove it and paste again."));
        Assert.That(string.Join("", input.Output), Does.Not.Contain(PastePassword));
        Assert.That(env.SqlProbes, Is.Empty);
        Assert.That(env.Saved, Is.Empty);
    }

    [TestCase(@"Server=.\;Database=Db;Integrated Security=true", "has an empty instance name.")]
    [TestCase(@"Server=\NAME;Database=Db;Integrated Security=true", "has an empty instance name.")]
    [TestCase("Server=.;Database=a-b;Integrated Security=true", "Invalid database name.")]
    [TestCase("Server=.;Database=Db;Integrated Security=true;User ID=service", "Use either Integrated Security or User ID, not both.")]
    [TestCase("Server=.;Database=Db", "The connection string needs Integrated Security=true or a User ID.")]
    [TestCase("", "Paste a connection string or choose 1.")]
    public async Task Invalid_paste_stops_before_the_probe_and_journal(string text, string message)
    {
        var env = new Fake();
        var input = PasteInput(text);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(1));
        Assert.That(input.Output, Has.Some.Contains(message));
        Assert.That(env.SqlProbes, Is.Empty);
        Assert.That(env.Saved, Is.Empty);
    }

    [TestCase("Password", true, false)]
    [TestCase("pWd", true, false)]
    [TestCase("PWD", false, false)]
    [TestCase("Password", true, true)]
    public async Task Command_line_refuses_password_keyword_without_echoing_the_value(string keyword, bool elevated, bool help)
    {
        var env = new Fake { IsElevated = elevated };
        var input = new Input();
        var argument = SqlLoginConnection + $";{keyword}='{PastePassword.Replace("'", "''")}'";
        string[] args = help ? ["install", "--connection-string", argument, "--help"] : ["install", "--connection-string", argument];
        Assert.That(await ServerSetupRunner.Execute(args, env, input), Is.EqualTo(1));
        Assert.That(input.Output, Has.Member("Remove the password from --connection-string. install asks for it, so it never appears in the command history or process list."));
        Assert.That(string.Join("", input.Output), Does.Not.Contain(argument).And.Not.Contain("pasted=9"));
        Assert.That(env.Saved, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Command_line_refuses_an_existing_install_journal(bool complete)
    {
        var env = new Fake { FailCopy = !complete };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, InstallInput()), Is.EqualTo(complete ? 0 : 2));
        var before = env.Files[env.JournalPath];
        var input = new Input();
        Assert.That(await ServerSetupRunner.Execute(["install", "--connection-string", WindowsConnection], env, input), Is.EqualTo(1));
        Assert.That(input.Output, Has.Member("An installation journal exists; --connection-string applies only to a new install."));
        Assert.That(env.Files[env.JournalPath], Is.EqualTo(before));
    }

    [TestCase("install --connection-string")]
    [TestCase("install --connection-string --yes")]
    [TestCase("install --connection-string a --connection-string b")]
    [TestCase("install --yes --yes")]
    [TestCase("update --connection-string a")]
    [TestCase("apply --connection-string a")]
    [TestCase("azure --connection-string a")]
    public async Task Command_line_rejects_incomplete_duplicate_and_non_install_options(string command)
    {
        var input = new Input();
        Assert.That(await ServerSetupRunner.Execute(command.Split(' '), new Fake(), input), Is.EqualTo(1));
        Assert.That(input.Output, Has.Member("Unknown or duplicate option. Run --help."));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Windows_SQL_questions_probe_master_and_report_database_state_before_the_PFX_question(bool databaseExists)
    {
        const string database = "ChosenDb";
        var env = new Fake { ProbeDatabaseExists = databaseExists };
        var input = new Input([.. InstallBeforeSql(), "1", "sql.example", database, "yes", "", @"C:\identity.pfx", "", "1"]);

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        var note = databaseExists
            ? $"Database {database} exists."
            : $"Database {database} does not exist yet. The DocAi service creates it on first start (its login needs dbcreator, which the App-login step grants).";
        Assert.That(input.Output, Has.Member(WindowsProbeNote).And.Member(note));
        Assert.That(input.Output.Count(line => line == WindowsProbeNote), Is.EqualTo(1));
        var success = input.Output.IndexOf($"OK SQL connection test passed (server sql.example, database {database}, login Windows).");
        var authentication = input.Output.FindIndex(line => line.StartsWith("DocAi service SQL authentication:", StringComparison.Ordinal));
        var pfx = input.Output.FindIndex(line => line.StartsWith("Identity PFX path:", StringComparison.Ordinal));
        Assert.That(success, Is.GreaterThan(authentication).And.LessThan(pfx));
        Assert.That(input.Output.IndexOf(note), Is.LessThan(pfx));
        Assert.That(env.ProbedDatabases, Is.EqualTo(new[] { database }));
        var master = env.SqlProbes.Single();
        AssertCredentials(master, "master");
        Assert.That(new SqlConnectionStringBuilder(master).TrustServerCertificate, Is.True);
        AssertCredentials(ConfigConnection(env), database);
    }

    [Test]
    public async Task Fresh_SQL_login_password_is_requested_immediately_after_the_name_and_reused()
    {
        var env = new Fake { CertPresent = true };
        var input = SqlInstallInput("2", passwords: [AppPassword]);

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        var login = input.Output.IndexOf("DocAi SQL login name: ");
        Assert.That(login, Is.GreaterThanOrEqualTo(0));
        Assert.That(input.Output[login + 1], Does.StartWith("DocAi SQL login password"));
        Assert.That(input.Output.Count(line => line.StartsWith("DocAi SQL login password", StringComparison.Ordinal)), Is.EqualTo(1));
        var success = input.Output.IndexOf($"OK SQL connection test passed (server sql.example, database ISTDocAi, login {AppLogin}).");
        var pfx = input.Output.FindIndex(line => line.StartsWith("Identity PFX path:", StringComparison.Ordinal));
        Assert.That(success, Is.GreaterThan(login).And.LessThan(pfx));
        AssertCredentials(env.SqlProbes.Single(), "master", AppLogin, AppPassword);
        AssertCredentials(env.AppChecks.Single(), "master", AppLogin, AppPassword);
        AssertCredentials(ConfigConnection(env), "ISTDocAi", AppLogin, AppPassword);
        AssertNoPasswordLeak(env, input);
    }

    [Test]
    public async Task Nested_TLS_error_retries_only_SQL_questions_and_uses_the_corrected_answers()
    {
        var error = KitDatabaseTests.Refusal(0, "PRIVATE SQL message");
        typeof(Exception).GetField("_innerException", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(error, new IOException("PRIVATE transport message", new AuthenticationException("PRIVATE TLS message")));
        var env = new Fake { CertPresent = true, ProbeError = error };
        var input = new Input([.. InstallBeforeSql(), "2", "", "1", "corrected.example", "CorrectedDb", "yes", "", @"C:\identity.pfx", "", "1"])
            { Passwords = new([WindowsConnection]) };

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        Assert.That(input.Output, Has.Some.Contains("SQL Server's TLS certificate is not trusted by this machine. Install a trusted certificate on SQL Server, or set TrustServerCertificate."));
        Assert.That(input.Output, Has.Member(SqlFailurePrompt));
        Assert.That(input.Output.Count(line => line == SqlChoicePrompt), Is.EqualTo(2));
        Assert.That(input.Output.Count(line => line.StartsWith("Site and pool name", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(input.Output.Count(line => line == WindowsProbeNote), Is.EqualTo(1));
        Assert.That(string.Join("", input.Output), Does.Not.Contain("PRIVATE"));
        Assert.That(env.SqlProbes.Select(connection => new SqlConnectionStringBuilder(connection).DataSource),
            Is.EqualTo(new[] { "sql.example", "corrected.example" }));
        Assert.That(env.ProbedDatabases, Is.EqualTo(new[] { "ISTDocAi", "CorrectedDb" }));
        var install = ServerSetupRunner.Load(env)!.Install;
        Assert.That(install.Site, Is.EqualTo("ISTDocAi"));
        Assert.That(install.Host, Is.EqualTo("docai.example"));
        Assert.That(install.Folder, Is.EqualTo(InstallFolder));
        Assert.That(install.Account, Is.EqualTo(PoolAccount));
        Assert.That(install.SqlServer, Is.EqualTo("corrected.example"));
        Assert.That(install.Database, Is.EqualTo("CorrectedDb"));
        Assert.That(install.TrustServerCertificate, Is.True);
    }

    [TestCase("2", 0)]
    [TestCase("3", 3)]
    [TestCase("bad", 1)]
    public async Task Network_failure_offers_continue_cancel_or_refusal_without_leaking_provider_details(string choice, int exitCode)
    {
        var env = new Fake { ProbeError = KitDatabaseTests.Refusal(53, "PRIVATE SQL provider message") };
        var input = new Input([.. InstallBeforeSql(), "1", "sql.example", "", "no", "", choice,
            .. (exitCode == 0 ? new[] { @"C:\identity.pfx", "", "1" } : Array.Empty<string>())]);

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(exitCode));
        Assert.That(input.Output, Has.Some.Contains("Cannot reach SQL Server sql.example (SQL error 53). Check the server name, port, firewall and that SQL Server is running."));
        Assert.That(input.Output, Has.Member(SqlFailurePrompt));
        Assert.That(input.Output, Has.None.EqualTo(WindowsProbeNote));
        Assert.That(input.RenderedOutput, Does.Not.Contain("PRIVATE SQL provider message"));
        Assert.That(env.SqlProbes, Has.Count.EqualTo(1));
        if (exitCode == 0)
        {
            Assert.That(input.Output, Has.Member("WARNING: Continuing without a working SQL connection. The site will not start until SQL works."));
            Assert.That(env.Exists(env.JournalPath), Is.True);
        }
        else
        {
            Assert.That(input.Output, Has.Member(exitCode == 3 ? "Cancelled." : "Choose 1, 2 or 3."));
            Assert.That(input.Output, Has.None.StartsWith("Identity PFX path:"));
            Assert.That(env.Exists(env.JournalPath), Is.False);
            Assert.That(env.Saved, Is.Empty);
            Assert.That(env.Calls, Is.Empty);
        }
    }

    [Test]
    public async Task Command_line_with_yes_returns_the_failure_without_prompting_or_writing()
    {
        var env = new Fake { ProbeError = KitDatabaseTests.Refusal(53, "PRIVATE SQL error") };
        var input = new Input(InstallBeforeSql());

        Assert.That(await ServerSetupRunner.Execute(["install", "--connection-string", WindowsConnection, "--yes"], env, input), Is.EqualTo(2));
        Assert.That(input.Output, Has.Some.Contains("Cannot reach SQL Server sql.example (SQL error 53)."));
        Assert.That(input.Output, Has.None.StartsWith("SQL connection test failed:").And.None.StartsWith("Identity PFX path:"));
        Assert.That(input.RenderedOutput, Does.Not.Contain("PRIVATE SQL error").And.Not.Contain(WindowsConnection));
        Assert.That(env.SqlProbes, Has.Count.EqualTo(1));
        Assert.That(env.Exists(env.JournalPath), Is.False);
        Assert.That(env.Saved, Is.Empty);
        Assert.That(env.Calls, Is.Empty);
    }

    [Test]
    public async Task Windows_test_refused_for_the_installer_account_continues_with_a_note()
    {
        // The service runs as the pool account, so a refusal of the person running setup is not a failure.
        var env = new Fake { CertPresent = true, ProbeError = KitDatabaseTests.Refusal(18456, "PRIVATE SQL error") };
        var input = PasteInput(WindowsConnection);

        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero);
        Assert.That(input.Output, Has.Member("NOTE: SQL Server is reachable but refused your Windows account. The application pool account is verified before the site starts."));
        Assert.That(input.Output, Has.None.StartsWith(SqlFailurePrompt));
        Assert.That(input.RenderedOutput, Does.Not.Contain("PRIVATE SQL error"));
    }

    [Test]
    public async Task Command_line_without_yes_can_replace_failed_SQL_answers_interactively()
    {
        var env = new Fake { ProbeError = KitDatabaseTests.Refusal(53) };
        var input = new Input([.. InstallBeforeSql(), "1", "1", "replacement.example", "", "no", "", @"C:\identity.pfx", "", "yes", "1"]);

        Assert.That(await ServerSetupRunner.Execute(["install", "--connection-string", WindowsConnection], env, input), Is.Zero);
        Assert.That(input.Output, Has.Member(SqlFailurePrompt).And.Member(SqlChoicePrompt));
        Assert.That(env.SqlProbes.Select(connection => new SqlConnectionStringBuilder(connection).DataSource),
            Is.EqualTo(new[] { "sql.example", "replacement.example" }));
    }

    private static Input SqlInstallInput(string choice, bool sqlAdmin = false, params string[] passwords) => new([
        "", "", "docai.example", "", "", InstallFolder, "", "", "sql.example", "", "no", "2", AppLogin, @"C:\identity.pfx",
        .. AdminAnswers(sqlAdmin), choice]) { Passwords = new(passwords) };

    private static string[] AdminAnswers(bool sqlAdmin) => sqlAdmin ? ["2", SetupLogin] : [""];

    private static string ConfigConnection(Fake env) => JsonNode.Parse(env.Files[ConfigPath])!["ConnectionStrings"]!["DefaultConnection"]!.GetValue<string>();

    private static void AssertCredentials(string connection, string database, string? user = null, string? password = null, string server = "sql.example")
    {
        var settings = new SqlConnectionStringBuilder(connection);
        Assert.That(settings.DataSource, Is.EqualTo(server));
        Assert.That(settings.InitialCatalog, Is.EqualTo(database));
        Assert.That(settings.IntegratedSecurity, Is.EqualTo(user is null));
        Assert.That(settings.UserID, Is.EqualTo(user ?? ""));
        Assert.That(settings.Password, Is.EqualTo(password ?? ""));
        if (user is not null) Assert.That(connection, Does.Contain("Persist Security Info=False").And.Contain("Integrated Security=False"));
    }

    private static void AssertNoPasswordLeak(Fake env, params Input[] consoles)
    {
        var output = string.Join('\n', consoles.Select(c => c.RenderedOutput).Concat(env.Calls)
            .Concat(env.Files.Where(file => file.Key != ConfigPath).Select(file => file.Value)));
        foreach (var password in new[] { AppPassword, AdminPassword, Replacement })
        {
            Assert.That(output, Does.Not.Contain(password));
            Assert.That(output, Does.Not.Contain(JsonSerializer.Serialize(password)[1..^1]));
        }
        Assert.That(output, Does.Not.Contain("Password=").IgnoreCase);
    }

    [Test]
    public void Original_journal_loads_as_Windows_and_preserves_production_bytes()
    {
        var env = new Fake();
        env.Files[env.JournalPath] = """
            {
              "Version": 1,
              "Install": {
                "Package": "C:\\package", "Site": "ISTDocAi", "Host": "docai.example", "Port": 443,
                "TlsThumbprint": "tls-thumbprint", "Folder": "C:\\install", "Account": "IIS APPPOOL\\ISTDocAi",
                "SqlServer": "sql.example", "Database": "ISTDocAi", "TrustServerCertificate": false,
                "TenantId": "tenant", "ClientId": "client", "Thumbprint": "thumbprint", "Pfx": "C:\\identity.pfx"
              },
              "Started": ["certificate"], "Done": ["certificate"]
            }
            """;
        var journal = ServerSetupRunner.Load(env)!;
        var install = journal.Install;
        Assert.That(install.SqlLogin, Is.Null);
        Assert.That(ServerSetupModel.AppLogin(install), Is.EqualTo(PoolAccount));
        var oldConnection = new SqlConnectionStringBuilder
        {
            DataSource = install.SqlServer, InitialCatalog = install.Database, IntegratedSecurity = true,
            Encrypt = SqlConnectionEncryptOption.Mandatory, TrustServerCertificate = install.TrustServerCertificate, ConnectTimeout = 15
        }.ConnectionString;
        Assert.That(Encoding.UTF8.GetBytes(ServerSetupModel.Connection(install)), Is.EqualTo(Encoding.UTF8.GetBytes(oldConnection)));
        Assert.That(ServerSetupModel.Connection(install with { SqlLogin = "" }), Is.EqualTo(oldConnection));
        var original = $$"""
            {
              "Keep": true,
              "ConnectionStrings": { "DefaultConnection": {{JsonSerializer.Serialize(oldConnection)}} },
              "DocAi": {
                "Identity": { "Mode": "ClientCertificate", "StoreLocation": "LocalMachine", "TenantId": "tenant", "ClientId": "client", "CertificateThumbprint": "thumbprint" },
                "Blob": { "AccountUrl": "https://blob.example/" },
                "DocumentIntelligence": { "Endpoint": "https://di.example/" },
                "KeyVault": { "Url": "" },
                "Secrets": { "Provider": "ProtectedFile", "ProtectedFile": { "Path": {{JsonSerializer.Serialize(Path.Combine(env.StateRoot, "secrets", "webhook-secrets.json"))}} } },
                "Database": { "MigrateOnStartup": true, "AllowDatabaseCreation": true, "CommandTimeoutSeconds": 300, "InitializationTimeoutSeconds": 900 }
              },
              "Worker": { "Enabled": true, "MaxParallelJobs": 4 },
              "Retention": { "Enabled": true, "RunAtUtc": "02:00:00" },
              "AzurePriceRefresh": { "Enabled": true, "Interval": "12:00:00", "StartupDelay": "00:01:00" },
              "Signals": { "Enabled": true },
              "Webhooks": { "Enabled": true },
              "Serilog": {
                "Using": ["Serilog.Sinks.Console", "Serilog.Sinks.File"],
                "WriteTo": [{ "Name": "Console" }, { "Name": "File", "Args": { "path": {{JsonSerializer.Serialize(Path.Combine(env.StateRoot, "logs", "istdocai-.log"))}}, "rollingInterval": "Day", "retainedFileCountLimit": 7 } }]
              }
            }
            """;
        var expected = JsonNode.Parse(original)!.ToJsonString(ServerSetupRunner.Json);
        var actual = ServerSetupModel.Configuration(new JsonObject { ["Keep"] = true }, install, env.StateRoot, Fake.Settings).ToJsonString(ServerSetupRunner.Json);
        Assert.That(Encoding.UTF8.GetBytes(actual), Is.EqualTo(Encoding.UTF8.GetBytes(expected)));
        Assert.Throws<CliRefusal>(() => ServerSetupModel.Configuration(new(), install with { SqlLogin = AppLogin }, env.StateRoot, Fake.Settings, ""));
    }

    [TestCase("domain\\account"), TestCase("[account]"), TestCase("has space"), TestCase("account'"), TestCase("account\"")]
    [TestCase("account;"), TestCase("account="), TestCase("app\n"), TestCase(""), TestCase("أ")]
    public void Invalid_SQL_login_is_refused(string login) => Assert.Throws<CliRefusal>(() => ServerSetupModel.SqlLoginName(login));

    [Test]
    public void SQL_login_accepts_allowed_characters_within_length_limit()
    {
        const string login = "azAZ09_.@-";
        Assert.That(ServerSetupModel.SqlLoginName(login), Is.EqualTo(login));
        Assert.That(ServerSetupModel.SqlLoginName(new string('a', 128)), Has.Length.EqualTo(128));
        Assert.Throws<CliRefusal>(() => ServerSetupModel.SqlLoginName(new string('a', 129)));
    }

    [TestCase(0), TestCase(129)]
    public async Task SQL_install_refuses_an_app_password_outside_the_length_limit(int length)
    {
        var env = new Fake();
        var input = SqlInstallInput("1", passwords: [new string('a', length)]);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(1), input.RenderedOutput);
        Assert.That(input.RenderedOutput, Does.Contain("1 to 128 characters"));
        Assert.That(env.Saved, Is.Empty);
        Assert.That(env.ProtectedConfigurations, Is.Empty);
        AssertNoPasswordLeak(env, input);
    }

    [TestCase(false), TestCase(true)]
    public async Task SQL_install_creates_the_app_login_with_parameters_and_remove_uses_the_chosen_setup_login(bool sqlAdmin)
    {
        var env = new Fake();
        var input = SqlInstallInput("1", sqlAdmin, sqlAdmin ? [AppPassword, AdminPassword, "", AppPassword] : [AppPassword, "", AppPassword]);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.Zero, input.RenderedOutput);
        var journal = ServerSetupRunner.Load(env)!;
        Assert.That(journal.Install.SqlLogin, Is.EqualTo(AppLogin));
        Assert.That(journal.Install.Account, Is.EqualTo(PoolAccount));
        Assert.That(journal.LoginCreated, Is.True);
        Assert.That(input.Output.Count(line => line.StartsWith("Your SQL connection for setup")), Is.EqualTo(1));
        Assert.That(env.LoginActions.Select(call => (call.Action, call.Login)), Is.EqualTo(new[] { ("exists", AppLogin), ("exists", AppLogin) }));
        foreach (var call in env.LoginActions) AssertCredentials(call.Connection, "master", sqlAdmin ? SetupLogin : null, sqlAdmin ? AdminPassword : null);
        var create = env.SqlCommands.Single();
        AssertCredentials(create.Connection, "master", sqlAdmin ? SetupLogin : null, sqlAdmin ? AdminPassword : null);
        Assert.That(create.Text, Does.Contain("QUOTENAME(@password").And.Not.Contain(AppPassword));
        Assert.That(create.Parameters.Single(p => p.ParameterName == "@password").Value, Is.EqualTo(AppPassword));
        Assert.That(create.Parameters.Single(p => p.ParameterName == "@login").Value, Is.EqualTo(AppLogin));
        Assert.That(env.ProtectedConfigurations, Is.EqualTo(new[] { (ConfigPath, PoolAccount) }));
        Assert.That(env.Calls.IndexOf("acl:" + InstallFolder + ":False"), Is.InRange(0, env.Calls.IndexOf("write:" + ConfigPath) - 1));
        Assert.That(env.Calls.IndexOf("verify-app-login"), Is.InRange(0, env.Calls.IndexOf("start apppool ISTDocAi") - 1));
        AssertCredentials(env.AppChecks.Single(), "master", AppLogin, AppPassword);
        AssertCredentials(ConfigConnection(env), "ISTDocAi", AppLogin, AppPassword);
        AssertNoPasswordLeak(env, input); // Includes serialized journal and all files except installed production config.

        var removal = new Input(AdminAnswers(sqlAdmin)) { Passwords = new(sqlAdmin ? [AdminPassword] : []) };
        Assert.That(await ServerSetupRunner.Execute(["remove", "--yes"], env, removal), Is.Zero, removal.RenderedOutput);
        var drop = env.SqlCommands.Last();
        AssertCredentials(drop.Connection, "master", sqlAdmin ? SetupLogin : null, sqlAdmin ? AdminPassword : null);
        Assert.That(drop.Text, Does.Contain($"DROP LOGIN [{AppLogin}]").And.Contain($"SUSER_SID(N'{AppLogin}')").And.Not.Contain(PoolAccount));
        AssertNoPasswordLeak(env, removal);
    }

    [TestCase(false), TestCase(true)]
    public async Task SQL_DBA_handoff_redacts_password_and_choice_two_checks_dbcreator(bool sqlAdmin)
    {
        var env = new Fake();
        var handoff = SqlInstallInput("3", passwords: [AppPassword, ""]);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, handoff), Is.EqualTo(2), handoff.RenderedOutput);
        var script = env.Files[Path.Combine(env.ExecutableFolder, "sql", "app-login.sql")];
        Assert.That(script, Does.Contain($"CREATE LOGIN [{AppLogin}]").And.Contain("<SAME PASSWORD YOU ENTER IN INSTALL>").And.Contain("dbcreator"));
        Assert.That(env.AppChecks, Is.Empty);
        Assert.That(env.Calls, Has.None.StartsWith("start "));
        env.Login = true;

        var resume = new Input(["2", .. AdminAnswers(sqlAdmin)]) { Passwords = new(sqlAdmin ? [AppPassword, AdminPassword] : [AppPassword]) };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, resume), Is.Zero, resume.RenderedOutput);
        var verify = env.LoginActions.Single(call => call.Action == "dbcreator");
        Assert.That(verify.Login, Is.EqualTo(AppLogin));
        AssertCredentials(verify.Connection, "master", sqlAdmin ? SetupLogin : null, sqlAdmin ? AdminPassword : null);
        AssertCredentials(env.AppChecks.Single(), "master", AppLogin, AppPassword);
        Assert.That(env.SqlCommands, Is.Empty);
        var journal = ServerSetupRunner.Load(env)!;
        Assert.That(journal.LoginCreated, Is.False);
        Assert.That(journal.LoginDbaConfirmed, Is.True);
        AssertNoPasswordLeak(env, handoff, resume);
    }

    [TestCase(true), TestCase(false)]
    public async Task SQL_install_refuses_password_mismatch_or_policy_rejection(bool mismatch)
    {
        var env = new Fake { LoginCreationError = mismatch ? 0 : 15118 };
        var input = SqlInstallInput("1", passwords: [AppPassword, "", mismatch ? Replacement : AppPassword]);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(1), input.RenderedOutput);
        Assert.That(input.RenderedOutput, Does.Contain(mismatch ? "do not match" : "SQL Server rejected the password (password policy). Rerun install with a stronger password."));
        Assert.That(env.SqlCommands, Has.Count.EqualTo(mismatch ? 0 : 1));
        Assert.That(env.AppChecks, Is.Empty);
        Assert.That(env.Calls, Has.None.StartsWith("start "));
        Assert.That(ServerSetupRunner.Load(env)!.LoginCreated, Is.EqualTo(!mismatch));
        AssertNoPasswordLeak(env, input);
    }

    [Test]
    public async Task Failed_app_credential_check_can_resume_and_replaces_only_DefaultConnection()
    {
        var env = new Fake { AppLoginError = 18456 };
        var input = SqlInstallInput("2", passwords: [AppPassword, ""]);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, input), Is.EqualTo(1), input.RenderedOutput);
        Assert.That(input.Output, Has.Member("SQL Server refused the DocAi SQL login or its password. Nothing was started. Rerun install and enter the password again."));
        Assert.That(env.Calls, Has.None.StartsWith("start "));
        Assert.That(ServerSetupRunner.Load(env)!.Done, Does.Contain("configuration").And.Contain("login").And.Not.Contain("start"));
        var before = JsonNode.Parse(env.Files[ConfigPath])!;
        before["Custom"] = new JsonArray("keep", 17);
        before["ConnectionStrings"]!["OtherConnection"] = "another value";
        env.Files[ConfigPath] = before.ToJsonString();
        AssertCredentials(ConfigConnection(env), "ISTDocAi", AppLogin, AppPassword);

        var retryWithWrongPassword = new Input { Passwords = new([AppPassword]) };
        var beforeRetry = env.Files[ConfigPath];
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, retryWithWrongPassword), Is.EqualTo(1));
        Assert.That(env.Files[ConfigPath], Is.EqualTo(beforeRetry));

        env.AppLoginError = 0;
        env.Calls.Clear();
        var resume = new Input { Passwords = new([Replacement]) };
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, resume), Is.Zero, resume.RenderedOutput);
        var after = JsonNode.Parse(env.Files[ConfigPath])!;
        AssertCredentials(ConfigConnection(env), "ISTDocAi", AppLogin, Replacement);
        before["ConnectionStrings"]!["DefaultConnection"] = ConfigConnection(env);
        Assert.That(JsonNode.DeepEquals(before, after), Is.True);
        Assert.That(env.Calls.Where(call => call.StartsWith("write:")).ToArray(), Is.EqualTo(new[] { "write:" + ConfigPath }));
        Assert.That(env.Calls.IndexOf("verify-app-login"), Is.LessThan(env.Calls.IndexOf("write:" + ConfigPath)));
        Assert.That(env.Calls.IndexOf("write:" + ConfigPath), Is.LessThan(env.Calls.IndexOf("start apppool ISTDocAi")));
        AssertCredentials(env.AppChecks.Last(), "master", AppLogin, Replacement);
        AssertNoPasswordLeak(env, input, retryWithWrongPassword, resume);
    }

    [Test]
    public async Task SQL_model_check_uses_installed_connection_as_written_and_hides_connection_errors()
    {
        var env = new Fake { ReadKey = true, Models = null };
        var install = SqlInstallInput("2", passwords: [AppPassword, ""]);
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, install), Is.Zero, install.RenderedOutput);
        var config = JsonNode.Parse(env.Files[ConfigPath])!;
        var connection = ConfigConnection(env) + ";Application Name=CheckTest";
        config["ConnectionStrings"]!["DefaultConnection"] = connection;
        env.Files[ConfigPath] = config.ToJsonString();
        var check = new Input();
        Assert.That(await ServerSetupRunner.Execute(["check"], env, check), Is.Zero, check.RenderedOutput);
        Assert.That(env.ModelConnection, Is.EqualTo(connection));
        Assert.That(check.Output, Has.Member("AI models: not checked: cannot read the DocAi database.").And.None.Contains("Windows login"));
        AssertNoPasswordLeak(env, install, check);
    }

    [Test]
    public async Task SQL_password_is_not_a_ServerSetup_argument()
    {
        var env = new Fake();
        var input = new Input();
        Assert.That(await ServerSetupRunner.Execute(["install", "--sql-password", AppPassword], env, input), Is.EqualTo(1));
        Assert.That(input.RenderedOutput, Does.Contain("Unknown"));
        AssertNoPasswordLeak(env, input);
    }

    private static string NextStep(Input c)
    {
        var titles = c.Output.Count(line => line is "NEXT STEP" or "SETUP COMPLETE");
        Assert.That(titles, Is.LessThanOrEqualTo(1), string.Join('\n', c.Output));
        return string.Join('\n', c.Output.SkipWhile(line => line is not ("NEXT STEP" or "SETUP COMPLETE")));
    }

    [Test]
    public async Task Server_steps_lead_to_each_other_in_order()
    {
        var package = PackageInput();
        Assert.That(await ServerSetupRunner.Execute(["package", "--yes"], PackageEnvironment(), package), Is.Zero);
        Assert.That(NextStep(package), Does.Contain("Tool:   ISTDocAi.ServerSetup.exe inside the copied folder").And.Contain("Choose: 2) Install").And.Contain("6) Update"));

        var env = new Fake { ReadKey = true }; var install = InstallInput("3");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, install), Is.EqualTo(2));
        Assert.That(NextStep(install), Does.Contain("app-login.sql").And.Contain("Choose: 2) Install").And.Not.Contain("Health check"));

        var resumed = new Input("2", "");
        Assert.That(await ServerSetupRunner.Execute(["install", "--yes"], env, resumed), Is.Zero, string.Join('\n', resumed.Output));
        Assert.That(NextStep(resumed), Does.Contain("Choose: 4) Health check"));

        var check = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["check"], env, check), Is.Zero, string.Join('\n', check.Output));
        Assert.That(NextStep(check), Does.Contain("Where:  the customer's kit server").And.Contain("Choose: 1) Create the AI tables in the company database"));

        var update = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["update", "--yes"], env, update), Is.Zero);
        Assert.That(NextStep(update), Does.Contain("Choose: 4) Health check"));

        var kept = new Input("no");
        Assert.That(await ServerSetupRunner.Execute(["remove"], env, kept), Is.EqualTo(3));
        Assert.That(NextStep(kept), Does.Contain("Nothing was changed. When you are ready, run: 9) Remove the service"));

        var removed = new Input("");
        Assert.That(await ServerSetupRunner.Execute(["remove", "--yes"], env, removed), Is.Zero);
        Assert.That(NextStep(removed), Is.Empty);
    }
}

[Category("Pure")]
public sealed class KitAndServerMenuTests
{
    private const string Admin = "Administrator: no - choices marked * need it.\nClose this window, right-click the exe and choose Run as administrator.";
    private const string ReturnPrompt = "Press Enter to return to the menu";
    private const string ClosePrompt = "Press Enter to close";

    private sealed class Input(params string[] lines) : IInteractiveProvisionConsole
    {
        private readonly Queue<string> input = new(lines);
        public bool IsInputRedirected { get; init; }
        public List<string> Output { get; } = [];
        public int Reads { get; private set; }
        public string? ReadLine() { Reads++; return input.Count == 0 ? null : input.Dequeue(); }
        public ConsoleKeyInfo ReadKey() => throw new AssertionException("Unexpected key prompt.");
        public void Write(string text) => Output.Add(text);
        public void WriteLine(string text) => Output.Add(text);
        public void ReplaceInput(int echoedLength, string replacement)
        {
            Output.RemoveRange(Output.Count - echoedLength, echoedLength);
            if (replacement.Length > 0) Output.Add(replacement);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task All_numbered_actions_and_every_documented_command_are_reachable(bool kit)
    {
        const string target = @"C:\menu-export";
        (string Choice, string Command)[] routes = kit
            ? [("1", "database"), ("02", "prepare"), ("3", "activate"), ("4", "status"), ("5", "pairing"), ("6", "cancel"), ("7", "--export-sql"), ("8", "trust-certificate"), ("9", "--help")]
            : [("1", "package"), ("2", "install"), ("3", "apply"), ("4", "check"), ("5", "status"), ("6", "update"), ("7", "identity-renew"), ("08", "--export-sql"), ("9", "remove"), ("c", "azure"), ("h", "--help")];
        var lines = routes.SelectMany(route => route.Command == "--export-sql" ? new[] { route.Choice, target, "" } : new[] { route.Choice, "" });
        var c = new Input([.. lines, "0"]);
        var arguments = new List<string[]>();
        Assert.That(await ConsoleLifetime.Run([], kit, c, () => true, (args, menu) =>
        {
            Assert.That(menu, Is.True);
            arguments.Add(args);
            return Task.FromResult(0);
        }, () => true), Is.Zero);
        var expected = routes.Select(route => route.Command == "--export-sql" ? new[] { route.Command, target } : route.Command == "azure" ? new[] { "azure", "identity" } : new[] { route.Command });
        Assert.That(arguments, Is.EqualTo(expected));
        var help = kit ? ProvisionHelp.Kit : ServerSetupRunner.Help;
        var executable = kit ? "ISTDocAi.KitSetup.exe " : "ISTDocAi.ServerSetup.exe ";
        var documented = help.Split('\n').Where(line => line.StartsWith(executable, StringComparison.Ordinal))
            .SelectMany(line => line[executable.Length..].Split(' ')[0].Split('|'));
        Assert.That(arguments.Select(args => args[0]).Where(command => command != "--help"), Is.EquivalentTo(documented));
        Assert.That(c.Output.Count(line => line == ReturnPrompt), Is.EqualTo(routes.Length));
        Assert.That(c.Output, Has.None.EqualTo(ClosePrompt));
    }

    [TestCase(true, "0")][TestCase(false, "000")][TestCase(true, null)][TestCase(false, null)]
    public async Task Empty_interactive_arguments_show_menu_and_exit_without_close_pause(bool kit, string? choice)
    {
        var c = new Input(choice is null ? [] : [choice]);
        Assert.That(await ConsoleLifetime.Run([], kit, c, () => true, (_, _) => throw new AssertionException("Unexpected action."),
            () => throw new AssertionException("Menu must not check the close pause.")), Is.Zero);
        var help = kit ? ProvisionHelp.Kit : ServerSetupRunner.Help;
        var header = c.Output[1];
        Assert.That(help, Does.StartWith(header));
        Assert.That(c.Output[2], Does.StartWith("Steps in order"));
        Assert.That(c.Output, Does.Contain("Administrator: yes").And.Contain("0) Exit"));
        Assert.That(c.Reads, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Empty_redirected_arguments_only_dispatch_help_without_reading_input(bool kit)
    {
        var c = new Input { IsInputRedirected = true };
        Assert.That(await ConsoleLifetime.Run([], kit, c, () => throw new AssertionException("Unexpected elevation probe."), (args, menu) =>
        {
            Assert.That(menu, Is.False);
            Assert.That(args, Is.EqualTo(new[] { "--help" }));
            return kit ? ProvisionRunner.Run(args, true, c) : ServerSetupRunner.Execute(args, new ServerSetupTests.Fake(), c);
        }, () => throw new AssertionException("Redirected help must not check the close pause.")), Is.Zero);
        Assert.That(c.Output.Single(), Is.EqualTo(kit ? ProvisionHelp.Kit : ServerSetupRunner.Help));
        Assert.That(c.Reads, Is.Zero);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Explicit_arguments_and_exit_code_pass_through_to_the_runner(bool kit)
    {
        var c = new Input("");
        string[] arguments = kit ? ["activate", "--site", "KIT/", "--yes"] : ["update", "--yes"];
        Assert.That(await ConsoleLifetime.Run(arguments, kit, c, () => throw new AssertionException("Unexpected elevation probe."), (args, menu) =>
        {
            Assert.That(menu, Is.False);
            Assert.That(args, Is.SameAs(arguments));
            return Task.FromResult(2);
        }, () => true), Is.EqualTo(2));
        Assert.That(c.Output, Is.EqualTo(new[] { ClosePrompt }));
        Assert.That(c.Reads, Is.EqualTo(1));
    }

    [TestCase(true, "2")][TestCase(true, "3")][TestCase(true, "5")][TestCase(true, "6")][TestCase(true, "8")]
    [TestCase(false, "2")][TestCase(false, "3")][TestCase(false, "4")][TestCase(false, "5")][TestCase(false, "6")][TestCase(false, "7")][TestCase(false, "9")]
    public async Task Administrator_choices_are_blocked_before_prompts_or_command_dispatch(bool kit, string choice)
    {
        var c = new Input(choice, "0");
        Assert.That(await ConsoleLifetime.Run([], kit, c, () => false, (_, _) => throw new AssertionException("Unexpected action."), () => true), Is.Zero);
        Assert.That(c.Output.Count(line => line == Admin), Is.EqualTo(2));
        Assert.That(c.Output.Count(line => line == "0) Exit"), Is.EqualTo(1), "The menu must not be printed again over the reason.");
        Assert.That(c.Output, Has.None.EqualTo(ReturnPrompt));
        Assert.That(c.Reads, Is.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Invalid_input_and_failed_commands_return_to_the_menu(bool kit)
    {
        var c = new Input("invalid", "1", "", "0");
        Assert.That(await ConsoleLifetime.Run([], kit, c, () => false, (_, _) => Task.FromResult(2), () => true), Is.Zero);
        Assert.That(c.Output, Does.Contain("Invalid choice. Try again.").And.Contain("Action ended with exit code 2.").And.Contain(ReturnPrompt));
        Assert.That(c.Output.Count(line => line == "Choice: "), Is.EqualTo(3));
        Assert.That(c.Output.Count(line => line == "0) Exit"), Is.EqualTo(2), "Only the action prints the menu again.");
        Assert.That(c.Output, Has.None.EqualTo(ClosePrompt));
    }

    [Test]
    public async Task Kit_manual_folder_is_displayed_reused_only_for_IIS_choices_and_clearable()
    {
        const string folder = @"C:\Kit";
        const string account = @"IIS AppPool\Kit";
        var c = new Input("C", folder, account, "", "2", "", "3", "", "4", "", "5", "", "6", "", "1", "", "c", "", "", "2", "", "0");
        var arguments = new List<string[]>();
        Assert.That(await ConsoleLifetime.Run([], true, c, () => true, (args, _) =>
        {
            arguments.Add(args);
            return Task.FromResult(0);
        }, () => false), Is.Zero);
        var expected = new[] { "prepare", "activate", "status", "pairing", "cancel" }
            .Select(command => new[] { command, "--path", folder, "--pool-account", account })
            .Concat([["database", "--path", folder], ["prepare"]]);
        Assert.That(arguments, Is.EqualTo(expected));
        Assert.That(c.Output.Count(line => line.StartsWith("Kit folder: " + folder, StringComparison.Ordinal)), Is.EqualTo(7));
        Assert.That(c.Output.Count(line => line == "Pool account: "), Is.EqualTo(1));
    }
}
