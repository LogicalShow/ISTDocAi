using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using ISTDocAi.Provisioning;
using ISTDocAi.Tools.Tests.Provisioning;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
public sealed class KitTrustTests
{
    private const string Url = "https://docai.example/";
    private const string Path = @"C:\kit\App_Data\docai.secrets.config";
    private const string TrustKey = "DocAiProvision:TrustedCertificate";
    private const string OldThumbprint = "0123456789ABCDEF0123456789ABCDEF01234567";
    private const string OtherThumbprint = "ABCDEF0123456789ABCDEF0123456789ABCDEF01";
    private const string TrustPrompt = "Trust this certificate on this machine? yes/no [no]";
    private const string ReplacePrompt = "Remove the previously trusted DocAi certificate " + OldThumbprint + "? yes/no [no]";
    private const string RemovePrompt = "Remove this certificate from Local Computer > Trusted Root Certification Authorities? yes/no [no]";
    private const string ApiKey = "fake-api-key-marker";
    private const string WebhookKey1 = "fake-webhook-key-one-marker";
    private const string WebhookKey2 = "fake-webhook-key-two-marker";
    private static readonly IisApplication App = new("Test", @"C:\kit", "", @"IIS AppPool\Test", null);
    private static readonly HttpsTrust Presented = CreatePresentedCertificate();
    private static string Thumbprint => Presented.Thumbprint!;

