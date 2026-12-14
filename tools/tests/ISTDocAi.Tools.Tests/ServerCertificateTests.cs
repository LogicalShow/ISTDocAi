using ISTDocAi.OperatorTool;
using ISTDocAi.Provisioning;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
public sealed class ServerCertificateTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Client = "22222222-2222-2222-2222-222222222222";
    private static readonly string[] Identity = ["azure", "identity"];

    private static ServerInstall Install() => new(@"C:\package", "DocAi", "docai.example", 443, new string('B', 40), @"C:\install",
        @"IIS APPPOOL\DocAi", "sql", "ISTDocAi", false, Tenant, Client, new string('A', 40), @"C:\old.pfx");

    [Test]
    public void Renewal_on_an_installed_server_needs_only_enter()
    {
        var install = Install();
        var args = AzureIdentityQuestions.Server(Identity, install, new ServerSetupTests.Input("", "", "", "", "", ""));

        Assert.That(args, Is.EqualTo(new[] { "azure", "identity", "renew", "--client-id", Client, "--tenant", Tenant,
            "--months", "12", "--output", AzureIdentityQuestions.DefaultFolder }));
        Assert.That(AzureArguments.Parse(args).Action, Is.EqualTo("renew"));
    }

    [Test]
    public void New_identity_is_for_production_and_never_reuses_the_client_id()
    {
        var args = AzureIdentityQuestions.Server(Identity, Install(), new ServerSetupTests.Input("2", "", "", "", "6", @"""D:\Certificates"""));

        Assert.That(args, Is.EqualTo(new[] { "azure", "identity", "create", "--tenant", Tenant, "--env", "prod",
            "--name", "docai-prod-onprem", "--months", "6", "--output", @"D:\Certificates" }));
    }

    [Test]
    public void Without_an_installation_every_invalid_answer_is_asked_again()
    {
        var console = new ServerSetupTests.Input("", "renew", "1", "", "bad", Client, Tenant, "renamed", "0", "24", "folder", @"D:\Certificates");
        var args = AzureIdentityQuestions.Server(Identity, null, console);

        Assert.That(args, Is.EqualTo(new[] { "azure", "identity", "renew", "--client-id", Client, "--tenant", Tenant,
            "--name", "renamed", "--months", "24", "--output", @"D:\Certificates" }));
        Assert.That(console.Output.Count(line => line == "A value is required."), Is.EqualTo(2));
        Assert.That(console.Output, Does.Contain("Type 1 or 2."));
    }

    [Test]
    public void Complete_commands_pass_unchanged_and_other_azure_commands_are_refused()
    {
        string[] complete = ["azure", "identity", "renew", "--client-id", Client];
        Assert.That(AzureIdentityQuestions.Server(complete, null, new ServerSetupTests.Input()), Is.SameAs(complete));
        foreach (var refused in new string[][] { ["azure"], ["azure", "infra"], ["azure", "identity", "remove-old", "--client-id", Client] })
            Assert.Throws<CliRefusal>(() => AzureIdentityQuestions.Server(refused, null, new ServerSetupTests.Input()));
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task Runner_gives_the_installed_ids_without_administrator_rights(bool installed, bool denied)
    {
        var env = new ServerSetupTests.Fake { IsElevated = false, DenyRead = denied };
        if (installed) env.Save(new ServerJournal { Install = Install(), Complete = true });
        var result = await ServerSetupRunner.Execute(["azure", "identity"], env, new ServerSetupTests.Input());

        Assert.That(result, Is.Zero);
        Assert.That(env.AzureCall, Is.EqualTo(Identity));
        Assert.That(env.AzureInstall?.ClientId, Is.EqualTo(installed && !denied ? Client : null));
    }

    [Test]
    public async Task Failure_repeats_the_certificate_choice()
    {
        var console = new ServerSetupTests.Input();
        Assert.That(await ServerSetupRunner.Execute(["azure", "identity"], new ServerSetupTests.Fake { AzureCode = 1 }, console), Is.EqualTo(1));
        Assert.That(console.Output, Has.One.Contains("run again: c) Create or renew the Azure certificate (PFX)"));
    }

    [Test]
    public async Task Infrastructure_command_is_refused_before_sign_in_when_the_tool_does_not_carry_it()
    {
        var console = new ServerSetupTests.Input();
        Assert.That(await AzureCli.Run(["azure", "infra", "--tenant", Tenant], console), Is.EqualTo(1));
        Assert.That(console.Output, Does.Contain("REFUSED: Use OperatorTool for the Azure infrastructure."));
    }
}
