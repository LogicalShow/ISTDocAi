using System.Data;
using System.Text;
using System.Xml.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Provisioning;

public static class ServerSetupRunner
{
    public const string OwnedMarker = ".istdocai-setup";
    internal const string SetupLoginRefused = "SQL Server refused the setup login or its password.";
    private const string FreshInstallOnly = "An installation journal exists; --connection-string applies only to a new install.";
    public const string Help = SetupToolMenus.ServerPurpose + "\n\n" + Commands;
    private const string Commands = """
        ISTDocAi.ServerSetup.exe package|install|update|remove|check|identity-renew [--yes] [--help]
        ISTDocAi.ServerSetup.exe azure identity [create|renew] (creates the certificate PFX; same options as OperatorTool)
        ISTDocAi.ServerSetup.exe apply|status [--site NAME | --path FOLDER --pool-account ACCOUNT] [pairing options] [--yes] [--help]
        ISTDocAi.ServerSetup.exe --export-sql FOLDER
        package, help and --export-sql need no elevation.
        status requires an administrator terminal. Use --path FOLDER with --pool-account ACCOUNT to select an application missing from the IIS list.
        install/update/remove/apply/check/identity-renew require an administrator terminal. --yes skips final confirmation only.
        install continues a partial journal; remove keeps database, imported certificate and secrets.
        For a new install, add --connection-string "..." without a password. With --yes, a failed SQL connection test exits with code 2.
        Exit: 0 success; 1 invalid/refused; 2 environment/action needed; 3 cancelled.
        """;
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true };
    public static ServerJournal? Load(ServerEnvironment env)
    {
        if (!env.Exists(env.JournalPath)) return null;
        var journal = JsonSerializer.Deserialize<ServerJournal>(env.Read(env.JournalPath)) ?? throw new CliRefusal("Invalid setup journal.");
        if (journal.Version != 1 || journal.Install is null || journal.Started.Any(s => !ServerSetupModel.InstallSteps.Contains(s))) throw new CliRefusal("Unsupported setup journal.");
        _ = SqlNames.SqlServerName(journal.Install.SqlServer, allowEmptyPart: true);
        return journal;
    }
    public static Task<int> Execute(string[] args, ServerEnvironment env, IProvisionConsole console, bool requireRemovalToken = false)
        => SetupFlow.Track(console, SetupFlow.Match(SetupFlow.ServerTool, args),
            tracked => ExecuteCore(args, env, tracked, requireRemovalToken));

    private static async Task<int> ExecuteCore(string[] args, ServerEnvironment env, IProvisionConsole console, bool requireRemovalToken)
    {
        try
        {
            if (args.Contains("--sql-password", StringComparer.Ordinal)) throw new CliRefusal("Unknown option. Run --help.");
            if (args.Length == 0 || args is ["--help"] or ["-h"] or ["--export-sql", "--help" or "-h"]) { console.WriteLine(Help); return 0; }
            if (args[0] != "install" && args.Skip(1).Contains("--connection-string"))
                throw new CliRefusal("Unknown or duplicate option. Run --help.");
            if (args is ["--export-sql", var folder] && !folder.StartsWith("--", StringComparison.Ordinal))
            {
                var path = Path.Combine(Path.GetFullPath(folder.Trim('"')), "app-login.sql");
                if (env.Exists(path)) throw new CliRefusal("SQL export refuses to overwrite existing files.");
                env.Write(path, ServerSetupModel.AppLoginSql("WINDOWS_DOMAIN\\APP_ACCOUNT"));
                console.WriteLine("SQL exported: replace WINDOWS_DOMAIN\\APP_ACCOUNT with the pool's Windows account.");
                SetupFlow.Show(console, SetupOutcome.ServerLoginExported);
                return 0;
            }
            if (args[0] is "apply" or "status")
            {
                if (args.Contains("--help")) { console.WriteLine(ProvisionHelp.Server + Environment.NewLine + Commands); return 0; }
                if (!args.Contains("--site") && !args.Contains("--path"))
                {
                    ServerJournal? journal = null;
                    try { journal = Load(env); }
                    catch (UnauthorizedAccessException) when (args[0] == "status") { console.WriteLine("Private journal unavailable to this account; select the application or use --path with --pool-account."); }
                    if (journal is not null) args = [.. args, "--site", journal.Install.Site + "/"];
                }
                return await ProvisionRunner.Run(args, false, console);
            }
            if (args[0] == "azure")
            {
                if (args.Contains("--help")) { console.WriteLine(Help); return 0; }
                ServerInstall? installed = null;
                // The ids of this server are only defaults, so a missing or private journal is no problem.
                try { installed = Load(env)?.Install; } catch (Exception) { }
                return await env.AzureIdentity(args, installed, console);
            }
            if (!new[] { "package", "install", "update", "remove", "check", "identity-renew" }.Contains(args[0]))
                throw new CliRefusal("Unknown or duplicate option. Run --help.");
            var options = new HashSet<string>(StringComparer.Ordinal);
            string? connectionString = null;
            for (var index = 1; index < args.Length; index++)
            {
                var option = args[index];
                if (options.Add(option))
                {
                    if (option is "--yes" or "--help") continue;
                    if (args[0] == "install" && option == "--connection-string" && index + 1 < args.Length &&
                        !args[index + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        connectionString = args[++index];
                        continue;
                    }
                }
                throw new CliRefusal("Unknown or duplicate option. Run --help.");
            }
            if (connectionString is not null && env.Exists(env.JournalPath)) throw new CliRefusal(FreshInstallOnly);
            var supplied = connectionString is null ? null : ServerConnectionString.Parse(connectionString, fromCommandLine: true, console: console);
            if (options.Contains("--help")) { console.WriteLine(Help); return 0; }
            var yes = options.Contains("--yes");
            if (args[0] == "package") return Package(env, console, yes);
            if (!env.Elevated) throw new CliEnvironment("Run from an administrator terminal.");
            var admin = new Lazy<AdminSql>(() => AdminSql.Ask(console));
            if (args[0] == "check") return await Check(Load(env) ?? throw NotInstalled(console, "No installation journal found."), env, console, admin);
            if (args[0] == "install") return await Install(env, console, yes, admin, supplied);
            using var commandLock = env.Lock();
            var state = Load(env);
            if (state is null) throw NotInstalled(console, "Not installed by this tool.", remove: args[0] == "remove");
            if (args[0] == "identity-renew") return await IdentityRenew(state, env, console, yes);
            if (args[0] == "remove") return Remove(state, env, console, yes, requireRemovalToken, admin);
            return await Update(state, env, console, yes);
        }
        catch (SqlException e) when (args.FirstOrDefault() != "install" && e.Number is >= 50000 and <= 51999) { console.WriteLine("REFUSED: " + e.Message); return 1; }
        catch (CliRefusal e) { console.WriteLine(e.Message); return 1; }
        catch (CliCancelled) { console.WriteLine("Cancelled."); return 3; }
        catch (CliEnvironment e) { console.WriteLine("ACTION NEEDED: " + e.Message); return 2; }
        catch (UnauthorizedAccessException) { console.WriteLine("Run from an administrator terminal."); return 2; }
        catch (Exception) { console.WriteLine("ACTION NEEDED: Setup failed; details suppressed to protect secrets. Check permissions and configuration; inspect the journal before rerunning."); return 2; }
    }
    private static CliRefusal NotInstalled(IProvisionConsole console, string message, bool remove = false)
    {
        if (remove) SetupFlow.Nothing(console);
        else SetupFlow.Show(console, SetupOutcome.ServerNotInstalled);
        return new(message);
    }
    private static void ConfirmUnchanged(IProvisionConsole console, bool yes, SetupRoute route)
    {
        try { CliPrompts.Confirm(console, yes); }
        catch (CliCancelled) { SetupFlow.Unchanged(console, route); throw; }
    }

    private static string AskPath(IProvisionConsole c, string label, string? fallback = null) => Path.GetFullPath(CliPrompts.Ask(c, label, fallback).Trim().Trim('"'));
    private static JsonObject Object(ServerEnvironment env, string path) => JsonNode.Parse(env.Read(path), null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject();
    private static bool HasSqlPassword(byte[] configuration)
    {
        var json = configuration.AsSpan();
        if (json.StartsWith("\uFEFF"u8)) json = json[3..];
        var settings = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (settings?["ConnectionStrings"] is not JsonObject connections) return false;
        foreach (var entry in connections)
        {
            if (entry.Value is not JsonValue value || !value.TryGetValue<string>(out var connection)) continue;
            try { if (new SqlConnectionStringBuilder(connection).Password.Length > 0) return true; }
            catch (ArgumentException) { return true; } // A nonstandard connection string may contain a credential.
        }
        return false;
    }
    private static ServerSettings Settings(ServerEnvironment env, string folder)
    {
        if (!env.Exists(Path.Combine(folder, "app", IisDiscovery.ServiceAssemblyFileName))) throw new CliRefusal($"Package app/{IisDiscovery.ServiceAssemblyFileName} is missing.");
        var settings = JsonSerializer.Deserialize<ServerSettings>(env.Read(Path.Combine(folder, "server-settings.json")), Json) ?? throw new CliRefusal("server-settings.json is missing or invalid.");
        ServerSetupModel.ValidateIdentity(settings.TenantId, settings.ClientId, settings.Thumbprint, settings.NotAfter);
        ServerSetupModel.Endpoint(settings.BlobEndpoint); ServerSetupModel.Endpoint(settings.DocumentIntelligenceEndpoint);
        RejectDevelopment(env, folder); return settings;
    }
    private static void RejectDevelopment(ServerEnvironment env, string folder)
    {
        foreach (var name in new[] { "appsettings.Development.json", "appsettings.Local.json" })
            if (env.Exists(Path.Combine(folder, "app", name))) throw new CliRefusal("Development/Local configuration must not be packaged.");
        foreach (var path in env.EnumerateFiles(Path.Combine(folder, "app")))
        {
            if (new[] { ".pfx", ".p12", ".key" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) throw new CliRefusal("Private key material must not be packaged.");
            if (!Path.GetFileName(path).StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            using var document = JsonDocument.Parse(env.Read(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            void Check(JsonElement node)
            {
                if (node.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in node.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(p.Value.GetString()))
                        {
                            if (Regex.IsMatch(p.Name, "password|apikey|clientsecret|webhooksecret[12]$|sharedaccesssignature", RegexOptions.IgnoreCase) ||
                                Regex.IsMatch(p.Value.GetString()!, @"(?i)(password|pwd|accountkey|sharedaccesssignature)\s*=")) throw new CliRefusal("Secret-bearing application settings must not be packaged.");
                        }
                        Check(p.Value);
                    }
                }
                else if (node.ValueKind == JsonValueKind.Array) foreach (var item in node.EnumerateArray()) Check(item);
            }
            Check(document.RootElement);
        }
    }
    private static string PackageFolder(ServerEnvironment env, IProvisionConsole c) => AskPath(c, "Package folder", env.Exists(Path.Combine(env.ExecutableFolder, "app", IisDiscovery.ServiceAssemblyFileName)) && env.Exists(Path.Combine(env.ExecutableFolder, "server-settings.json")) ? env.ExecutableFolder : null);
    private static int Package(ServerEnvironment env, IProvisionConsole c, bool yes)
    {
        var source = AskPath(c, "ISTDocAi folder");
        if (!env.Exists(Path.Combine(source, "ISTDocAi.sln")) || !env.Exists(Path.Combine(source, "ISTDocAi.UI", "ISTDocAi.UI.Server"))) throw new CliRefusal("ISTDocAi.sln and ISTDocAi.UI/ISTDocAi.UI.Server are required.");
        var output = AskPath(c, "Output folder (must not exist)");
        if (env.Exists(output)) throw new CliRefusal("Output folder already exists.");
        var identity = Object(env, AskPath(c, "Identity JSON path"));
        var tenant = identity["tenantId"]?.GetValue<string>() ?? ""; var client = identity["clientId"]?.GetValue<string>() ?? "";
        var thumb = identity["thumbprint"]?.GetValue<string>() ?? "";
        if (!DateTimeOffset.TryParse(identity["notAfter"]?.GetValue<string>(), out var expiry)) throw new CliRefusal("Identity notAfter is required.");
        ServerSetupModel.ValidateIdentity(tenant, client, thumb, expiry);
        var infraPath = CliPrompts.Ask(c, "Infra outputs JSON path (blank to enter endpoints)").Trim().Trim('"');
        var infra = infraPath.Length == 0 ? new JsonObject() : Object(env, Path.GetFullPath(infraPath));
        var blob = ServerSetupModel.Endpoint(infra["blobEndpoint"]?["value"]?.GetValue<string>() ?? CliPrompts.Ask(c, "Blob account URL"));
        var di = ServerSetupModel.Endpoint(infra["documentIntelligenceEndpoint"]?["value"]?.GetValue<string>() ?? CliPrompts.Ask(c, "Document Intelligence endpoint"));
        c.WriteLine("Publish framework-dependent Release app to " + output); ConfirmUnchanged(c, yes, SetupRoute.ServerPackage);
        env.CreateFolder(output);
        if (env.Process("dotnet", "publish", Path.Combine(source, "ISTDocAi.UI", "ISTDocAi.UI.Server"), "-c", "Release", "--self-contained", "false", "-p:BuildClient=false", "-o", Path.Combine(output, "app")).Code != 0)
            throw new CliEnvironment("dotnet publish failed. Inspect build configuration; choose a new output folder for retry.");
        RejectDevelopment(env, output);
        var settings = new ServerSettings(tenant, client, thumb, expiry, blob, di, typeof(ServerSetupRunner).Assembly.GetName().Version?.ToString() ?? "1", DateTimeOffset.UtcNow);
        env.Write(Path.Combine(output, "server-settings.json"), JsonSerializer.Serialize(settings, Json));
        env.CopyExecutable(Path.Combine(output, "ISTDocAi.ServerSetup.exe"));
        c.WriteLine("DONE package (non-secret).");
        SetupFlow.Show(c, SetupOutcome.ServerPackageBuilt);
        return 0;
    }
    private static string[] CheckPrerequisites(ServerEnvironment env, IProvisionConsole c)
    {
        var missing = env.MissingFeatures();
        if (missing.Length > 0)
        {
            c.WriteLine("Missing IIS features: " + string.Join(", ", missing));
            if (!Agree(c, "Enable these IIS features with dism.exe?")) throw new CliEnvironment("Install the missing IIS features, then rerun.");
        }
        else CheckHostingBundle(env);
        return missing;
    }
    private static void CheckHostingBundle(ServerEnvironment env)
    {
        if (!env.HostingReady()) throw new CliEnvironment("Install the .NET 10 Hosting Bundle (ASP.NET Core Module V2 and Microsoft.AspNetCore.App 10.x): https://dotnet.microsoft.com/download/dotnet/10.0 then rerun.");
    }
    public static bool Agree(IProvisionConsole c, string label) => CliPrompts.Ask(c, label + " yes/no", "no").Equals("yes", StringComparison.OrdinalIgnoreCase);
    private static (ServerInstall Install, string? Password, bool PasswordPasted) Questions(ServerEnvironment env, IProvisionConsole c, string package,
        ServerSettings settings, ServerConnectionString? pasted, bool yes)
    {
        var site = CliPrompts.Ask(c, "Site and pool name", "ISTDocAi");
        if (!Regex.IsMatch(site, @"\A[A-Za-z][A-Za-z0-9_.-]{0,63}\z")) throw new CliRefusal("Invalid site name.");
        var host = CliPrompts.Ask(c, "HTTPS host name (blank for no SNI)", "");
        if (host.Length > 0 && Uri.CheckHostName(host) != UriHostNameType.Dns) throw new CliRefusal("Invalid DNS host name.");
        if (!int.TryParse(CliPrompts.Ask(c, "HTTPS port", "443"), out var port) || port is < 1 or > 65535) throw new CliRefusal("Invalid HTTPS port.");
        var certificates = env.Certificates();
        for (var n = 0; n < certificates.Count; n++)
        {
            var certificate = certificates[n];
            var trustLabel = certificate.MachineTrusted ? "trusted by this machine" : "NOT trusted by this machine";
            if (certificate.Development) trustLabel += " | development certificate";
            c.WriteLine($"{n + 1}. {certificate.Subject} | names: {certificate.Names} | expires {certificate.Expires:u} | {certificate.Thumbprint} | {trustLabel}");
        }
        if (certificates.Count == 0) throw new CliEnvironment("No valid LocalMachine/My HTTPS certificate with private key and Server Authentication EKU.");
        if (!int.TryParse(CliPrompts.Ask(c, "HTTPS certificate number", "1"), out var selected) || selected < 1 || selected > certificates.Count) throw new CliRefusal("Invalid certificate selection.");
        var chosen = certificates[selected - 1];
        var trustWarning = !chosen.MachineTrusted || chosen.Development;
        var nameMismatch = host.Length > 0 && !CertificateNameMatches(chosen.Names, host);
        if (trustWarning)
            c.WriteLine("WARNING: This certificate is not trusted by other accounts on this machine and will not be trusted by customers' kit servers. Kit calls to DocAi will fail. Use a certificate from a public certificate authority for the DocAi host name." +
                (chosen.Development ? " It is a development certificate." : ""));
        if (nameMismatch) c.WriteLine($"WARNING: The certificate names do not include {host}.");
        if ((trustWarning || nameMismatch) && !Agree(c, "Use this certificate anyway?"))
            throw new CliRefusal("Choose a trusted HTTPS certificate and rerun install.");
        var folder = AskPath(c, "Install folder", @"C:\inetpub\ISTDocAi");
        c.WriteLine("With Windows SQL authentication, a remote SQL Server needs a domain account for the application pool (not needed with a SQL login).");
        var account = CliPrompts.Ask(c, "Pool identity: ApplicationPoolIdentity or DOMAIN\\account", "ApplicationPoolIdentity");
        if (account == "ApplicationPoolIdentity") account = "IIS APPPOOL\\" + site;
        _ = ServerSetupModel.AppLoginSql(account);
        ServerInstall install;
        string? password;
        var unattendedConnection = pasted is not null && yes;
        while (true)
        {
            pasted ??= CliPrompts.Ask(c, "SQL connection for the DocAi service: 1) answer questions 2) paste connection string", "1") switch
            {
                "1" => null,
                "2" => ServerConnectionString.Paste(c, "DocAi SQL connection string", serverSetup: true),
                _ => throw new CliRefusal("Choose 1 or 2.")
            };
            var (server, database, trust, sqlLogin) = pasted is null
                ? SqlQuestions(c)
                : (pasted.Server, pasted.Database, pasted.TrustServerCertificate, pasted.SqlLogin);
            password = sqlLogin is null ? null : pasted?.Password
                ?? ServerSetupModel.AppPassword(CliPrompts.Password(c, "DocAi SQL login password"));
            install = new ServerInstall(package, site, host, port, chosen.Thumbprint, folder, account, server, database, trust,
                settings.TenantId, settings.ClientId, settings.Thumbprint, "", sqlLogin,
                pasted?.Encrypt, pasted?.MultiSubnetFailover ?? false, pasted?.ConnectTimeout, pasted?.ApplicationName);
            if (pasted is not null)
            {
                if (pasted.Encrypt == "Optional")
                    c.WriteLine("WARNING: Encrypt=False sends SQL traffic without encryption when the server allows it. Use Encrypt=True unless your SQL Server cannot encrypt.");
                var loginLabel = sqlLogin is null ? "Windows (pool identity)" : "SQL login " + sqlLogin;
                c.WriteLine($"SQL from connection string: server {server} | database {database} | login {loginLabel} | Encrypt {pasted.Encrypt} | TrustServerCertificate {(trust ? "yes" : "no")} | MultiSubnetFailover {(pasted.MultiSubnetFailover ? "yes" : "no")} | Connect Timeout {pasted.ConnectTimeout}");
            }

            var failure = SqlConnectionTest.Run(c, ServerSetupModel.Connection(install, password: password), env.OpenSqlProbe, serverSetup: true);
            if (failure is null) break;
            if (unattendedConnection) throw new CliEnvironment(failure);

            c.WriteLine(failure);
            switch (CliPrompts.Ask(c, "SQL connection test failed: 1) change the SQL answers 2) continue anyway 3) cancel", "1"))
            {
                case "1":
                    pasted = null;
                    continue;
                case "2":
                    c.WriteLine("WARNING: Continuing without a working SQL connection. The site will not start until SQL works.");
                    break;
                case "3":
                    throw new CliCancelled();
                default:
                    throw new CliRefusal("Choose 1, 2 or 3.");
            }
            break;
        }
        var pfx = AskPath(c, "Identity PFX path"); var sidecar = Path.ChangeExtension(pfx, ".json");
        var tenant = settings.TenantId; var client = settings.ClientId; var thumb = settings.Thumbprint;
        if (env.Exists(sidecar))
        {
            var identity = Object(env, sidecar);
            tenant = identity["tenantId"]?.GetValue<string>() ?? ""; client = identity["clientId"]?.GetValue<string>() ?? ""; thumb = identity["thumbprint"]?.GetValue<string>() ?? "";
            if (!DateTimeOffset.TryParse(identity["notAfter"]?.GetValue<string>(), out var expiry)) throw new CliRefusal("Identity notAfter is required.");
            ServerSetupModel.ValidateIdentity(tenant, client, thumb, expiry);
        }
        return (install with { Pfx = pfx, TenantId = tenant, ClientId = client, Thumbprint = thumb }, password, pasted?.Password is not null);
    }

    private static (string Server, string Database, bool Trust, string? Login) SqlQuestions(IProvisionConsole c)
    {
        var server = SqlNames.SqlServerName(CliPrompts.Ask(c, "SQL Server"));
        var database = CliPrompts.Ask(c, "Database name", "ISTDocAi");
        if (!Regex.IsMatch(database, @"\A[A-Za-z][A-Za-z0-9_]{0,127}\z")) throw new CliRefusal("Invalid database name.");
        var trust = Agree(c, "TrustServerCertificate (normally no)?");
        var sqlLogin = CliPrompts.Ask(c, "DocAi service SQL authentication: 1) Windows (application pool identity) 2) SQL login", "1") switch
        {
            "1" => null,
            "2" => ServerSetupModel.SqlLoginName(CliPrompts.Ask(c, "DocAi SQL login name")),
            _ => throw new CliRefusal("Choose 1 or 2.")
        };
        return (server, database, trust, sqlLogin);
    }

    private static bool CertificateNameMatches(string names, string host)
    {
        var dnsName = new UriBuilder("https", host).Uri.IdnHost.TrimEnd('.');
        var labelEnd = dnsName.IndexOf('.');
        return names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(name =>
            name.Equals(dnsName, StringComparison.OrdinalIgnoreCase) ||
            (labelEnd > 0 && name.StartsWith("*.", StringComparison.Ordinal) &&
                name.AsSpan(1).Equals(dnsName.AsSpan(labelEnd), StringComparison.OrdinalIgnoreCase)));
    }
    private sealed class AdminSql(string? login = null, string? password = null)
    {
        internal static AdminSql Ask(IProvisionConsole console) =>
            CliPrompts.Ask(console, "Your SQL connection for setup: 1) my Windows login 2) SQL login (sysadmin, or securityadmin+dbcreator)", "1") switch
            {
                "1" => new(),
                "2" => new(ServerSetupModel.SqlLoginName(CliPrompts.Ask(console, "Setup SQL login name")), CliPrompts.Password(console, "Setup SQL login password")),
                _ => throw new CliRefusal("Choose 1 or 2.")
            };
        internal string Connection(ServerInstall install, string database) =>
            ServerSetupModel.ConnectionForLogin(install, database, login, password);
    }
    private static void Step(ServerJournal j, string step, ServerEnvironment env, Action action)
    {
        if (j.Done.Contains(step)) return;
        if (!j.Started.Contains(step)) { j.Started.Add(step); env.Save(j); }
        action(); j.Done.Add(step); env.Save(j);
    }
    private static void RefuseUnowned(ServerJournal j, ServerEnvironment env, Lazy<AdminSql> admin)
    {
        var i = j.Install;
        foreach (var type in new[] { "site", "apppool" })
            if (!j.Started.Contains(type == "site" ? "site" : "pool") && env.ResourceExists(type, i.Site)) throw new CliRefusal("Unowned " + type + " exists; refusing adoption.");
        if (!j.Started.Contains("files") && env.Exists(i.Folder)) throw new CliRefusal("Unowned install folder exists; refusing adoption.");
        if (!j.Started.Contains("binding") && env.BindingExists(i)) throw new CliRefusal("Unowned HTTP SSL binding exists; refusing adoption.");
        if (!j.Started.Contains("site") && env.IisBindingExists(i)) throw new CliRefusal("Unowned IIS binding exists; refusing adoption.");
        if (!j.Started.Contains("login") && SqlAction(i, () => env.LoginExists(admin.Value.Connection(i, "master"), ServerSetupModel.AppLogin(i))))
            throw new CliRefusal("Unowned SQL login exists; refusing adoption.");
        // Existing state folders may belong to another installation; resetting their ACL would lock it out.
        // A marker written by this tool (inside the admin-only state root) lets a reinstall after `remove` reuse them.
        foreach (var name in new[] { "secrets", "logs" })
            if (!j.Started.Contains(name) && env.Exists(Path.Combine(env.StateRoot, name)) && !env.Exists(Path.Combine(env.StateRoot, name, OwnedMarker)))
                throw new CliRefusal("Unowned " + name + " folder exists under " + env.StateRoot + "; refusing adoption.");
    }
    private static int AlreadyInstalled(IProvisionConsole c)
    {
        c.WriteLine("already installed");
        SetupFlow.Show(c, SetupOutcome.ServerInstalled);
        return 0;
    }
    private static async Task<int> Install(ServerEnvironment env, IProvisionConsole c, bool yes, Lazy<AdminSql> admin, ServerConnectionString? supplied)
    {
        var initial = Load(env);
        if (supplied is not null && initial is not null) throw new CliRefusal(FreshInstallOnly);
        if (initial?.Removing == true) throw new CliRefusal("Removal is incomplete. Rerun remove.");
        if (initial?.Complete == true) return AlreadyInstalled(c);
        var missing = CheckPrerequisites(env, c);
        var package = initial?.Install.Package ?? PackageFolder(env, c); var settings = Settings(env, package);
        var (fresh, freshPassword, passwordPasted) = initial is null ? Questions(env, c, package, settings, supplied, yes) : (null, null, false);
        using var commandLock = env.Lock();
        if (supplied is not null && env.Exists(env.JournalPath)) throw new CliRefusal(FreshInstallOnly);
        var saved = Load(env);
        if (saved?.Removing == true) throw new CliRefusal("Removal is incomplete. Rerun remove.");
        if (saved?.Complete == true) return AlreadyInstalled(c);
        if (initial?.Install != saved?.Install) throw new CliRefusal("The installation journal changed. Rerun install.");
        var j = saved ?? new ServerJournal { Install = fresh! };
        var i = j.Install;
        if (missing.Length > 0)
        {
            env.EnableFeatures(missing);
            CheckHostingBundle(env);
        }
        env.Plain(i.Folder); env.Plain(env.StateRoot); RefuseUnowned(j, env, admin);
        var login = ServerSetupModel.AppLogin(i);
        var sqlMode = !string.IsNullOrEmpty(i.SqlLogin);
        var verifyAppLogin = sqlMode && !j.Done.Contains("start");
        var appPassword = verifyAppLogin ? freshPassword ?? ServerSetupModel.AppPassword(CliPrompts.Password(c, "DocAi SQL login password")) : null;
        string pfxPassword = "", poolPassword = "";
        if (!j.Done.Contains("certificate") && env.CertificatePresent(i.Thumbprint))
        {
            // Re-importing would bind the certificate to a new key container and break apps that read the old key.
            j.CertificatePreexisting = true;
            if (!j.Started.Contains("certificate")) j.Started.Add("certificate");
            j.Done.Add("certificate");
            c.WriteLine("OK identity certificate already in LocalMachine\\My; it will not be imported again.");
        }
        if (!j.Done.Contains("certificate"))
        {
            pfxPassword = CliPrompts.Password(c, "PFX password");
            if (!env.ValidatePfx(i.Pfx, pfxPassword).Equals(i.Thumbprint, StringComparison.OrdinalIgnoreCase)) throw new CliRefusal("PFX does not match the identity thumbprint.");
        }
        if (!j.Done.Contains("pool") && !i.Account.StartsWith("IIS APPPOOL\\", StringComparison.OrdinalIgnoreCase)) poolPassword = CliPrompts.Password(c, "Domain account password");
        c.WriteLine($"Install site/pool {i.Site}, HTTPS {i.Host}:{i.Port}, folder {i.Folder}, SQL {i.SqlServer}/{i.Database}, account {i.Account}");
        CliPrompts.Confirm(c, yes); env.Save(j);
        Step(j, "certificate", env, () => env.ImportPfx(i.Pfx, pfxPassword));
        Step(j, "pool", env, () =>
        {
            if (!env.ResourceExists("apppool", i.Site)) env.Iis("add", "apppool", "/name:" + i.Site, "/autoStart:false");
            env.Iis("set", "apppool", i.Site, "/managedRuntimeVersion:", "/startMode:AlwaysRunning", "/processModel.idleTimeout:00:00:00", "/processModel.shutdownTimeLimit:00:03:30");
            if (i.Account.StartsWith("IIS APPPOOL\\", StringComparison.OrdinalIgnoreCase))
                env.Iis("set", "apppool", i.Site, "/processModel.identityType:ApplicationPoolIdentity");
            if (!i.Account.StartsWith("IIS APPPOOL\\", StringComparison.OrdinalIgnoreCase))
            {
                try { env.SetPoolIdentity(i.Site, i.Account, poolPassword); }
                finally { poolPassword = ""; }
            }
            var variables = env.Iis("list", "apppool", i.Site, "/config:*");
            if (!variables.Contains("ASPNETCORE_ENVIRONMENT", StringComparison.Ordinal)) env.Iis("set", "config", "-section:system.applicationHost/applicationPools", $"/+[name='{i.Site}'].environmentVariables.[name='ASPNETCORE_ENVIRONMENT',value='Production']", "/commit:apphost");
        });
        Step(j, "key-read", env, () =>
        {
            if (!env.KeyRead(i.Thumbprint, i.Account)) { j.KeyRuleAdded = true; env.Save(j); env.KeyRule(i.Thumbprint, i.Account, false); }
        });
        Step(j, "secrets", env, () => { var f = Path.Combine(env.StateRoot, "secrets"); env.FolderAcl(f, i.Account, false); env.Write(Path.Combine(f, OwnedMarker), "Created by ISTDocAi.ServerSetup. Keep this file.\r\n"); });
        Step(j, "logs", env, () => { var f = Path.Combine(env.StateRoot, "logs"); env.FolderAcl(f, i.Account, true); env.Write(Path.Combine(f, OwnedMarker), "Created by ISTDocAi.ServerSetup. Keep this file.\r\n"); });
        Step(j, "files", env, () => env.CopyApp(Path.Combine(package, "app"), i.Folder, false));
        var configPath = Path.Combine(i.Folder, "appsettings.Production.json");
        var updateConnection = verifyAppLogin && j.Done.Contains("configuration");
        if (sqlMode) Step(j, "folder-read", env, () => env.FolderAcl(i.Folder, i.Account, false));
        Step(j, "configuration", env, () =>
        {
            var config = ServerSetupModel.Configuration(Object(env, Path.Combine(package, "app", "appsettings.json")), i, env.StateRoot, settings, appPassword).ToJsonString(Json);
            if (sqlMode) env.WriteProtectedConfiguration(configPath, Encoding.UTF8.GetBytes(config), i.Account);
            else env.Write(configPath, config);
            env.IsolateEnvironment(i.Folder);
        });
        if (!sqlMode) Step(j, "folder-read", env, () => env.FolderAcl(i.Folder, i.Account, false));
        Step(j, "site", env, () =>
        {
            if (!env.ResourceExists("site", i.Site)) env.Iis("add", "site", "/name:" + i.Site, "/bindings:https/*:" + i.Port + ":" + i.Host, "/physicalPath:" + i.Folder, "/serverAutoStart:false");
            env.Iis("set", "app", i.Site + "/", "/applicationPool:" + i.Site, "/preloadEnabled:true");
        });
        Step(j, "binding", env, () =>
        {
            if (env.BindingMatches(i)) return;
            if (env.BindingExists(i)) throw new CliRefusal("SSL binding differs from journal. Refusing replacement.");
            if (i.Host.Length > 0) env.Iis("set", "site", i.Site, $"/bindings.[protocol='https',bindingInformation='*:{i.Port}:{i.Host}'].sslFlags:1");
            if (env.Process("netsh.exe", "http", "add", "sslcert", (i.Host.Length > 0 ? "hostnameport=" + i.Host : "ipport=0.0.0.0") + ":" + i.Port,
                "certhash=" + i.TlsThumbprint, "certstorename=MY", "appid={43ACF641-A501-4EE7-B710-196FEC4DA9A0}").Code != 0)
                throw new CliEnvironment("HTTPS binding failed. Inspect the journal and existing HTTP SSL binding before retrying.");
        });
        if (!j.Done.Contains("login"))
        {
            if (!j.Started.Contains("login")) { j.Started.Add("login"); env.Save(j); }
            var choice = CliPrompts.Ask(c, "App-login SQL: 1) run now with the chosen setup login (needs sysadmin or securityadmin+dbcreator); 2) DBA already ran it, continue; 3) write sql/app-login.sql for DBA and stop", "3");
            if (choice == "3")
            {
                env.Write(Path.Combine(package, "sql", "app-login.sql"), sqlMode ? ServerSetupModel.AppLoginDbaSql(login) : ServerSetupModel.AppLoginSql(login));
                c.WriteLine("ACTION NEEDED: Wrote sql/app-login.sql. Pool has not been started.");
                SetupFlow.Show(c, SetupOutcome.ServerLoginDba);
                return 2;
            }
            if (choice is not ("1" or "2")) throw new CliRefusal("Choose 1, 2 or 3.");
            // A pasted password was not typed, so there is no typing mistake to confirm.
            if (choice == "1" && sqlMode && !passwordPasted && !string.Equals(appPassword, CliPrompts.Password(c, "Confirm DocAi SQL login password"), StringComparison.Ordinal))
                throw new CliRefusal("DocAi SQL login passwords do not match. Rerun install and enter the password again.");
            Step(j, "login", env, () =>
            {
                var connection = admin.Value.Connection(i, "master");
                if (choice == "2")
                {
                    var verified = SqlAction(i, () => env.LoginDbCreator(connection, login));
                    if (verified == false) throw new CliRefusal("App login is not a dbcreator member. Ask the DBA to run sql/app-login.sql.");
                    c.WriteLine(verified == true ? "DBA app login verified as dbcreator." : "DBA app login could not be verified with your SQL metadata permissions; continuing.");
                    j.LoginDbaConfirmed = true; env.Save(j);
                    return;
                }
                SqlAction(i, () =>
                {
                    if (!env.LoginExists(connection, login)) { j.LoginCreated = true; env.Save(j); }
                    if (sqlMode)
                        env.Sql(connection, ServerSetupModel.CreateSqlLogin,
                            new SqlParameter("@login", SqlDbType.NVarChar, 128) { Value = login },
                            new SqlParameter("@password", SqlDbType.NVarChar, 128) { Value = appPassword });
                    else env.Sql(connection, ServerSetupModel.AppLoginSql(login));
                    return true;
                });
            });
        }
        if (verifyAppLogin) VerifyAppLogin(i, env, appPassword!);
        if (updateConnection)
        {
            env.Plain(configPath);
            var config = Object(env, configPath);
            ServerSetupModel.SetAppConnection(config, i, appPassword);
            env.WriteProtectedConfiguration(configPath, Encoding.UTF8.GetBytes(config.ToJsonString(Json)), i.Account);
        }
        Step(j, "start", env, () => { env.Iis("set", "apppool", i.Site, "/autoStart:true"); env.Iis("set", "site", i.Site, "/serverAutoStart:true"); env.Iis("start", "apppool", i.Site); env.Iis("start", "site", i.Site); });
        if (!j.Done.Contains("health"))
        {
            if (!j.Started.Contains("health")) { j.Started.Add("health"); env.Save(j); }
            if (!await Live(i, env, c)) throw new CliEnvironment("/health/live failed. Check HTTPS certificate trust, DNS and the server logs; normal TLS validation is required.");
            c.WriteLine("/health/live OK; /health/ready HTTP " + await env.Http(Url(i) + "/health/ready") + ".");
            j.Done.Add("health"); env.Save(j);
        }
        j.Complete = true; env.Save(j); c.WriteLine("DONE installed");
        SetupFlow.Show(c, SetupOutcome.ServerInstalled);
        return 0;
    }
    private static T SqlAction<T>(ServerInstall i, Func<T> action)
    {
        try { return action(); }
        catch (SqlException e) when (e.Number == 18456) { throw new CliRefusal(SetupLoginRefused); }
        catch (SqlException e) when (e.Number == 15118) { throw new CliRefusal("SQL Server rejected the password (password policy). Rerun install with a stronger password."); }
        catch (SqlException) { throw new CliEnvironment($"Cannot connect to SQL Server '{i.SqlServer}' with the chosen setup login. Check the name, network/firewall and your SQL permissions, then rerun."); }
    }
    private static void VerifyAppLogin(ServerInstall install, ServerEnvironment env, string password)
    {
        try { env.VerifyAppLogin(ServerSetupModel.Connection(install, "master", password)); }
        catch (SqlException e) when (e.Number == 18456)
        {
            throw new CliRefusal("SQL Server refused the DocAi SQL login or its password. Nothing was started. Rerun install and enter the password again.");
        }
        catch (SqlException) { throw new CliEnvironment($"Cannot verify the DocAi SQL login on SQL Server '{install.SqlServer}'."); }
    }
    public static string Url(ServerInstall i) => "https://" + (i.Host.Length == 0 ? "localhost" : i.Host) + ":" + i.Port;
    private static async Task<bool> Live(ServerInstall i, ServerEnvironment env, IProvisionConsole c)
    {
        var live = false;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            live = await env.Http(Url(i) + "/health/live") == 200;
            if (live) break;
            if (attempt < 14) await env.Delay();
        }
        await CheckHttps(i, env, c);
        return live;
    }
    private static async Task<bool> CheckHttps(ServerInstall i, ServerEnvironment env, IProvisionConsole c)
    {
        var url = Url(i);
        var trust = await env.HttpsTrust(url);
        if (!trust.Reachable)
        {
            c.WriteLine("HTTPS: cannot connect to " + url);
            return false;
        }
        var host = new Uri(url).Host;
        c.WriteLine($"HTTPS certificate: {trust.Subject} | trusted by this machine: {(trust.MachineTrusted ? "yes" : "no")} | name matches {host}: {(trust.NameMatches ? "yes" : "no")}");
        c.WriteLine($"HTTPS certificate thumbprint (SHA-1): {trust.Thumbprint} | SHA-256: {trust.Sha256}");
        if (!trust.MachineTrusted)
            c.WriteLine("WARNING: Only accounts that trust this certificate personally can call DocAi. The kit's application pool and customers' kit servers will fail. Use a certificate from a public certificate authority, or import its root into Local Computer > Trusted Root Certification Authorities on every kit server.");
        return trust.MachineTrusted && trust.NameMatches && !(trust.Expires <= DateTimeOffset.UtcNow);
    }
    private static async Task<int> IdentityRenew(ServerJournal j, ServerEnvironment env, IProvisionConsole c, bool yes)
    {
        if (!j.Complete || j.Removing) throw new CliRefusal("Complete installation required before identity renewal.");
        var pfx = AskPath(c, "New identity PFX path"); env.Plain(pfx);
        var sidecar = AskPath(c, "Identity JSON path", Path.ChangeExtension(pfx, ".json")); env.Plain(sidecar);
        var identity = Object(env, sidecar);
        var tenant = identity["tenantId"]?.GetValue<string>() ?? ""; var client = identity["clientId"]?.GetValue<string>() ?? "";
        var thumb = identity["thumbprint"]?.GetValue<string>() ?? "";
        if (!DateTimeOffset.TryParse(identity["notAfter"]?.GetValue<string>(), out var expiry)) throw new CliRefusal("Identity notAfter is required.");
        ServerSetupModel.ValidateIdentity(tenant, client, thumb, expiry);
        if (!Guid.Parse(client).Equals(Guid.Parse(j.Install.ClientId)) || !Guid.Parse(tenant).Equals(Guid.Parse(j.Install.TenantId))) throw new CliRefusal("New identity tenant/client id must match the installation journal.");
        if (j.PendingIdentityThumbprint is not null && !j.PendingIdentityThumbprint.Equals(thumb, StringComparison.OrdinalIgnoreCase)) throw new CliRefusal("A different renewal is pending. Finish it before starting another.");
        var password = CliPrompts.Password(c, "PFX password");
        try
        {
            if (!env.ValidatePfx(pfx, password).Equals(thumb, StringComparison.OrdinalIgnoreCase)) throw new CliRefusal("PFX thumbprint does not match identity JSON.");
            var config = Path.Combine(j.Install.Folder, "appsettings.Production.json");
            var before = env.ReadBytes(config); var after = IdentityConfiguration.Replace(before, j.Install.Thumbprint, thumb);
            c.WriteLine("Renew client " + client + " on pool " + j.Install.Site + ": " + j.Install.Thumbprint + " -> " + thumb + ". Keep old certificate; recycle and verify health.");
            ConfirmUnchanged(c, yes, SetupRoute.ServerRenew);
            if (!j.Install.Thumbprint.Equals(thumb, StringComparison.OrdinalIgnoreCase) && !j.PreviousIdentityThumbprints.Contains(j.Install.Thumbprint, StringComparer.OrdinalIgnoreCase)) j.PreviousIdentityThumbprints.Add(j.Install.Thumbprint);
            j.PendingIdentityThumbprint = thumb; env.Save(j);
            if (!env.CertificatePresent(thumb)) env.ImportPfx(pfx, password);
            env.KeyRule(thumb, j.Install.Account, false);
            if (!before.AsSpan().SequenceEqual(env.ReadBytes(config))) throw new CliRefusal("Configuration changed during renewal. Inspect and rerun.");
            if (!string.IsNullOrEmpty(j.Install.SqlLogin) || HasSqlPassword(after)) env.WriteProtectedConfiguration(config, after, j.Install.Account);
            else env.WriteBytes(config, after);
            j.Install = j.Install with { Thumbprint = thumb, Pfx = pfx }; env.Save(j);
            env.Iis("recycle", "apppool", j.Install.Site);
            if (!await Live(j.Install, env, c)) throw new CliEnvironment("Renewal /health/live failed. Old certificate retained; inspect configuration and journal before retrying.");
            var ready = await env.Http(Url(j.Install) + "/health/ready");
            c.WriteLine("/health/live OK; /health/ready HTTP " + ready + ".");
            if (ready != 200) throw new CliEnvironment("Readiness is not healthy. Keep the old Azure credential and certificate while you investigate.");
            j.PendingIdentityThumbprint = null; env.Save(j); c.WriteLine("DONE identity renewed. Old certificate retained.");
            SetupFlow.Show(c, SetupOutcome.ServerRenewed);
            return 0;
        }
        finally { password = ""; }
    }
    private static async Task<int> Update(ServerJournal j, ServerEnvironment env, IProvisionConsole c, bool yes)
    {
        if (!j.Complete || j.Removing) throw new CliRefusal("Complete installation required before update.");
        var package = PackageFolder(env, c); _ = Settings(env, package);
        c.WriteLine("Replace app files for " + j.Install.Site + "; retain production configuration and App_Data."); ConfirmUnchanged(c, yes, SetupRoute.ServerUpdate);
        env.Iis("stop", "apppool", j.Install.Site);
        try { env.CopyApp(Path.Combine(package, "app"), j.Install.Folder, true); env.IsolateEnvironment(j.Install.Folder); }
        finally { env.Iis("start", "apppool", j.Install.Site); }
        if (!await Live(j.Install, env, c)) throw new CliEnvironment("Updated app health check failed. Check TLS trust/DNS and logs.");
        c.WriteLine("DONE updated");
        SetupFlow.Show(c, SetupOutcome.ServerUpdated);
        return 0;
    }
    private static int Remove(ServerJournal j, ServerEnvironment env, IProvisionConsole c, bool yes, bool requireRemovalToken, Lazy<AdminSql> admin)
    {
        c.WriteLine("Remove journal-owned steps: " + string.Join(", ", j.Started) +
            (requireRemovalToken ? "." : ". Keep database, imported certificate and secrets folder."));
        c.WriteLine("Install folder: " + j.Install.Folder);
        if (j.LoginCreated) c.WriteLine("If the app login owns the retained database, transfer that database to your login before dropping the app login.");
        if (requireRemovalToken)
        {
            c.WriteLine("Permanently deletes the journal-owned install folder and everything in it,");
            c.WriteLine("plus the journal-owned IIS site, pool and HTTPS binding.");
            c.WriteLine("Keeps the database and imported certificate.");
            c.WriteLine("Secrets and logs outside the install folder are kept.");
            if (j.KeyRuleAdded) c.WriteLine("Removes the certificate key-read permission added by setup.");
            if (j.LoginCreated) c.WriteLine("Drops the app login created by setup.");
            try
            {
                if (!string.Equals(CliPrompts.Ask(c, "Type REMOVE to continue"), "REMOVE", StringComparison.Ordinal)) throw new CliCancelled();
            }
            catch (CliCancelled) { SetupFlow.Unchanged(c, SetupRoute.ServerRemove); throw; }
        }
        ConfirmUnchanged(c, yes, SetupRoute.ServerRemove);
        j.Removing = true; env.Save(j); var i = j.Install;
        void RemoveStep(string name, Action action)
        {
            if (!j.Started.Contains(name) || j.Removed.Contains(name)) return;
            // Started is the durable write-ahead intent; Removed makes interrupted removal resumable.
            action(); j.Removed.Add(name); env.Save(j);
        }
        RemoveStep("site", () => { if (env.ResourceExists("site", i.Site)) env.Iis("delete", "site", i.Site); });
        RemoveStep("binding", () => { if (!env.BindingExists(i)) return; if (!env.BindingMatches(i)) throw new CliRefusal("SSL binding differs from journal; refusing removal."); var result = env.Process("netsh.exe", "http", "delete", "sslcert", (i.Host.Length > 0 ? "hostnameport=" + i.Host : "ipport=0.0.0.0") + ":" + i.Port); if (result.Code is not (0 or 2)) throw new CliEnvironment("Could not remove owned SSL binding."); });
        RemoveStep("pool", () => { if (env.ResourceExists("apppool", i.Site)) env.Iis("delete", "apppool", i.Site); });
        RemoveStep("key-read", () => { if (j.KeyRuleAdded) env.KeyRule(i.Thumbprint, i.Account, true); });
        RemoveStep("login", () =>
        {
            if (!j.LoginCreated) return;
            var login = ServerSetupModel.AppLogin(i);
            if (string.IsNullOrEmpty(i.SqlLogin)) _ = ServerSetupModel.AppLoginSql(login);
            if (!Regex.IsMatch(i.Database, @"\A[A-Za-z][A-Za-z0-9_]{0,127}\z")) throw new CliRefusal("Invalid journal database.");
            SqlAction(i, () =>
            {
                env.Sql(admin.Value.Connection(i, "master"), $"""
                    IF EXISTS (SELECT 1 FROM sys.databases WHERE name=N'{i.Database}' AND owner_sid=SUSER_SID(N'{login}'))
                    BEGIN
                        DECLARE @owner sysname=ORIGINAL_LOGIN();
                        DECLARE @sql nvarchar(max)=N'ALTER AUTHORIZATION ON DATABASE::[{i.Database}] TO '+QUOTENAME(@owner);
                        EXEC sys.sp_executesql @sql;
                    END;
                    IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}];
                    """);
                return true;
            });
        });
        RemoveStep("files", () => env.DeleteFolder(i.Folder));
        env.DeleteJournal(); c.WriteLine("DONE removed. Database, imported certificate, logs and secrets folder retained."); return 0;
    }
    private static void CheckSqlServerName(ServerInstall i, ServerEnvironment env, IProvisionConsole c)
    {
        string? installed = null;
        var path = Path.Combine(i.Folder, "appsettings.Production.json");
        try
        {
            if (env.Exists(path))
            {
                env.Plain(path);
                var config = JsonNode.Parse(env.Read(path), new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (config?["ConnectionStrings"]?["DefaultConnection"] is JsonValue value && value.TryGetValue<string>(out var connection))
                    installed = new SqlConnectionStringBuilder(connection).DataSource;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or CliRefusal)
        {
            // This diagnostic is advisory. The other checks still report service health.
        }
        foreach (var server in new[] { i.SqlServer.Trim(), installed?.Trim() }.Distinct(StringComparer.OrdinalIgnoreCase))
            if (server?.EndsWith('\\') == true)
                c.WriteLine($"WARNING: The SQL Server name \"{server}\" has an empty instance name. The service may fail to connect. Change it to . (default instance) or .\\NAME in appsettings.Production.json, then recycle the application pool.");
    }
    private static async Task<int> Check(ServerJournal j, ServerEnvironment env, IProvisionConsole c, Lazy<AdminSql> admin)
    {
        var i = j.Install;
        var pool = env.Iis("list", "apppool", i.Site, "/text:state").Trim(); var site = env.Iis("list", "site", i.Site, "/text:state").Trim();
        c.WriteLine("Pool: " + pool); c.WriteLine("Site: " + site);
        var live = await env.Http(Url(i) + "/health/live"); var ready = await env.Http(Url(i) + "/health/ready");
        c.WriteLine($"/health/live HTTP {live}; /health/ready HTTP {ready}");
        var https = await CheckHttps(i, env, c);
        CheckSqlServerName(i, env, c);
        var expiry = env.CertificateExpiry(i.Thumbprint); c.WriteLine("Identity certificate expiry: " + expiry.ToString("u"));
        if (expiry < DateTimeOffset.UtcNow.AddDays(30)) c.WriteLine("WARNING: Identity certificate expires in fewer than 30 days.");
        var secretsPath = Path.Combine(env.StateRoot, "secrets", "webhook-secrets.json");
        var secretsCreated = env.Exists(secretsPath);
        var key = env.KeyRead(i.Thumbprint, i.Account); var acl = secretsCreated && env.SecretsAcl(secretsPath, i.Account);
        c.WriteLine("Private-key Read: " + key + "; secrets file: " + (secretsCreated ? "ACL " + (acl ? "OK" : "WRONG") : "not created yet (apply creates it)"));
        var adminConnection = string.IsNullOrEmpty(i.SqlLogin) ? admin.Value.Connection(i, i.Database) : null;
        var models = await ModelCheck.Run(i, env, c, adminConnection);
        if (live != 200) c.WriteLine("Check TLS trust/DNS and server logs. Normal TLS validation is required.");
        if (pool != "Started" || site != "Started") c.WriteLine("The IIS site or application pool is not started.");
        if (ready != 200) c.WriteLine("Check database, storage, Azure and webhook readiness in the service logs.");
        if (!key || (secretsCreated && !acl)) c.WriteLine("Check the app pool's certificate key or webhook file permissions.");
        if (expiry <= DateTimeOffset.UtcNow) c.WriteLine("The identity certificate is expired.");
        if (pool != "Started" || site != "Started" || live != 200 || ready != 200 || !https || !key || (secretsCreated && !acl) || expiry <= DateTimeOffset.UtcNow || !models) return 2;
        SetupFlow.Show(c, secretsCreated ? SetupOutcome.ServerHealthyWithCustomer : SetupOutcome.ServerHealthy);
        return 0;
    }
}
