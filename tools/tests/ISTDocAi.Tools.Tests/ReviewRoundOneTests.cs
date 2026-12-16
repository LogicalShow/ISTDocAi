using NUnit.Framework;
using Assert = ISTDocAi.Tools.Tests.PortAssert;
using ISTDocAi.Provisioning;
using ISTDocAi.Application.Common.Interfaces.DocAi.Persistence;
using ISTDocAi.Infrastructure.Services.DocAi.Intake;
using ISTDocAi.Infrastructure.Services.DocAi.Secrets;
using ISTDocAi.Infrastructure.Configuration.DocAi;
using ISTDocAi.Domain.Dtos.DocAi;
using Microsoft.Data.SqlClient;
using System.Text;

namespace ISTDocAi.Tools.Tests.Provisioning;

public sealed class ReviewRoundOneTests : ISTDocAi.Tools.Tests.GuardedToolTests
{
    [Test]
    public void Prepared_rerun_defaults_match_stored_values_and_mismatch_is_refused()
    {
        var file = KitSecretsFile.Parse("<appSettings/>");
        var pairing = file.Prepare(TestData.Request, TestData.Created);
        foreach (var key in new[] { "ProductCode", "TenantCode", "Name", "CallbackUrl", "BaseUrl" })
            Assert.Equal(file.Get("DocAiProvision:" + key), ProvisionRunner.PreparedDefault(file, key));
        Assert.Equal(PairingCode.Encode(pairing), PairingCode.Encode(file.Prepare(TestData.Request, TestData.Created)));
        Assert.Throws<InvalidOperationException>(() => file.Prepare(TestData.Request with { Name = "Different" }, TestData.Created));
        file.Activate(pairing.ConsumerCode);
        Assert.Null(ProvisionRunner.PreparedDefault(file, "Name"));
    }

    [Test]
    public void Pairing_reprints_identical_code_in_Prepared_and_Active_with_same_warning()
    {
        var file = KitSecretsFile.Parse("<appSettings/>");
        file.Prepare(TestData.Request, TestData.Created);
        var first = new StageBCliTests.FakeConsole("");
        ProvisionRunner.PrintPairing(file.Pairing(), first);
        file.Activate("FWD-UNF");
        var second = new StageBCliTests.FakeConsole("");
        ProvisionRunner.PrintPairing(file.Pairing(), second);
        Assert.Equal(first.Output.ToString(), second.Output.ToString());
        Assert.Contains("WARNING: SECRET PAIRING CODE", first.Output.ToString());
    }

    [Test]
    public void Pasted_pairing_trims_surrounding_whitespace()
    {
        var data = TestData.Pairing();
        Assert.Equal(PairingCode.Encode(data), PairingCode.Encode(ProvisionRunner.DecodePastedPairing(" \t" + PairingCode.Encode(data) + " \r\n")));
    }

    [TestCase(null)]
    [TestCase("FWD-OTHER")]
    public void Status_reports_identity_problem_without_refusing(string? code)
    {
        var decision = CompanyIdentityCheck.Decide(new("company", "Company", code), "FWD", "UNF");
        var console = new StageBCliTests.FakeConsole("");
        ProvisionRunner.ReportIdentity(decision, console, reportOnly: true);
        Assert.StartsWith("PROBLEM: ", console.Output.ToString());
        Assert.Throws<CliRefusal>(() => ProvisionRunner.ReportIdentity(decision, console, reportOnly: false));
    }

