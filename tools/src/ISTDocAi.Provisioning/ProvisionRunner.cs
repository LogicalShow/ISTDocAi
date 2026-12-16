using System.Security.Principal;
using System.Security.AccessControl;
using System.Text.Json;

namespace ISTDocAi.Provisioning;

public static class ProvisionRunner
{
    public static Task<int> Run(string[] arguments, bool kit, IProvisionConsole console, ProvisionEnvironment? environment = null) =>
        SetupFlow.Track(console, SetupFlow.Match(kit ? SetupFlow.KitTool : SetupFlow.ServerTool, arguments), tracked => RunCore(arguments, kit, tracked, environment));

    private static async Task<int> RunCore(string[] arguments, bool kit, IProvisionConsole console, ProvisionEnvironment? environment)
    {
        var unelevatedStatus = false;
        try
        {
            environment ??= new ProvisionEnvironment();
            if (kit && arguments is ["--export-sql", "--help" or "-h"]) { console.WriteLine(ProvisionHelp.Kit); return 0; }
            if (kit && arguments is ["--export-sql", var folder] && !folder.StartsWith("--", StringComparison.Ordinal))
            {
                KitDatabase.Export(folder);
                console.WriteLine("DONE SQL exported.");
                SetupFlow.Show(console, SetupOutcome.KitTablesExported);
                return 0;
            }
            var args = CliArguments.Parse(arguments, kit);
            if (args.Help) { console.WriteLine(kit ? ProvisionHelp.Kit : ProvisionHelp.Server); return 0; }
            if (args.Command is not ("status" or "database") && (!OperatingSystem.IsWindows() || !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)))
                throw new CliEnvironment("Administrator access required. Open an administrator terminal and run again.");
            if (kit && args.Command == "database")
            {
                var connection = KitDatabase.CommandLineConnection(args, console);
                var folderPath = args.Get("path") ?? CliPrompts.Ask(console, "Kit folder (contains Web.config)");
                var product = Codes.Part(Value(args, console, "product", "ProductCode", "FWD"), "ProductCode");
                var tenant = Codes.Part(Value(args, console, "tenant", "TenantCode"), "TenantCode");
                var webConfig = environment.Read(Path.Combine(Path.GetFullPath(folderPath.Trim('"')), "Web.config"));
                var result = KitDatabase.Run(webConfig, product, tenant, args, environment, console, connection);
                if (result == 0) SetupFlow.Show(console, SetupOutcome.KitTablesReady);
                return result;
            }
            unelevatedStatus = args.Command == "status" && !environment.Elevated;
            var app = IisDiscovery.Select(args, kit, console, IisDiscovery.Run, () => !unelevatedStatus);
            return kit ? await Kit(args, app, console, environment, unelevatedStatus) : Server(args, app, console, environment, unelevatedStatus);
        }
        catch (Microsoft.Data.SqlClient.SqlException error) when (error.Number is >=50000 and <=51999) { console.WriteLine("REFUSED: " + error.Message); return 1; }
        catch (CliCancelled)
        {
            console.WriteLine("Cancelled. No further steps were run.");
            if (kit && SetupFlow.Match(SetupFlow.KitTool, arguments) is { } route) SetupFlow.Unchanged(console, route);
            return 3;
        }
        catch (CliRefusal error) { console.WriteLine(error.Message); return 1; }
        catch (CliEnvironment error) { console.WriteLine(error.Message); return 2; }
        catch (UnauthorizedAccessException) when (unelevatedStatus) { console.WriteLine(IisDiscovery.StatusNeedsAdministrator); return 2; }
        catch (UnauthorizedAccessException) { console.WriteLine("Run from an administrator terminal."); return 2; }
        catch (Exception error) when (IsOperatorError(error)) { console.WriteLine(error.Message); return 1; }
        catch (Exception) { console.WriteLine("Operation failed; details suppressed. Check file permissions, configuration and concurrent operators, then inspect status before retrying."); return 2; }
    }
    public static bool IsOperatorError(Exception error) =>
        error is InvalidOperationException or ArgumentException && error.TargetSite?.DeclaringType?.Assembly == typeof(Codes).Assembly;

    public static string SecretEntryName(string name)
    {
        try { return Codes.Text(name, "secret name", 127); }
        catch (ArgumentException) { return "<invalid entry>"; }
    }

    public static void PrintPairing(PairingData pairing, IProvisionConsole console)
    {
        console.WriteLine("+--- WARNING: SECRET PAIRING CODE ---+");
        console.WriteLine("Copy by hand to the DocAi server (for example RDP clipboard). Never e-mail or chat it.");
        console.WriteLine("Protect the pairing code like a password. It can be displayed again with pairing.");
        console.WriteLine(PairingCode.Encode(pairing));
        console.WriteLine("+--- END SECRET PAIRING CODE ---+");
    }

    public static string? PreparedDefault(KitSecretsFile file, string key) =>
        file.Get("DocAiProvision:State") == "Prepared" ? file.Get("DocAiProvision:" + key) : null;

    public static void ReportIdentity(IdentityDecision result, IProvisionConsole console, bool reportOnly)
    {
        console.WriteLine((!result.Allowed && reportOnly ? "PROBLEM: " : "") + result.Message);
        if (!result.Allowed && !reportOnly) throw new CliRefusal("Company identity refused. Correct the company database identity before retrying.");
    }

    public static PairingData DecodePastedPairing(string code) => PairingCode.Decode(code.Trim());

    private static string Value(CliArguments args, IProvisionConsole console, string key, string label, string? fallback = null) => args.Get(key) ?? CliPrompts.Ask(console, label, fallback);

    private static T? ReadOptional<T>(string path, Func<string, T> read, bool probeAccess) where T : class
    {
        // Existence checks can hide access denial on protected files.
        if (!probeAccess) return File.Exists(path) ? read(path) : null;
        try { return read(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static void Summary(IisApplication app, IProvisionConsole console)
    {
        console.WriteLine("App: " + app.Name); console.WriteLine("Folder: " + app.Folder); console.WriteLine("Pool account: " + app.Account);
    }
    private static void Identity(IisApplication app, string product, string tenant, IProvisionConsole console, ProvisionEnvironment environment, bool reportOnly = false)
    {
        string webConfig;
        try { webConfig = environment.Read(Path.Combine(app.Folder, "Web.config")); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            console.WriteLine("WARNING: Company configuration unreadable. Ask the company DBA to verify identity; the kit checks it at runtime.");
            return;
        }
        var result = CompanyIdentityCheck.Check(webConfig, product, tenant, environment.Identity);
        ReportIdentity(result, console, reportOnly);
    }
    private static void Acl(string path, IProvisionConsole console)
    {
        foreach (FileSystemAccessRule rule in new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(NTAccount)))
            console.WriteLine($"ACL: {rule.IdentityReference.Value}: {rule.AccessControlType} {rule.FileSystemRights}");
    }
    private static async Task KitStatus(KitSecretsFile file, string path, IisApplication app, IProvisionConsole console, ProvisionEnvironment environment)
    {
        Summary(app, console);
        if (!File.Exists(path))
        {
            console.WriteLine("not provisioned");
            SetupFlow.Show(console, SetupOutcome.KitNotProvisioned);
            return;
        }
        foreach (var key in new[] { "DocAiProvision:State", "DocAiProvision:ConsumerCode", "DocAiProvision:BaseUrl", "DocAi:Enabled" }) console.WriteLine(key + ": " + file.Get(key));
        console.WriteLine("API key present: " + (string.IsNullOrEmpty(file.Get("DocAi:ApiKey")) ? "no" : "yes"));
        var recorded = file.TrustedCertificate;
        if (IsSha1Thumbprint(recorded)) console.WriteLine("Trusted DocAi certificate (added by KitSetup): " + recorded);
        if (file.Get("DocAiProvision:BaseUrl") is { Length: > 0 } storedUrl)
        {
            var url = Codes.BaseUrl(storedUrl);
            var trust = await environment.HttpsTrust(url);
            console.WriteLine(trust.Reachable
                ? $"DocAi HTTPS: trusted by this machine: {(trust.MachineTrusted ? "yes" : "no")} | name matches: {(trust.NameMatches ? "yes" : "no")}"
                : "DocAi HTTPS: cannot connect");
            foreach (var problem in KitHttpsProblems(trust, url)) console.WriteLine(problem);
            if (IsSha1Thumbprint(recorded) && trust.Thumbprint is { } presented && !SameThumbprint(recorded!, presented))
                console.WriteLine($"WARNING: DocAi now presents a different certificate ({presented}). Compare it with ServerSetup's Health check, then run {SetupFlow.Step(SetupRoute.KitTrust).Choice}) Trust the DocAi HTTPS certificate again.");
        }
        Acl(path, console);
        if (file.Get("DocAiProvision:ProductCode") is { } product && file.Get("DocAiProvision:TenantCode") is { } tenant) Identity(app, product, tenant, console, environment, reportOnly: true);
        else console.WriteLine("Company identity unavailable: no ProductCode or TenantCode recorded.");
        SetupFlow.Show(console, StateOutcome(file));
    }
    private static SetupOutcome StateOutcome(KitSecretsFile file) => file.Get("DocAiProvision:State") switch
    {
        "Prepared" => SetupOutcome.KitPreparedStatus,
        "Active" => SetupOutcome.KitActive,
        null when file.Get("DocAiProvision:SetupId") is null && string.IsNullOrEmpty(file.Get("DocAi:ApiKey")) &&
            string.IsNullOrEmpty(file.Get("DocAi:WebhookSecret1")) && string.IsNullOrEmpty(file.Get("DocAi:WebhookSecret2")) => SetupOutcome.KitNotProvisioned,
        _ => SetupOutcome.KitUnknownState
    };
    private static IEnumerable<string> KitHttpsProblems(HttpsTrust trust, string url)
    {
        if (!trust.Reachable)
        {
            yield return CatalogCheck.Unreachable(url).Message;
            yield break;
        }
        if (!trust.MachineTrusted)
            yield return $"The DocAi certificate ({trust.Subject}, issued by {trust.Issuer}) is not trusted by this machine. The kit site runs under its application pool account and will fail even if your own account trusts it. Ask the DocAi administrator for a certificate from a public certificate authority, or import its root certificate into Local Computer > Trusted Root Certification Authorities.";
        if (!trust.NameMatches)
            yield return $"The DocAi certificate does not match the host name in {url}. Use the host name on the certificate in the DocAi URL.";
        if (trust.Expires <= DateTimeOffset.UtcNow)
            yield return $"The DocAi certificate for {url} has expired. Ask the DocAi administrator to renew it.";
        if (trust.NotBefore > DateTimeOffset.UtcNow)
            yield return $"The DocAi certificate for {url} is not yet valid. Ask the DocAi administrator to check it.";
    }
    private static Task<int> Kit(CliArguments args, IisApplication app, IProvisionConsole console, ProvisionEnvironment environment, bool unelevatedStatus)
    {
        var path = Path.Combine(app.Folder, "App_Data", "docai.secrets.config");
        var file = args.Command == "status"
            ? KitSecretsFile.Load(() => ReadOptional(path, environment.Read, unelevatedStatus), reportAccessDenied: unelevatedStatus)
            : KitSecretsFile.Load(path);
        return Kit(args, app, path, file, console, environment);
    }

    internal static async Task<int> Kit(CliArguments args, IisApplication app, string path, KitSecretsFile file, IProvisionConsole console, ProvisionEnvironment environment)
    {
        var state = file.Get("DocAiProvision:State");
        if (args.Command == "status") { await KitStatus(file, path, app, console, environment); return 0; }
        if (args.Command == "trust-certificate")
            return args.Remove ? RemoveKitCertificate(app, path, file, console, environment, args.Yes) :
                await TrustKitCertificate(args, app, path, file, console, environment);
        if (args.Command == "pairing")
        {
            if (state is not ("Prepared" or "Active"))
            {
                SetupFlow.Show(console, StateOutcome(file));
                throw new CliRefusal("Pairing requires Prepared or Active state.");
            }
            var stored = file.Pairing();
            Summary(app, console);
            CliPrompts.Confirm(console, args.Yes);
            PrintPairing(stored, console);
            SetupFlow.Show(console, state == "Prepared" ? SetupOutcome.KitPrepared : SetupOutcome.KitActive);
            return 0;
        }
        string? Stored(string key) => PreparedDefault(file, key);
        if (args.Command == "prepare")
        {
            var product = Codes.Part(Value(args, console, "product", "ProductCode", Stored("ProductCode") ?? (File.Exists(Path.Combine(app.Folder, "bin", "Forwarding.MvcApp.dll")) ? "FWD" : null)), "ProductCode");
            var tenant = Codes.Part(Value(args, console, "tenant", "TenantCode", Stored("TenantCode")), "TenantCode");
            var code = Codes.ConsumerCode(product, tenant);
            var name = Codes.Name(Value(args, console, "name", "Name", Stored("Name") ?? code));
            var (callback, url) = KitPrepareAddresses.Read(args, app, Stored("CallbackUrl"), Stored("BaseUrl"), console);
            foreach (var problem in KitHttpsProblems(await environment.HttpsTrust(url), url)) console.WriteLine("WARNING: " + problem);
            Identity(app, product, tenant, console, environment);
            PairingData pairing;
            try { pairing = file.Prepare(new(product, tenant, name, callback, url), DateTimeOffset.UtcNow); }
            catch (InvalidOperationException) { throw new CliRefusal("Prepare refused: existing credentials or metadata differ. For Prepared state use cancel first; legacy/Active key rotation is not supported yet."); }
            Summary(app, console);
            console.WriteLine($"Consumer: {code}\nName: {name}\nKit site Callback URL: {callback}\nDocAi service URL: {url}");
            CliPrompts.Confirm(console, args.Yes);
            environment.SaveKitSecrets(path, file, app.Account);
            PrintPairing(pairing, console);
            SetupFlow.Show(console, SetupOutcome.KitPrepared);
            return 0;
        }
        if (args.Command == "activate" && state == "Active") { await KitStatus(file, path, app, console, environment); return 0; }
        if (state != "Prepared")
        {
            SetupFlow.Show(console, StateOutcome(file));
            throw new CliRefusal("This app is not Prepared. Run prepare first; Active key rotation is not supported yet.");
        }
        var data = file.Pairing();
        if (args.Command == "cancel")
        {
            console.WriteLine("WARNING: If the DBA already ran registration SQL, DocAi keeps the old key. A new prepare for this code will be refused by SQL until phase-2 rotation or a DocAi admin removes the consumer.");
            Summary(app, console); CliPrompts.Confirm(console, args.Yes);
            file.Cancel(); environment.SaveKitSecrets(path, file, app.Account); console.WriteLine("Prepared setup cancelled.");
            SetupFlow.Show(console, SetupOutcome.KitCancelled);
            return 0;
        }
        var baseUrl = Codes.BaseUrl(file.Get("DocAiProvision:BaseUrl")!);
        // An unreachable probe (for example behind a proxy) is left to the catalog request, which uses the system proxy.
        var trust = await environment.HttpsTrust(baseUrl);
        var problems = trust.Reachable ? KitHttpsProblems(trust, baseUrl).ToArray() : [];
        if (problems.Length > 0)
        {
            var canTrust = !trust.MachineTrusted && trust.NameMatches && trust.SelfSigned &&
                !trust.IsCertificateAuthority && CertificateIsCurrent(trust);
            if (canTrust) console.WriteLine("The self-signed DocAi certificate is not trusted by this machine. The kit site's application pool needs machine-wide trust.");
            else foreach (var problem in problems) console.WriteLine(problem);
            SetupFlow.Show(console, canTrust ? SetupOutcome.KitCertificateTrustNeeded : SetupOutcome.KitUnreachable);
            return 2;
        }
        var verification = await environment.Catalog(baseUrl, file.Get("DocAi:ApiKey")!, data.ConsumerCode);
        console.WriteLine(verification.Message);
        if (!verification.Accepted)
        {
            if (verification.Failure == CatalogFailure.KeyRefused) SetupFlow.Show(console, SetupOutcome.KitAwaitingRegistration);
            if (verification.Failure == CatalogFailure.Unreachable) SetupFlow.Show(console, SetupOutcome.KitUnreachable);
            return verification.ExitCode;
        }
        Identity(app, data.ProductCode, data.TenantCode, console, environment);
        Summary(app, console); console.WriteLine($"Consumer: {data.ConsumerCode}\nName: {data.Name}\nCallback URL: {data.CallbackUrl}\nDocAi URL: {baseUrl}");
        CliPrompts.Confirm(console, args.Yes);
        file.Activate(data.ConsumerCode); environment.SaveKitSecrets(path, file, app.Account);
        if (app.Pool.Length > 0)
        {
            if (!Recycle(app.Pool, console, pool => { _ = IisDiscovery.Run("recycle", "apppool", "/apppool.name:" + pool); }))
            {
                SetupFlow.Show(console, SetupOutcome.KitRecycleNeeded);
                return 2;
            }
        }
        // Without a known pool (--path) the operator restarts the application by hand.
        SetupFlow.Show(console, app.Pool.Length > 0 ? SetupOutcome.KitActivationComplete : SetupOutcome.KitRecycleNeeded);
        return 0;
    }

    private static bool CertificateIsCurrent(HttpsTrust trust)
    {
        var now = DateTimeOffset.UtcNow;
        return trust.Expires > now && !(trust.NotBefore > now);
    }

    private static bool IsSha1Thumbprint(string? value) => value is { Length: 40 } && value.All(char.IsAsciiHexDigit);
    private static bool SameThumbprint(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);

    private static string? RecordedThumbprint(KitSecretsFile file)
    {
        var thumbprint = file.TrustedCertificate;
        if (string.IsNullOrEmpty(thumbprint)) return null;
        if (!IsSha1Thumbprint(thumbprint)) throw new CliRefusal("The recorded DocAi certificate thumbprint is invalid. Check the kit settings before retrying.");
        return thumbprint;
    }

    private static async Task<int> TrustKitCertificate(CliArguments args, IisApplication app, string path, KitSecretsFile file,
        IProvisionConsole console, ProvisionEnvironment environment)
    {
        if (file.Get("DocAiProvision:BaseUrl") is not { Length: > 0 } storedUrl)
            throw new CliRefusal("Run 2) Prepare first; it records the DocAi service URL.");
        var url = Codes.BaseUrl(storedUrl);
        var trust = await environment.HttpsTrust(url);
        if (!trust.Reachable)
        {
            console.WriteLine($"Cannot connect to {url}. Check that the DocAi service is running and reachable from this server.");
            return 2;
        }
        if (trust.MachineTrusted && trust.NameMatches)
        {
            console.WriteLine("The DocAi certificate is already trusted by this machine. Nothing changed.");
            return 0;
        }
        if (!trust.NameMatches)
            throw new CliRefusal($"The DocAi certificate does not match the host name in {url}. Trusting it will not fix this. Use the host name on the certificate in the DocAi URL.");
        if (!CertificateIsCurrent(trust))
            throw new CliRefusal("The DocAi certificate is expired (or not yet valid). Ask the DocAi administrator to renew it.");
        if (!trust.SelfSigned)
            throw new CliRefusal($"The DocAi certificate is issued by {trust.Issuer}. KitSetup only trusts self-signed DocAi certificates. Ask your administrator for that authority's root certificate and import it into Local Computer > Trusted Root Certification Authorities.");
        if (trust.IsCertificateAuthority)
            throw new CliRefusal("This certificate can issue other certificates. Refusing to trust it for the whole machine.");
        if (trust.RawData is not { Length: > 0 } rawData || trust.Thumbprint is not { } thumbprint || !IsSha1Thumbprint(thumbprint))
            throw new CliEnvironment("Could not read the DocAi certificate. Nothing changed.");

        var previous = RecordedThumbprint(file);
        console.WriteLine($"Subject: {trust.Subject}\nIssuer: {trust.Issuer}\nNames: {string.Join(", ", trust.Names)}\nExpires: {trust.Expires:O}");
        console.WriteLine($"Thumbprint (SHA-1): {thumbprint}\nSHA-256: {trust.Sha256}");
        console.WriteLine("Compare this thumbprint with the HTTPS certificate line in ServerSetup > 4) Health check on the DocAi server. Trust it only if they match exactly.");
        console.WriteLine("WARNING: Every program on this machine will trust this certificate.");
        var expected = args.Get("thumbprint");
        if (expected is not null && !SameThumbprint(expected.Replace(" ", "").Replace(":", ""), thumbprint))
            throw new CliRefusal("The DocAi certificate thumbprint differs from --thumbprint. Nothing changed.");
        var confirmedByThumbprint = expected is not null && args.Yes;
        if (!confirmedByThumbprint && !AgreeToCertificateChange(console, "Trust this certificate on this machine?"))
        {
            console.WriteLine("Nothing changed.");
            return 3;
        }

        ChangeKitCertificate(() =>
        {
            var existed = environment.RootContains(thumbprint);
            environment.TrustRoot(rawData, ProvisionEnvironment.KitRootFriendlyName);
            file.SetTrustedCertificate(thumbprint);
            try { environment.SaveKitCertificate(path, file, app.Account); }
            catch
            {
                // A save can report an ACL error after replacing the file. Keep a root that was already recorded.
                if (!existed) RollBackUnrecordedCertificate(path, thumbprint, console, environment);
                throw;
            }
        });
        if (previous is not null && !SameThumbprint(previous, thumbprint) &&
            (confirmedByThumbprint || AgreeToCertificateChange(console, $"Remove the previously trusted DocAi certificate {previous}?")))
        {
            try { ChangeKitCertificate(() => RemoveRecordedRoot(previous, environment)); }
            catch (CliRefusal error) { console.WriteLine("WARNING: " + error.Message); }
        }

        var verified = await environment.HttpsTrust(url);
        if (!verified.MachineTrusted)
        {
            console.WriteLine($"PROBLEM: still not trusted ({verified.Problem}).");
            return 2;
        }
        console.WriteLine("DONE The DocAi certificate is now trusted by this machine.");
        console.WriteLine("No application pool recycle is needed. The kit's AI Usage page refreshes within a minute.");
        SetupFlow.Show(console, SetupOutcome.KitCertificateTrusted, file.Get("DocAiProvision:State") == "Prepared" ? SetupRoute.KitActivate : SetupRoute.KitStatus);
        return 0;
    }

    private static int RemoveKitCertificate(IisApplication app, string path, KitSecretsFile file, IProvisionConsole console,
        ProvisionEnvironment environment, bool yes)
    {
        if (RecordedThumbprint(file) is not { } thumbprint)
        {
            console.WriteLine("Nothing to remove: KitSetup has not trusted a DocAi certificate on this machine.");
            return 0;
        }
        console.WriteLine("Thumbprint (SHA-1): " + thumbprint);
        if (!yes && !AgreeToCertificateChange(console, "Remove this certificate from Local Computer > Trusted Root Certification Authorities?"))
        {
            console.WriteLine("Nothing changed.");
            return 3;
        }
        ChangeKitCertificate(() =>
        {
            RemoveRecordedRoot(thumbprint, environment);
            file.SetTrustedCertificate(null);
            environment.SaveKitCertificate(path, file, app.Account);
        });
        console.WriteLine("DONE removed.");
        console.WriteLine("WARNING: Kit calls to DocAi will fail again unless the certificate is trusted another way.");
        return 0;
    }

    private static bool AgreeToCertificateChange(IProvisionConsole console, string question)
    {
        try { return ServerSetupRunner.Agree(console, question); }
        catch (CliCancelled) { return false; }
    }

    private static void RemoveRecordedRoot(string thumbprint, ProvisionEnvironment environment)
    {
        if (environment.RootContains(thumbprint)) environment.RemoveRoot(thumbprint);
    }

    private static void ChangeKitCertificate(Action change)
    {
        // Store changes and rollback must not overlap another KitSetup certificate update.
        using var gate = new Mutex(false, @"Global\ISTDocAi.KitSetup.HttpsTrust");
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(10)))
                throw new CliEnvironment("Another KitSetup certificate update is running. Wait for it to finish and retry.");
        }
        catch (AbandonedMutexException) { }
        try { change(); }
        finally { gate.ReleaseMutex(); }
    }

    private static void RollBackUnrecordedCertificate(string path, string thumbprint, IProvisionConsole console, ProvisionEnvironment environment)
    {
        try
        {
            var saved = KitSecretsFile.Parse(environment.Read(path)).TrustedCertificate;
            if (!SameThumbprint(saved ?? "", thumbprint)) environment.RemoveRoot(thumbprint);
        }
        catch
        {
            console.WriteLine($"WARNING: Could not confirm rollback of certificate {thumbprint}. Check the recorded thumbprint and Local Computer > Trusted Root Certification Authorities before retrying.");
        }
    }

    public static bool Recycle(string pool, IProvisionConsole console, Action<string> recycle)
    {
        try { recycle(pool); return true; }
        catch (CliEnvironment)
        {
            console.WriteLine($"DocAi is activated in the settings file, but the application pool '{pool}' could not be recycled. The kit keeps the old settings until the pool is recycled.");
            return false;
        }
    }
    private static int Server(CliArguments args, IisApplication app, IProvisionConsole console, ProvisionEnvironment environment, bool unelevatedStatus)
    {
        var primary = Path.Combine(app.Folder, "appsettings.json");
        var production = Path.Combine(app.Folder, "appsettings.Production.json");
        Func<string, string> read = args.Command == "status" ? environment.Read : File.ReadAllText;
        var primaryJson = read(primary);
        var productionJson = ReadOptional(production, read, unelevatedStatus);
        var config = ServerConfiguration.Resolve(primaryJson, productionJson);
        console.WriteLine("Configuration read: " + primary);
        if (unelevatedStatus ? productionJson is not null : File.Exists(production)) console.WriteLine("Configuration read: " + production);
        console.WriteLine("Provider: " + config.Provider); console.WriteLine("Protected file: " + config.Path);
        console.WriteLine("Webhooks:Enabled: " + config.WebhooksEnabled);
        if (!config.WebhooksEnabled) console.WriteLine("WARNING: Callbacks will not be sent until Webhooks:Enabled is true and DocAi is restarted.");
        if (args.Command == "status")
        {
            var protectedBytes = unelevatedStatus ? ReadOptional(config.Path, environment.ReadBytes, probeAccess: true) : null;
            var exists = unelevatedStatus ? protectedBytes is not null : File.Exists(config.Path);
            console.WriteLine("Protected file exists: " + (exists ? "yes" : "no"));
            if (exists)
            {
                using var json = JsonDocument.Parse(protectedBytes ?? environment.ReadBytes(config.Path));
                foreach (var entry in json.RootElement.EnumerateObject()) console.WriteLine("Secret name: " + SecretEntryName(entry.Name));
                Acl(config.Path, console);
            }
            SetupFlow.Show(console, SetupOutcome.ServerStatusShown);
            return 0;
        }
        PairingData? pairing = null;
        for (int attempt = 0; attempt < 3 && pairing is null; attempt++)
        {
            console.Write("Paste pairing code (hidden; Escape cancels): ");
            try { pairing = DecodePastedPairing(CliPrompts.Hidden(console)); }
            catch (ArgumentException error) { console.WriteLine(error.Message + " Copy the complete pairing code and try again."); }
        }
        if (pairing is null) throw new CliRefusal("Pairing code refused after three attempts. Copy the complete code and retry.");
        Summary(app, console); console.WriteLine($"Consumer: {pairing.ConsumerCode}\nName: {pairing.Name}\nCallback URL: {pairing.CallbackUrl}\nSecret name: {pairing.WebhookSecretName}");
        if (!int.TryParse(Value(args, console, "pages", "Initial pages (1..1000000)"), out var pages) || pages is < 1 or > 1000000) throw new CliRefusal("Initial pages must be 1..1000000. Run again with a valid count.");
        var operatorName = Codes.Text(Value(args, console, "operator", "Operator", WindowsIdentity.GetCurrent().Name), "OperatorIdentity", 200);
        var note = Codes.Text(Value(args, console, "note", "Note", "Initial allowance at registration"), "Note", 400);
        var sql = RegisterConsumerSql.Generate(pairing, pages, operatorName, note);
        var output = Path.Combine(args.Get("out") ?? Path.Combine(AppContext.BaseDirectory, "out"), RegisterConsumerSql.FileName(pairing));
        // Preflight a conflicting script before installing a secret; writer also checks races.
        if (File.Exists(output) && !SqlOutputWriter.Identical(File.ReadAllBytes(output), sql)) throw new CliRefusal("Existing SQL file differs. Move the old file away deliberately, then retry.");
        console.WriteLine($"Initial pages: {pages}\nOperator: {operatorName}\nNote: {note}\nSQL output: {Path.GetFullPath(output)}");
        CliPrompts.Confirm(console, args.Yes);
        var installed = ProtectedSecretsFile.Install(config.Path, pairing.WebhookSecretName, pairing.WebhookSecret, app.Account);
        console.WriteLine(installed == SecretInstallResult.Installed ? "installed" : "already installed");
        console.WriteLine(SqlOutputWriter.Write(output, sql) ? "SQL written: " + output : "Identical SQL kept: " + output);
        var merged = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(File.Exists(production) ? production : primary));
        var connection = merged?["ConnectionStrings"]?["DefaultConnection"]?.GetValue<string>();
        if (connection is null && File.Exists(production)) connection = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(primary))?["ConnectionStrings"]?["DefaultConnection"]?.GetValue<string>();
        try
        {
            if (connection is not null && ConsumerRegistration.RunNow(connection, sql, environment, console))
            {
                SetupFlow.Show(console, SetupOutcome.ServerRegistered);
                return 0;
            }
        }
        // The secret and the SQL file already exist here: only running the SQL is left.
        catch (CliCancelled) { SetupFlow.Show(console, SetupOutcome.ServerRegistrationPending); throw; }
        SetupFlow.Show(console, SetupOutcome.ServerRegistrationPending);
        console.WriteLine("Give this SQL file to the DocAi DBA. It contains no secrets, only the key hash. The database is ready when the service logs database.migration_completed.");
        return 0;
    }
}