    [Test]
    public void Trust_command_accepts_confirmation_and_existing_application_selectors()
    {
        var add = CliArguments.Parse(["trust-certificate", "--site", "Kit/", "--thumbprint", Thumbprint, "--yes"], true);
        Assert.That(add.Get("site"), Is.EqualTo("Kit/"));
        Assert.That(add.Get("thumbprint"), Is.EqualTo(Thumbprint));
        Assert.That(add.Yes, Is.True);
        Assert.That(add.Remove, Is.False);
        var remove = CliArguments.Parse(["trust-certificate", "--path", App.Folder, "--pool-account", App.Account, "--remove"], true);
        Assert.That(remove.Get("path"), Is.EqualTo(App.Folder));
        Assert.That(remove.Get("pool-account"), Is.EqualTo(App.Account));
        Assert.That(remove.Remove, Is.True);
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["trust-certificate"], false));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["activate", "--thumbprint", Thumbprint], true));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["status", "--remove"], true));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["trust-certificate", "--thumbprint"], true));
        Assert.Throws<CliRefusal>(() => CliArguments.Parse(["trust-certificate", "--remove", "--remove"], true));
    }

    [TestCase("mismatch", "The DocAi certificate does not match the host name in " + Url + ". Trusting it will not fix this. Use the host name on the certificate in the DocAi URL.")]
    [TestCase("expired", "The DocAi certificate is expired (or not yet valid). Ask the DocAi administrator to renew it.")]
    [TestCase("future", "The DocAi certificate is expired (or not yet valid). Ask the DocAi administrator to renew it.")]
    [TestCase("issued", "The DocAi certificate is issued by CN=Example Issuer. KitSetup only trusts self-signed DocAi certificates. Ask your administrator for that authority's root certificate and import it into Local Computer > Trusted Root Certification Authorities.")]
    [TestCase("ca", "This certificate can issue other certificates. Refusing to trust it for the whole machine.")]
    public void Unsuitable_certificates_are_refused_without_a_write(string reason, string expected)
    {
        var presented = reason switch
        {
            "mismatch" => Presented with { NameMatches = false },
            "expired" => Presented with { Expires = DateTimeOffset.UtcNow.AddDays(-1) },
            "future" => Presented with { NotBefore = DateTimeOffset.UtcNow.AddDays(1) },
            "issued" => Presented with { Issuer = "CN=Example Issuer", SelfSigned = false },
            "ca" => Presented with { IsCertificateAuthority = true },
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        var env = new FakeEnvironment(presented);
        var file = Settings(recorded: OldThumbprint);
        var before = file.ToXml();
        var console = new ServerSetupTests.Input();

        var error = Assert.ThrowsAsync<CliRefusal>(() => Run(file, console, env, "--thumbprint", Thumbprint, "--yes"));

        Assert.That(error!.Message, Is.EqualTo(expected));
        AssertUnchanged(file, before, env, console);
    }

    [TestCase(false, "Cannot connect to " + Url + ". Check that the DocAi service is running and reachable from this server.", 2)]
    [TestCase(true, "The DocAi certificate is already trusted by this machine. Nothing changed.", 0)]
    public async Task Unreachable_or_already_trusted_certificates_cause_no_write(bool trusted, string expected, int code)
    {
        var env = new FakeEnvironment(Presented with { Reachable = trusted, MachineTrusted = trusted });
        var file = Settings(recorded: OldThumbprint);
        var before = file.ToXml();
        var console = new ServerSetupTests.Input();

        Assert.That(await Run(file, console, env, "--yes"), Is.EqualTo(code));
        Assert.That(console.RenderedOutput, Does.Contain(expected));
        AssertUnchanged(file, before, env, console);
    }

    [Test]
    public void Missing_url_requires_prepare_and_never_probes()
    {
        var file = Settings(url: "");
        var before = file.ToXml();
        var console = new ServerSetupTests.Input();
        var env = new FakeEnvironment();

        var error = Assert.ThrowsAsync<CliRefusal>(() => Run(file, console, env));

        Assert.That(error!.Message, Is.EqualTo("Run 2) Prepare first; it records the DocAi service URL."));
        Assert.That(env.Steps, Is.Empty);
        AssertUnchanged(file, before, env, console);
    }

    [TestCase(false, "no")]
    [TestCase(false, "")]
    [TestCase(true, "no")]
    public async Task Trust_confirmation_defaults_to_no_and_requires_both_options_to_skip(bool matched, string answer)
    {
        var env = new FakeEnvironment(Presented);
        var file = Settings();
        var before = file.ToXml();
        var console = new ServerSetupTests.Input(answer);
        var options = matched ? new[] { "--thumbprint", Thumbprint } : ["--yes"];

        Assert.That(await Run(file, console, env, options), Is.EqualTo(3));
        Assert.That(console.RenderedOutput, Does.Contain(TrustPrompt).And.Contain("Nothing changed."));
        AssertUnchanged(file, before, env, console);
    }

    [Test]
    public void Mismatched_thumbprint_does_not_trust_even_with_yes()
    {
        var env = new FakeEnvironment(Presented);
        var file = Settings();
        var before = file.ToXml();
        var console = new ServerSetupTests.Input();

        var error = Assert.ThrowsAsync<CliRefusal>(() => Run(file, console, env, "--thumbprint", OldThumbprint, "--yes"));

        Assert.That(error!.Message, Is.EqualTo("The DocAi certificate thumbprint differs from --thumbprint. Nothing changed."));
        AssertUnchanged(file, before, env, console);
    }

    [TestCase("Prepared")]
    [TestCase("Active")]
    public async Task Confirmed_thumbprint_installs_public_certificate_and_preserves_settings(string state)
    {
        var env = new FakeEnvironment(Presented, Presented with { MachineTrusted = true });
        var file = Settings(state);
        var before = XDocument.Parse(file.ToXml());
        var console = new ServerSetupTests.Input();
        var formatted = string.Join(": ", Thumbprint.Chunk(2).Select(pair => new string(pair).ToLowerInvariant()));

        Assert.That(await Run(file, console, env, "--thumbprint", formatted, "--yes"), Is.Zero);

        Assert.That(env.Steps, Is.EqualTo(new[] { "probe", "trust", "save", "probe" }));
        var added = env.Added.Single();
        Assert.That(added.FriendlyName, Is.EqualTo("ISTDocAi DocAi HTTPS (added by KitSetup)"));
        Assert.That(added.RawData, Is.EqualTo(Presented.RawData));
        using var certificate = X509CertificateLoader.LoadCertificate(added.RawData);
        Assert.That(certificate.HasPrivateKey, Is.False);
        Assert.That(certificate.Thumbprint, Is.EqualTo(Thumbprint));
        Assert.That(env.SavedPath, Is.EqualTo(Path));
        Assert.That(env.SavedAccount, Is.EqualTo(App.Account));
        var saved = XDocument.Parse(env.SavedXml!);
        var marker = saved.Root!.Elements("add").SingleOrDefault(element => (string?)element.Attribute("key") == TrustKey);
        Assert.That((string?)marker?.Attribute("value"), Is.EqualTo(Thumbprint));
        marker?.Remove();
        Assert.That(XNode.DeepEquals(before, saved), Is.True, "Only the trust marker should change.");
        Assert.That(console.RenderedOutput, Does.Contain("CN=docai.example").And.Contain("docai.example").And.Contain("Expires")
            .And.Contain(Thumbprint).And.Contain(Presented.Sha256!).And.Contain("ServerSetup > 4) Health check")
            .And.Contain("WARNING: Every program on this machine will trust this certificate.")
            .And.Contain("DONE The DocAi certificate is now trusted by this machine.")
            .And.Contain("No application pool recycle is needed. The kit's AI Usage page refreshes within a minute.").And.Contain("NEXT STEP"));
        Assert.That(console.RenderedOutput, Does.Contain(state == "Prepared" ? "3) Activate" : "4) Status"));
        if (state == "Active") Assert.That(console.RenderedOutput, Does.Contain("open AI Usage in the kit"));
        Assert.That(console.RenderedOutput, Does.Not.Contain(TrustPrompt));
        AssertNoSecrets(console.RenderedOutput);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Save_error_only_rolls_back_the_new_certificate_when_the_marker_was_not_written(bool committed)
    {
        var file = Settings(recorded: OldThumbprint);
        var env = new FakeEnvironment(Presented)
        {
            PersistedXml = file.ToXml(),
            SaveReportedError = true,
            CommitBeforeError = committed
        };
        env.Roots.Add(OldThumbprint, ProvisionEnvironment.KitRootFriendlyName);
        var console = new ServerSetupTests.Input();

        Assert.ThrowsAsync<CliEnvironment>(() => Run(file, console, env, "--thumbprint", Thumbprint, "--yes"));

        Assert.That(env.Roots.ContainsKey(OldThumbprint), Is.True);
        Assert.That(env.Roots.ContainsKey(Thumbprint), Is.EqualTo(committed));
        Assert.That(env.Removed, Is.EqualTo(committed ? Array.Empty<string>() : new[] { Thumbprint }));
        Assert.That(KitSecretsFile.Parse(env.PersistedXml!).Get(TrustKey), Is.EqualTo(committed ? Thumbprint : OldThumbprint));
        AssertNoSecrets(console.RenderedOutput);
    }

    [Test]
    public async Task Failed_second_probe_reports_the_problem_and_keeps_the_recorded_install()
    {
        var env = new FakeEnvironment(Presented, Presented with { Problem = "UntrustedRoot" });
        var file = Settings();
        var console = new ServerSetupTests.Input();

        Assert.That(await Run(file, console, env, "--thumbprint", Thumbprint, "--yes"), Is.EqualTo(2));

        Assert.That(env.Steps, Is.EqualTo(new[] { "probe", "trust", "save", "probe" }));
        Assert.That(file.Get(TrustKey), Is.EqualTo(Thumbprint));
        Assert.That(console.RenderedOutput, Does.Contain("PROBLEM: still not trusted (UntrustedRoot).").And.Not.Contain("DONE"));
        AssertNoSecrets(console.RenderedOutput);
    }

    [TestCase("yes", false, true)]
    [TestCase("", false, false)]
    [TestCase("", true, true)]
    public async Task Replacement_only_removes_the_previously_recorded_certificate(string answer, bool automatic, bool removed)
    {
        var env = new FakeEnvironment(Presented, Presented with { MachineTrusted = true });
        env.Roots.Add(OldThumbprint, ProvisionEnvironment.KitRootFriendlyName);
        env.Roots.Add(OtherThumbprint, ProvisionEnvironment.KitRootFriendlyName);
        var file = Settings(recorded: OldThumbprint);
        var console = automatic ? new ServerSetupTests.Input() : new ServerSetupTests.Input("yes", answer);
        string[] options = automatic ? ["--thumbprint", Thumbprint, "--yes"] : ["--yes"];

        Assert.That(await Run(file, console, env, options), Is.Zero);

        Assert.That(console.RenderedOutput.Contains(ReplacePrompt, StringComparison.Ordinal), Is.EqualTo(!automatic));
        Assert.That(env.Removed, Is.EqualTo(removed ? new[] { OldThumbprint } : Array.Empty<string>()));
        Assert.That(env.Roots.ContainsKey(OtherThumbprint), Is.True);
        Assert.That(env.Roots.ContainsKey(OldThumbprint), Is.EqualTo(!removed));
        Assert.That(file.Get(TrustKey), Is.EqualTo(Thumbprint));
        AssertNoSecrets(console.RenderedOutput);
    }

    [Test]
    public async Task Remove_without_a_recorded_certificate_leaves_the_store_and_settings_alone()
    {
        var env = new FakeEnvironment();
        env.Roots.Add(OldThumbprint, ProvisionEnvironment.KitRootFriendlyName);
        var file = Settings();
        var before = file.ToXml();
        var console = new ServerSetupTests.Input();

        Assert.That(await Run(file, console, env, "--remove"), Is.Zero);

        Assert.That(console.RenderedOutput, Does.Contain("Nothing to remove: KitSetup has not trusted a DocAi certificate on this machine."));
        Assert.That(env.Steps, Is.Empty);
        AssertUnchanged(file, before, env, console);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Remove_deletes_only_the_recorded_certificate_and_clears_the_marker(bool automatic)
    {
        var env = new FakeEnvironment();
        env.Roots.Add(OldThumbprint, ProvisionEnvironment.KitRootFriendlyName);
        env.Roots.Add(OtherThumbprint, ProvisionEnvironment.KitRootFriendlyName);
        var file = Settings("Active", OldThumbprint);
        var console = automatic ? new ServerSetupTests.Input() : new ServerSetupTests.Input("yes");
        string[] options = automatic ? ["--remove", "--yes"] : ["--remove"];

        Assert.That(await Run(file, console, env, options), Is.Zero);

        Assert.That(env.Removed, Is.EqualTo(new[] { OldThumbprint }));
        Assert.That(env.Roots.Keys, Is.EqualTo(new[] { OtherThumbprint }));
        Assert.That(string.Equals(env.SavedXml, Settings("Active").ToXml(), StringComparison.Ordinal), Is.True, "Only the trust marker should be removed.");
        Assert.That(console.RenderedOutput.Contains(RemovePrompt, StringComparison.Ordinal), Is.EqualTo(!automatic));
        Assert.That(console.RenderedOutput, Does.Contain(OldThumbprint).And.Contain("DONE removed.")
            .And.Contain("Kit calls to DocAi will fail again unless the certificate is trusted another way."));
        AssertNoSecrets(console.RenderedOutput);
    }

    [Test]
    public async Task Remove_defaults_to_no()
    {
        var env = new FakeEnvironment();
        env.Roots.Add(OldThumbprint, ProvisionEnvironment.KitRootFriendlyName);
        var file = Settings(recorded: OldThumbprint);
        var before = file.ToXml();
        var console = new ServerSetupTests.Input("");

        Assert.That(await Run(file, console, env, "--remove"), Is.EqualTo(3));

        Assert.That(console.RenderedOutput, Does.Contain(RemovePrompt).And.Contain("Nothing changed."));
        Assert.That(env.Roots.ContainsKey(OldThumbprint), Is.True);
        AssertUnchanged(file, before, env, console);
    }

    [TestCase("Managed by another owner")]
    [TestCase("")]
    public void Remove_refuses_a_store_entry_with_a_foreign_friendly_name(string friendlyName)
    {
        var env = new FakeEnvironment();
        env.Roots.Add(OldThumbprint, friendlyName);
        var file = Settings(recorded: OldThumbprint);
        var before = file.ToXml();
        var console = new ServerSetupTests.Input();

        var error = Assert.ThrowsAsync<CliRefusal>(() => Run(file, console, env, "--remove", "--yes"));

        Assert.That(error!.Message, Is.EqualTo("That certificate was not added by KitSetup. Remove it by hand if you are sure."));
        Assert.That(env.Roots[OldThumbprint], Is.EqualTo(friendlyName));
        AssertUnchanged(file, before, env, console);
    }

    [Test]
    public void Cancel_preserves_the_trust_marker_through_reprepare()
    {
        var file = KitSecretsFile.Parse("<appSettings/>");
        file.Prepare(TestData.Request, TestData.Created);
        file.SetTrustedCertificate(OldThumbprint);

        file.Cancel();
        Assert.That(file.Get(TrustKey), Is.EqualTo(OldThumbprint));
        file.Prepare(TestData.Request, TestData.Created);
        Assert.That(file.Get(TrustKey), Is.EqualTo(OldThumbprint));
        Assert.That(file.Get("DocAiProvision:State"), Is.EqualTo("Prepared"));
    }

    [Test]
    public void Probe_description_verifies_self_signature_even_when_subject_and_issuer_match()
    {
        using var leafKey = RSA.Create(2048);
        using var otherKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=docai.example", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("first.example");
        names.AddDnsName("second.example");
        request.CertificateExtensions.Add(names.Build());
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        var until = from.AddDays(3);
        using var selfSigned = request.CreateSelfSigned(from, until);
        using var sameNameDifferentKey = request.Create(request.SubjectName, X509SignatureGenerator.CreateForRSA(otherKey, RSASignaturePadding.Pkcs1), from, until, [1]);

        var self = HttpsTrustProbe.Describe(selfSigned, false, true, "UntrustedRoot");
        var issued = HttpsTrustProbe.Describe(sameNameDifferentKey, false, true, "UntrustedRoot");

        Assert.That(sameNameDifferentKey.Subject, Is.EqualTo(sameNameDifferentKey.Issuer));
        Assert.That(issued.SelfSigned, Is.False);
        Assert.That(self.SelfSigned, Is.True);
        Assert.That(self.IsCertificateAuthority, Is.True);
        Assert.That(self.Names, Is.EquivalentTo(new[] { "first.example", "second.example" }));
        Assert.That(self.Thumbprint, Is.EqualTo(selfSigned.Thumbprint));
        Assert.That(self.Sha256, Is.EqualTo(selfSigned.GetCertHashString(HashAlgorithmName.SHA256)));
        Assert.That(self.RawData, Is.EqualTo(selfSigned.RawData));
        Assert.That(self.NotBefore, Is.EqualTo((DateTimeOffset)selfSigned.NotBefore));
        Assert.That(self.Expires, Is.EqualTo((DateTimeOffset)selfSigned.NotAfter));
    }

    private static HttpsTrust CreatePresentedCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=docai.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return new(true, certificate.Subject, certificate.Issuer, certificate.NotAfter, false, true, "UntrustedRoot")
        {
            RawData = certificate.RawData,
            Thumbprint = certificate.Thumbprint,
            Sha256 = certificate.GetCertHashString(HashAlgorithmName.SHA256),
            Names = ["docai.example"],
            SelfSigned = true,
            NotBefore = certificate.NotBefore
        };
    }

    private static KitSecretsFile Settings(string state = "Prepared", string? recorded = null, string url = Url) => KitSecretsFile.Parse($"""
        <appSettings>
          <add key="DocAiProvision:BaseUrl" value="{url}" />
          <add key="DocAiProvision:State" value="{state}" />
          <add key="DocAi:ApiKey" value="{ApiKey}" />
          <add key="DocAi:WebhookSecret1" value="{WebhookKey1}" />
          <add key="DocAi:WebhookSecret2" value="{WebhookKey2}" />
          <add key="DocAi:Enabled" value="{(state == "Active" ? "true" : "false")}" />
          <add key="Unrelated:Setting" value="preserved" />
          {(recorded is null ? "" : $"<add key='{TrustKey}' value='{recorded}' />")}
        </appSettings>
        """);

    private static Task<int> Run(KitSecretsFile file, ServerSetupTests.Input console, FakeEnvironment env, params string[] options) =>
        ProvisionRunner.Kit(CliArguments.Parse(["trust-certificate", .. options], true), App, Path, file, console, env);

    private static void AssertUnchanged(KitSecretsFile file, string before, FakeEnvironment env, ServerSetupTests.Input console)
    {
        Assert.That(env.Added, Is.Empty);
        Assert.That(env.Removed, Is.Empty);
        Assert.That(env.SavedXml, Is.Null);
        Assert.That(string.Equals(file.ToXml(), before, StringComparison.Ordinal), Is.True, "The settings file changed.");
        AssertNoSecrets(console.RenderedOutput);
    }

    private static void AssertNoSecrets(string output)
    {
        Assert.That(output.Contains(ApiKey, StringComparison.Ordinal), Is.False);
        Assert.That(output.Contains(WebhookKey1, StringComparison.Ordinal), Is.False);
        Assert.That(output.Contains(WebhookKey2, StringComparison.Ordinal), Is.False);
    }

    private sealed class FakeEnvironment(params HttpsTrust[] probes) : ProvisionEnvironment
    {
        private readonly Queue<HttpsTrust> results = new(probes);
        public readonly List<string> Steps = [];
        public readonly Dictionary<string, string> Roots = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(byte[] RawData, string FriendlyName)> Added = [];
        public readonly List<string> Removed = [];
        public string? SavedXml;
        public string? SavedPath;
        public string? SavedAccount;
        public string? PersistedXml;
        public bool SaveReportedError;
        public bool CommitBeforeError;

        public override string Read(string path) => path == Path && PersistedXml is { } xml ? xml : throw new FileNotFoundException();

        public override Task<HttpsTrust> HttpsTrust(string url)
        {
            Assert.That(url, Is.EqualTo(Url));
            Steps.Add("probe");
            return Task.FromResult(results.Dequeue());
        }

        public override void TrustRoot(byte[] rawData, string friendlyName)
        {
            Steps.Add("trust");
            Added.Add((rawData, friendlyName));
            using var certificate = X509CertificateLoader.LoadCertificate(rawData);
            Roots.Add(certificate.Thumbprint, friendlyName);
        }

        public override bool RootContains(string thumbprint) => Roots.ContainsKey(thumbprint);

        public override void RemoveRoot(string thumbprint)
        {
            if (!Roots.TryGetValue(thumbprint, out var friendlyName)) return;
            RequireKitRootOwner(friendlyName);
            Steps.Add("remove");
            Removed.Add(thumbprint);
            Roots.Remove(thumbprint);
        }

        public override void SaveKitCertificate(string path, KitSecretsFile file, string account)
        {
            Steps.Add("save");
            SavedXml = file.ToXml();
            SavedPath = path;
            SavedAccount = account;
            if (!SaveReportedError || CommitBeforeError) PersistedXml = SavedXml;
            if (SaveReportedError) throw new CliEnvironment("Fake settings save error.");
        }
    }
}