    [Test]
    public void Pairing_accepts_selection_and_yes_but_rejects_extra_options()
    {
        Assert.True(CliArguments.Parse(["pairing", "--site", "Kit/", "--yes"], true).Yes);
        Assert.Equal("C:\\Kit", CliArguments.Parse(["pairing", "--path", "C:\\Kit", "--pool-account", "account"], true).Get("path"));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["pairing", "--pages", "1"], true));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["pairing"], false));
        Assert.Contains("pairing", ProvisionHelp.Kit);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Console_waits_only_when_it_owns_the_console(bool alone)
    {
        var console = new StageBCliTests.FakeConsole("") { Line = "" };
        ConsoleLifetime.Pause(alone, console);
        Assert.Equal(alone, console.Output.ToString().Contains("Press Enter to close", StringComparison.Ordinal));
    }

    [Test]
    public void Only_library_authored_validation_errors_are_operator_errors()
    {
        Exception caught;
        try { Codes.Part("bad", "TenantCode"); throw new Exception(); }
        catch (ArgumentException error) { caught = error; }
        Assert.True(ProvisionRunner.IsOperatorError(caught));
        Assert.Equal("Invalid TenantCode.", caught.Message);
        Assert.False(ProvisionRunner.IsOperatorError(new ArgumentException("SECRET")));
        Assert.False(ProvisionRunner.IsOperatorError(new InvalidOperationException("SECRET")));
        try { KitSecretsFile.Parse("<wrong/>"); }
        catch (InvalidOperationException error) { Assert.True(ProvisionRunner.IsOperatorError(error)); return; }
        Assert.Fail("Expected library refusal");
    }

    [TestCase("Server=example;User ID=sqluser;Password=sample", false, "sqluser", "sample")]
    [TestCase("Server=example;Integrated Security=true", true, "", "")]
    public void Company_check_preserves_stored_authentication(string input, bool integrated, string user, string password)
    {
        var actual = new SqlConnectionStringBuilder(CompanyIdentityCheck.AdjustConnectionString(input));
        Assert.Equal(integrated, actual.IntegratedSecurity);
        Assert.Equal(user, actual.UserID); Assert.Equal(password, actual.Password);
        Assert.Equal(10, actual.ConnectTimeout);
    }

    [Test]
    public void Discovery_delays_unknown_and_missing_pool_failures_until_selection()
    {
        var apps = IisDiscovery.Parse("<appcmd><APP APP.NAME='Good/' APPPOOL.NAME='Good'/><APP APP.NAME='Bad/' APPPOOL.NAME='Bad'/><APP APP.NAME='Missing/' APPPOOL.NAME='Missing'/></appcmd>",
            "<appcmd/>", "<appcmd><APPPOOL APPPOOL.NAME='Good'/><APPPOOL APPPOOL.NAME='Bad'><processModel identityType='unknown'/></APPPOOL></appcmd>", "<appcmd/>");
        Assert.Equal("IIS AppPool\\Good", IisDiscovery.RequireAccount(apps[0]).Account);
        foreach (var app in apps.Skip(1)) Assert.Contains("Use --path and --pool-account", Assert.Throws<CliRefusal>(() => IisDiscovery.RequireAccount(app)).Message);
    }

    [Test]
    public void Discovery_duplicate_names_keep_first()
    {
        var app = IisDiscovery.Parse("<appcmd><APP APP.NAME='Site/' APPPOOL.NAME='Pool'/><APP APP.NAME='Site/' APPPOOL.NAME='Other'/></appcmd>",
            "<appcmd><VDIR VDIR.NAME='Site/' physicalPath='first'/><VDIR VDIR.NAME='Site/' physicalPath='second'/></appcmd>",
            "<appcmd><APPPOOL APPPOOL.NAME='Pool'/><APPPOOL APPPOOL.NAME='Pool'><processModel identityType='unknown'/></APPPOOL></appcmd>",
            "<appcmd><SITE SITE.NAME='Site' bindings='https/*:443:first.example'/><SITE SITE.NAME='Site' bindings='https/*:443:second.example'/></appcmd>").Single();
        Assert.Equal("first", app.Folder); Assert.Equal("IIS AppPool\\Pool", IisDiscovery.RequireAccount(app).Account);
        Assert.Contains("first.example", app.Callback);
    }

    [TestCase("")]
    [TestCase(" ")]
    public void Candidate_empty_folder_never_reads_current_directory(string folder) =>
        Assert.False(IisDiscovery.Candidate(folder, true, _ => throw new Exception(), _ => throw new Exception(), _ => throw new Exception()));

    [TestCase(true)]
    [TestCase(false)]
    public void Candidate_missing_folder_is_skipped(bool kit) =>
        Assert.False(IisDiscovery.Candidate("missing", kit, _ => false, _ => throw new Exception(), _ => throw new Exception()));

    [TestCase("ISTDocAi.UI.Server.dll", true)]
    [TestCase("DocAi.Api.dll", false)]
    [TestCase(null, false)]
    public void Service_candidate_requires_current_assembly(string? fileName, bool expected) =>
        Assert.Equal(expected, IisDiscovery.Candidate("folder", false, _ => true,
            path => fileName is not null && path == Path.Combine("folder", fileName), _ => throw new Exception()));

    [Test]
    public void Service_candidate_skips_inaccessible_paths()
    {
        Assert.False(IisDiscovery.Candidate("folder", false, _ => throw new UnauthorizedAccessException(), _ => throw new Exception(), _ => throw new Exception()));
        Assert.False(IisDiscovery.Candidate("folder", false, _ => true, _ => throw new UnauthorizedAccessException(), _ => throw new Exception()));
    }

    [Test]
    public void Service_discovery_assembly_matches_project()
    {
        var directory = Path.Combine(RepositoryPaths.ISTDocAiRoot, "ISTDocAi.UI", "ISTDocAi.UI.Server");
        var project = Directory.GetFiles(directory, "*.csproj").Single();
        var root = IisDiscovery.Xml(File.ReadAllText(project)).Root!;
        var assemblyName = (string?)root.Descendants(root.Name.Namespace + "AssemblyName").SingleOrDefault()
            ?? Path.GetFileNameWithoutExtension(project);
        Assert.Equal(assemblyName + ".dll", IisDiscovery.ServiceAssemblyFileName);
    }

    [Test]
    public void Candidate_unreadable_and_invalid_config_are_skipped()
    {
        Assert.False(IisDiscovery.Candidate("folder", true, _ => true, _ => true, _ => throw new UnauthorizedAccessException()));
        Assert.False(IisDiscovery.Candidate("folder", true, _ => true, _ => true, _ => "<invalid"));
    }

    [Test]
    public void Recycle_failure_reports_saved_activation_and_manual_recovery()
    {
        var console = new StageBCliTests.FakeConsole("");
        Assert.False(ProvisionRunner.Recycle("Pool", console, _ => throw new CliEnvironment("SECRET")));
        Assert.Contains("DocAi is activated in the settings file", console.Output.ToString());
        Assert.Contains("'Pool' could not be recycled", console.Output.ToString());
        Assert.DoesNotContain("SECRET", console.Output.ToString());
    }

    [TestCase("bad\nname", "<invalid entry>")]
    [TestCase("", "<invalid entry>")]
    [TestCase("valid-name", "valid-name")]
    public void Status_invalid_secret_names_are_reported_without_aborting(string input, string expected) => Assert.Equal(expected, ProvisionRunner.SecretEntryName(input));
}

