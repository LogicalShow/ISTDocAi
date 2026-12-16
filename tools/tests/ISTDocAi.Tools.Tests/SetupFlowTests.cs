using System.Text.RegularExpressions;
using ISTDocAi.OperatorTool;
using ISTDocAi.Provisioning;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

[Category("Pure")]
public sealed class SetupFlowTests
{
    private const string Next = "NEXT STEP";
    private const string Done = "SETUP COMPLETE";

    [TestCaseSource(nameof(Outcomes))]
    public void Every_outcome_fits_the_console_and_names_only_existing_choices(SetupOutcome outcome)
    {
        var lines = SetupFlow.Text(outcome);

        Assert.That(lines[0], Is.Empty);
        Assert.That(lines[1], Is.EqualTo(Next).Or.EqualTo(Done));
        Assert.That(lines.Select(line => line.Length), Has.All.LessThanOrEqualTo(100));
        Assert.That(string.Concat(lines).All(char.IsAscii), Is.True);
        Assert.That(lines.Count(line => line.StartsWith("  Choose:", StringComparison.Ordinal)), Is.LessThanOrEqualTo(1));
        var text = Regex.Replace(string.Join(' ', lines), " +", " ");
        foreach (Match reference in Regex.Matches(text, @"\b(\d)\) ([A-Z])"))
        {
            var rest = text[reference.Index..];
            Assert.That(SetupFlow.Steps.Any(step => rest.StartsWith(step.Name, StringComparison.Ordinal)) || rest.StartsWith(SetupFlow.RemoveOldCertificate, StringComparison.Ordinal)
                || rest.StartsWith(SetupFlow.AzureInfrastructure, StringComparison.Ordinal),
                Is.True, rest);
        }
    }

    private static IEnumerable<SetupOutcome> Outcomes() => Enum.GetValues<SetupOutcome>();

    [TestCase(SetupOutcome.KitTablesReady, "this computer (administrator)", SetupRoute.KitPrepare)]
    [TestCase(SetupOutcome.KitTablesExported, "this computer (administrator)", SetupRoute.KitPrepare)]
    [TestCase(SetupOutcome.KitPrepared, "the DocAi server (administrator)", SetupRoute.ServerApply)]
    [TestCase(SetupOutcome.KitPreparedStatus, "the DocAi server (administrator)", SetupRoute.ServerApply)]
    [TestCase(SetupOutcome.KitAwaitingRegistration, "this computer (administrator)", SetupRoute.KitActivate)]
    [TestCase(SetupOutcome.KitUnreachable, "this computer (administrator)", SetupRoute.KitActivate)]
    [TestCase(SetupOutcome.KitCancelled, "this computer (administrator)", SetupRoute.KitPrepare)]
    [TestCase(SetupOutcome.KitNotProvisioned, "this computer", SetupRoute.KitDatabase)]
    [TestCase(SetupOutcome.ServerNotInstalled, "this computer (administrator)", SetupRoute.ServerInstall)]
    [TestCase(SetupOutcome.ServerPackageBuilt, "the DocAi server (administrator)", SetupRoute.ServerInstall)]
    [TestCase(SetupOutcome.ServerLoginExported, "the DocAi server (administrator)", SetupRoute.ServerInstall)]
    [TestCase(SetupOutcome.ServerLoginDba, "this computer (administrator)", SetupRoute.ServerInstall)]
    [TestCase(SetupOutcome.ServerInstalled, "this computer (administrator)", SetupRoute.ServerCheck)]
    [TestCase(SetupOutcome.ServerHealthy, "the customer's kit server", SetupRoute.KitDatabase)]
    [TestCase(SetupOutcome.ServerRegistered, "the customer's kit server (administrator)", SetupRoute.KitActivate)]
    [TestCase(SetupOutcome.ServerRegistrationPending, "the customer's kit server (administrator)", SetupRoute.KitActivate)]
    [TestCase(SetupOutcome.ServerStatusShown, "this computer (administrator)", SetupRoute.ServerCheck)]
    [TestCase(SetupOutcome.ServerUpdated, "this computer (administrator)", SetupRoute.ServerCheck)]
    [TestCase(SetupOutcome.ServerRenewed, "this computer (administrator)", SetupRoute.ServerCheck)]
    [TestCase(SetupOutcome.DevDatabaseMissing, "this computer (administrator)", SetupRoute.DevSetup)]
    [TestCase(SetupOutcome.DevWithoutAzure, "this computer (administrator)", SetupRoute.DevSetup)]
    [TestCase(SetupOutcome.OperatorServerIdentityCreated, "the build computer (source code and .NET SDK)", SetupRoute.ServerPackage)]
    [TestCase(SetupOutcome.OperatorDeveloperIdentityCreated, "each developer's computer (administrator)", SetupRoute.DevSetup)]
    [TestCase(SetupOutcome.OperatorIdentityRenewed, "the DocAi server (administrator)", SetupRoute.ServerRenew)]
    public void Outcome_points_to_the_next_place_and_choice(SetupOutcome outcome, string place, SetupRoute route)
    {
        var lines = SetupFlow.Text(outcome);
        var step = SetupFlow.Step(route);

        Assert.That(lines[1], Is.EqualTo(Next));
        Assert.That(lines, Does.Contain("  Where:  " + place));
        Assert.That(lines, Has.One.StartsWith("  Tool:   " + step.Tool));
        Assert.That(string.Join(' ', lines), Does.Contain("  Choose: " + step.Name[..Math.Min(step.Name.Length, 60)]));
    }