public sealed class KitPrepareAddressTests
{
    private static readonly IisApplication RootApp = new("Kit/", @"C:\Kit", "KitPool", "kit-pool", null);

    [TestCase("kit.example.com", "https://kit.example.com/api/DocAi/Webhook")]
    [TestCase("kit.example.com:8443", "https://kit.example.com:8443/api/DocAi/Webhook")]
    [TestCase("https://kit.example.com", "https://kit.example.com/api/DocAi/Webhook")]
    [TestCase("https://kit.example.com/", "https://kit.example.com/api/DocAi/Webhook")]
    [TestCase("  \"https://kit.example.com/Home/Index#/x\"  ", "https://kit.example.com/api/DocAi/Webhook")]
    [TestCase("https://kit.example.com/Account/Login?ReturnUrl=%2F#top", "https://kit.example.com/api/DocAi/Webhook")]
    [TestCase("HTTPS://Kit.Example.com:443/api/docai/webhook", "HTTPS://Kit.Example.com:443/api/docai/webhook")]
    [TestCase("https://kit.example.com/api/DocAi/Webhook/?ignored=1#top", "https://kit.example.com/api/DocAi/Webhook")]
    public void Kit_accepts_a_host_browser_address_or_full_callback(string address, string callback)
    {
        var console = new InputConsole(address);
        var urls = KitPrepareAddresses.Read(Args(false, "--docai-url", "docai.example.com"), RootApp, null, null, console);

        Assert.Equal((callback, "https://docai.example.com/"), urls);
        Assert.Contains("Kit site address (for example https://kit.example.com)", console.Output.ToString());
    }

    [TestCase("https://host/KitApp")]
    [TestCase("https://host/Account/Login?ReturnUrl=%2FKitApp")]
    [TestCase("https://host/Home/Index#/x")]
    public void Iis_sub_application_path_is_used_instead_of_the_pasted_page_path(string address)
    {
        var app = RootApp with { Name = "Kit/KitApp" };
        var urls = KitPrepareAddresses.Read(Args(false, "--docai-url", "docai.example.com"), app, null, null, new InputConsole(address));

        Assert.Equal("https://host/KitApp/api/DocAi/Webhook", urls.CallbackUrl);
    }

    [Test]
    public void Iis_default_is_shown_without_the_webhook_suffix()
    {
        var app = RootApp with { Name = "Kit/KitApp", Callback = "https://kit.example.com:8443/KitApp/api/DocAi/Webhook" };
        var console = new InputConsole("");

        var urls = KitPrepareAddresses.Read(Args(false, "--docai-url", "docai.example.com"), app, null, null, console);

        Assert.Equal(app.Callback, urls.CallbackUrl);
        Assert.Contains("[https://kit.example.com:8443/KitApp]", console.Output.ToString());
        Assert.DoesNotContain("Webhook", console.Output.ToString());
    }

    [TestCase("", "")]
    [TestCase("no", "")]
    [TestCase("yes", "/KitApp")]
    public void A_manual_kit_path_is_kept_only_with_confirmation(string answer, string path)
    {
        var console = new InputConsole("https://kit.example.com/KitApp?ignored=yes#x", answer);

        var urls = KitPrepareAddresses.Read(Args(true, "--docai-url", "docai.example.com"), RootApp, null, null, console);

        Assert.Equal("https://kit.example.com" + path + "/api/DocAi/Webhook", urls.CallbackUrl);
        Assert.Contains("Is the path /KitApp part of the kit site address? yes/no [no]", console.Output.ToString());
        Assert.DoesNotContain("ignored", console.Output.ToString());
    }