    [TestCase(SetupOutcome.KitActive)]
    [TestCase(SetupOutcome.KitActivationComplete)]
    [TestCase(SetupOutcome.ServerHealthyWithCustomer)]
    [TestCase(SetupOutcome.DevComplete)]
    public void Finished_sequences_say_setup_complete(SetupOutcome outcome) => Assert.That(SetupFlow.Text(outcome)[1], Is.EqualTo(Done));

    [Test]
    public void Missing_development_database_returns_to_the_choice_that_was_running() =>
        Assert.That(string.Join('\n', SetupFlow.Text(SetupOutcome.DevDatabaseMissing, SetupRoute.DevSkipAzure)), Does.Contain("Choose: 2) Set up without"));

    [TestCase(SetupFlow.RemoveOldCertificate)]
    [TestCase(SetupFlow.AzureInfrastructure)]
    public void Operator_choice_named_in_a_next_step_exists_in_the_operator_menu(string choice) =>
        Assert.That(OperatorMenu.Submenus.Any(menu => menu.Contains("Setup & administration", StringComparison.Ordinal) && menu.Contains(choice, StringComparison.Ordinal)), Is.True);

    [TestCase(SetupFlow.KitTool, "prepare --yes", SetupRoute.KitPrepare)]
    [TestCase(SetupFlow.KitTool, "--export-sql folder", SetupRoute.KitExport)]
    [TestCase(SetupFlow.ServerTool, "status", SetupRoute.ServerStatus)]
    [TestCase(SetupFlow.ServerTool, "azure identity renew --client-id x", SetupRoute.ServerCertificate)]
    [TestCase(SetupFlow.DevTool, "", SetupRoute.DevSetup)]
    [TestCase(SetupFlow.DevTool, "--yes --skip-azure", SetupRoute.DevSkipAzure)]
    [TestCase(SetupFlow.DevTool, "--rotate", SetupRoute.DevRotate)]
    [TestCase(SetupFlow.KitTool, "prepare --help", null)]
    [TestCase(SetupFlow.ServerTool, "unknown", null)]
    [TestCase(SetupFlow.ServerTool, "", null)]
    public void Arguments_match_one_step(string tool, string arguments, SetupRoute? expected) =>
        Assert.That(SetupFlow.Match(tool, arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)), Is.EqualTo(expected));

    [TestCase(1, "After fixing the problem above, run again: 2) Install  (command: install)")]
    [TestCase(2, "After fixing the problem above, run again: 2) Install  (command: install)")]
    [TestCase(3, "Cancelled. When you are ready, run: 2) Install  (command: install)")]
    public async Task A_failure_without_its_own_guidance_stays_on_the_same_step(int code, string expected)
    {
        var console = new ServerSetupTests.Input();
        Assert.That(await SetupFlow.Track(console, SetupRoute.ServerInstall, _ => Task.FromResult(code)), Is.EqualTo(code));
        Assert.That(console.Output, Is.EqualTo(new[] { "", Next, "  " + expected }));
    }

    [Test]
    public async Task Menu_prints_the_exit_code_then_the_next_step_then_the_return_prompt()
    {
        var env = new ServerSetupTests.Fake { IsElevated = false };
        var console = new MenuInput("2", "", "0");
        // Like the real launcher: the menu and the runner share one console; only the environment is fake.
        var guided = new GuidedConsole(console);
        Assert.That(await ConsoleLifetime.Run([], false, guided, () => true, (args, menu) => ServerSetupRunner.Execute(args, env, guided, menu), () => false), Is.Zero);

        var start = console.Output.IndexOf("Action ended with exit code 2.");
        Assert.That(console.Output.Skip(start).Take(5), Is.EqualTo(new[]
        {
            "Action ended with exit code 2.", "", Next, "  After fixing the problem above, run again: 2) Install  (command: install)", "Press Enter to return to the menu"
        }));
        Assert.That(console.Output.Count(line => line == Next), Is.EqualTo(1));
    }

    [Test]
    public async Task Command_line_prints_the_next_step_before_the_close_pause()
    {
        var env = new ServerSetupTests.Fake { IsElevated = false };
        var console = new MenuInput("");
        var guided = new GuidedConsole(console);
        Assert.That(await ConsoleLifetime.Run(["check"], false, guided, () => false, (args, menu) => ServerSetupRunner.Execute(args, env, guided, menu), () => true), Is.EqualTo(2));

        Assert.That(console.Output.Skip(1), Is.EqualTo(new[]
        {
            "", Next, "  After fixing the problem above, run again: 4) Health check  (command: check)", "Press Enter to close"
        }));
    }

    [Test]
    public async Task Kit_tables_lead_to_prepare_and_a_refusal_does_not()
    {
        var ready = await Run(console => ProvisionRunner.Run(["--export-sql", Path.Combine(TestContext.CurrentContext.WorkDirectory, "flow-" + Guid.NewGuid().ToString("N"))], true, console));
        Assert.That(ready, Does.Contain("Choose: 2) Prepare and get the pairing code"));
        var refused = await Run(console => ProvisionRunner.Run(["database", "--path", @"C:\missing-kit", "--product", "F D", "--tenant", "UNF", "--yes"], true, console));
        Assert.That(refused, Does.Contain("run again: 1) Create the AI tables").And.Not.Contain("2) Prepare"));
    }

    private static async Task<string> Run(Func<ServerSetupTests.Input, Task<int>> action)
    {
        var console = new ServerSetupTests.Input();
        await action(console);
        Assert.That(console.Output.Count(line => line is Next or Done), Is.EqualTo(1), string.Join('\n', console.Output));
        return string.Join('\n', console.Output.SkipWhile(line => line is not (Next or Done)));
    }

    private sealed class MenuInput(params string[] lines) : IInteractiveProvisionConsole
    {
        private readonly Queue<string> input = new(lines);
        public List<string> Output { get; } = [];
        public bool IsInputRedirected => false;
        public string? ReadLine() => input.TryDequeue(out var line) ? line : null;
        public ConsoleKeyInfo ReadKey() => throw new AssertionException("Unexpected key prompt.");
        public void Write(string text) => Output.Add(text);
        public void WriteLine(string text) => Output.Add(text);
        public void ReplaceInput(int echoedLength, string replacement)
        {
            Output.RemoveRange(Output.Count - echoedLength, echoedLength);
            if (replacement.Length > 0) Output.Add(replacement);
        }
    }
}