    [TestCase("docai.example.com", null, "https://docai.example.com/")]
    [TestCase("docai.example.com:8443", null, "https://docai.example.com:8443/")]
    [TestCase("  \"https://docai.example.com/Home/Index#/x\"  ", "", "https://docai.example.com/")]
    [TestCase("https://docai.example.com/Account/Login?ReturnUrl=%2F", "no", "https://docai.example.com/")]
    [TestCase("https://docai.example.com/Service?ignored=true#top", "yes", "https://docai.example.com/Service/")]
    public void DocAi_address_accepts_hosts_and_asks_about_remaining_paths(string input, string? answer, string expected)
    {
        var console = answer is null ? new InputConsole(input) : new InputConsole(input, answer);

        var urls = KitPrepareAddresses.Read(Args(false, "--callback-url", "kit.example.com"), RootApp, null, null, console);

        Assert.Equal(expected, urls.DocAiUrl);
        Assert.Equal(answer is not null, console.Output.ToString().Contains("part of the DocAi service address?", StringComparison.Ordinal));
        Assert.DoesNotContain("ReturnUrl", console.Output.ToString());
        Assert.DoesNotContain("ignored", console.Output.ToString());
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Yes_or_explicit_options_keep_paths_without_asking(bool yes)
    {
        const string kit = "kit.example.com/KitApp";
        const string docAi = "https://docai.example.com/Service/";
        var args = yes ? Args(true, "--yes") : Args(true, "--callback-url", kit, "--docai-url", docAi);
        var console = yes ? new InputConsole(kit, docAi) : new InputConsole();

        var urls = KitPrepareAddresses.Read(args, RootApp, null, null, console);

        Assert.Equal(("https://kit.example.com/KitApp/api/DocAi/Webhook", docAi), urls);
        Assert.DoesNotContain("part of the", console.Output.ToString());
    }

    [TestCase("http://kit.example.com")]
    [TestCase("ftp://kit.example.com")]
    [TestCase("mailto:operator@kit.example.com")]
    [TestCase("https://name:secret@kit.example.com")]
    [TestCase("https://@kit.example.com")]
    [TestCase(@"https://kit.example.com\KitApp")]
    public void Kit_refuses_other_schemes_credentials_and_backslashes(string address)
    {
        var failure = Assert.Throws<ArgumentException>(() => KitPrepareAddresses.Read(
            Args(false, "--callback-url", address, "--docai-url", "docai.example.com"), RootApp, null, null, new InputConsole()));

        Assert.Contains("HTTPS", failure.Message);
        Assert.DoesNotContain("secret", failure.Message);
    }

    [TestCase("http://docai.example.com")]
    [TestCase("https://user:secret@docai.example.com/Service")]
    [TestCase(@"docai.example.com\Service")]
    public void DocAi_refuses_other_schemes_credentials_and_backslashes(string address)
    {
        var failure = Assert.Throws<ArgumentException>(() => KitPrepareAddresses.Read(
            Args(false, "--callback-url", "kit.example.com", "--docai-url", address), RootApp, null, null, new InputConsole()));

        Assert.Contains("HTTPS", failure.Message);
        Assert.DoesNotContain("secret", failure.Message);
    }

    [TestCase("kit.example.com", "https://KIT.example.com:443")]
    [TestCase("kit.example.com", "https://kit.example.com./")]
    [TestCase("https://kit.example.com/KitApp/api/DocAi/Webhook", "https://kit.example.com/kitapp/")]
    public void A_docai_url_equal_to_the_kit_site_is_refused(string kit, string address)
    {
        var failure = Assert.Throws<CliRefusal>(() => KitPrepareAddresses.Read(
            Args(false, "--callback-url", kit, "--docai-url", address), RootApp, null, null, new InputConsole()));

        Assert.Contains("same host and port as the kit site", failure.Message);
    }

    [TestCase("no", true)]
    [TestCase("yes", false)]
    public void A_pasted_docai_path_on_the_kit_host_is_accepted_only_when_confirmed(string answer, bool refused)
    {
        (string CallbackUrl, string DocAiUrl) Read() => KitPrepareAddresses.Read(Args(false, "--callback-url", "kit.example.com"), RootApp, null, null,
            new InputConsole("https://kit.example.com/Service", answer));

        if (refused) Assert.Throws<CliRefusal>(() => Read());
        else Assert.Equal("https://kit.example.com/Service/", Read().DocAiUrl);
    }

    [Test]
    public void Two_applications_on_one_address_are_allowed()
    {
        var urls = KitPrepareAddresses.Read(Args(false, "--callback-url", "https://host/KitApp/api/DocAi/Webhook", "--docai-url", "https://host/DocAi"),
            RootApp, null, null, new InputConsole());

        Assert.Equal(("https://host/KitApp/api/DocAi/Webhook", "https://host/DocAi/"), urls);
    }

    [Test]
    public void Different_ports_on_the_same_host_are_allowed()
    {
        var urls = KitPrepareAddresses.Read(Args(false, "--callback-url", "kit.example.com", "--docai-url", "kit.example.com:8443"), RootApp, null, null, new InputConsole());

        Assert.Equal("https://kit.example.com:8443/", urls.DocAiUrl);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Prepared_defaults_and_legacy_full_urls_keep_pairing_unchanged(bool explicitOptions)
    {
        const string callback = "HTTPS://Kit.Example.com:443/Legacy/api/docai/webhook";
        const string rawDocAi = "https://DocAi.Example.com:443/Service";
        var request = TestData.Request with { CallbackUrl = Codes.CallbackUrl(callback), BaseUrl = Codes.BaseUrl(rawDocAi) };
        var file = KitSecretsFile.Parse("<appSettings />");
        var original = file.Prepare(request, TestData.Created);
        var args = explicitOptions ? Args(false, "--callback-url", callback, "--docai-url", rawDocAi) : Args(false);
        var console = explicitOptions ? new InputConsole() : new InputConsole("", "");

        var urls = KitPrepareAddresses.Read(args, RootApp with { Name = "Kit/CurrentApp" },
            file.Get("DocAiProvision:CallbackUrl"), file.Get("DocAiProvision:BaseUrl"), console);
        var rerun = file.Prepare(request with { CallbackUrl = urls.CallbackUrl, BaseUrl = urls.DocAiUrl }, TestData.Created.AddDays(1));

        Assert.Equal((request.CallbackUrl, request.BaseUrl), urls);
        Assert.Equal(PairingCode.Encode(original), PairingCode.Encode(rerun));
        if (!explicitOptions)
        {
            Assert.Contains("[HTTPS://Kit.Example.com:443/Legacy]", console.Output.ToString());
            Assert.DoesNotContain("webhook", console.Output.ToString());
        }
    }

    private static CliArguments Args(bool manual, params string[] options) => CliArguments.Parse(
        manual ? ["prepare", "--path", @"C:\Kit", "--pool-account", "kit-pool", .. options] : ["prepare", .. options], true);

    private sealed class InputConsole(params string[] lines) : IProvisionConsole
    {
        private readonly Queue<string> inputs = new(lines);
        public StringBuilder Output { get; } = new();
        public string ReadLine() => inputs.Dequeue();
        public ConsoleKeyInfo ReadKey() => throw new NotSupportedException();
        public void Write(string text) => Output.Append(text);
        public void WriteLine(string text) => Output.AppendLine(text);
        public void ReplaceInput(int echoedLength, string replacement)
        {
            Output.Length -= echoedLength;
            Output.Append(replacement);
        }
    }
}
