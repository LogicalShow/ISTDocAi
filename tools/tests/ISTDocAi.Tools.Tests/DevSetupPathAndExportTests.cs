using ISTDocAi.DevSetup;
using ISTDocAi.Provisioning;
using NUnit.Framework;

namespace ISTDocAi.Tools.Tests;

public sealed class DevSetupPathAndExportTests
{
    private string folder = null!;
    [SetUp]
    public void Create() { folder = Path.Combine(RepositoryPaths.ToolsRoot, "TestResults", "paths-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder); }
    [TearDown]
    public void Cleanup() { Directory.Delete(folder, true); }

    [Test]
    public void Quoted_repository_and_kit_options_validate_without_prompting()
    {
        File.WriteAllText(Path.Combine(folder, "ISTDocAi.sln"), "");
        var properties = Path.Combine(folder, "ISTDocAi.UI", "ISTDocAi.UI.Server", "Properties");
        Directory.CreateDirectory(properties); File.WriteAllText(Path.Combine(properties, "launchSettings.json"), "{}");
        var kit = Path.Combine(folder, "Forwarding.MvcApp"); Directory.CreateDirectory(kit);
        File.WriteAllText(Path.Combine(kit, "Web.config"), "<configuration><appSettings file='App_Data/docai.secrets.config'/></configuration>");
        var console = new ConsoleStub([]);
        var options = SetupOptions.Parse(["--istdocai", " \"" + folder + "\" ", "--kit", "\"" + folder + "\""]);
        Assert.That(DevSetupRunner.SelectFolder(options.ISTDocAi, false, console), Is.EqualTo(folder));
        Assert.That(DevSetupRunner.SelectFolder(options.Kit, true, console), Is.EqualTo(kit));
        Assert.That(console.Reads, Is.Zero);
    }

    [Test]
    public void Invalid_option_reprompts_and_valid_answer_recovers()
    {
        var kit = Path.Combine(folder, "Forwarding.MvcApp"); Directory.CreateDirectory(kit);
        File.WriteAllText(Path.Combine(kit, "Web.config"), "<configuration><appSettings file='App_Data/docai.secrets.config'/></configuration>");
        var console = new ConsoleStub([folder]);
        Assert.That(DevSetupRunner.SelectFolder(Path.Combine(folder, "missing"), true, console), Is.EqualTo(kit));
        Assert.That(console.Reads, Is.EqualTo(1));
        Assert.That(console.Lines.Any(line => line.StartsWith("Invalid Kit folder:", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public async Task Three_invalid_answers_exit_two_without_machine_access()
    {
        var console = new ConsoleStub([folder, folder, folder]);
        Assert.That(await DevSetupRunner.Execute([], new NoMachineEnvironment(true), console), Is.EqualTo(2));
        Assert.That(console.Reads, Is.EqualTo(3));
        Assert.That(console.Lines, Has.One.Contains("3 attempts"));
        Assert.That(console.Lines.Last(), Is.EqualTo("  After fixing the problem above, run again: 1) Set up this computer (safe to run again)"));
    }

    [Test]
    public async Task Export_without_elevation_preserves_source_bytes_and_refuses_partial_overwrite()
    {
        var target = Path.Combine(folder, "export");
        var console = new ConsoleStub([]);
        Assert.That(await DevSetupRunner.Execute(["--export-sql", target], new NoMachineEnvironment(false), console), Is.Zero);
        foreach (var pair in new[] { ("dev", "ISTDocAi-DevSeed.sql"), ("kit", "CreateAIDocumentTables.sql") })
            Assert.That(File.ReadAllBytes(Path.Combine(target, pair.Item2)), Is.EqualTo(File.ReadAllBytes(Path.Combine(RepositoryPaths.ToolsRoot, "sql", pair.Item1, pair.Item2))));
        File.Delete(Path.Combine(target, "ISTDocAi-DevSeed.sql"));
        var before = File.ReadAllBytes(Path.Combine(target, "CreateAIDocumentTables.sql"));
        Assert.That(await DevSetupRunner.Execute(["--export-sql", target], new NoMachineEnvironment(false), console), Is.EqualTo(1));
        Assert.That(File.Exists(Path.Combine(target, "ISTDocAi-DevSeed.sql")), Is.False);
        Assert.That(File.ReadAllBytes(Path.Combine(target, "CreateAIDocumentTables.sql")), Is.EqualTo(before));
    }

    [TestCase("1", "")]
    [TestCase("02", "--skip-azure")]
    [TestCase("3", "--rotate")]
    [TestCase("9", "--help")]
    public async Task Menu_routes_to_existing_commands(string choice, string option)
    {
        var console = new ConsoleStub(choice == "3" ? ["3", "REPLACE", "", "0"] : [choice, "", "0"]);
        var calls = new List<string[]>();

        Assert.That(await DevSetupRunner.Start([], new NoMachineEnvironment(true), console,
            args => { calls.Add(args); return Task.FromResult(0); }), Is.Zero);

        Assert.That(calls.Single(), Is.EqualTo(option.Length == 0 ? Array.Empty<string>() : [option]));
        Assert.That(console.Lines, Does.Contain(DevSetupRunner.Purpose).And.Contain("Administrator: yes"));
        Assert.That(console.Lines, Does.Not.Contain("Press Enter to close"));
    }

    [Test]
    public async Task Export_choice_passes_output_folder_without_elevation()
    {
        var output = Path.Combine(folder, "output");
        var console = new ConsoleStub(["4", output, "", "0"]);
        var calls = new List<string[]>();

        Assert.That(await DevSetupRunner.Start([], new NoMachineEnvironment(false), console,
            args => { calls.Add(args); return Task.FromResult(0); }), Is.Zero);

        Assert.That(calls.Single(), Is.EqualTo(new[] { "--export-sql", output }));
        Assert.That(console.Prompts.Any(prompt => prompt.StartsWith("Output folder [", StringComparison.Ordinal)), Is.True);
        Assert.That(Directory.Exists(output), Is.False);
    }

    [Test]
    public async Task Redirected_input_shows_help_without_reading_or_pausing()
    {
        var console = new ConsoleStub([]) { IsInputRedirected = true };
        var environment = new NoMachineEnvironment(false, pause: true);

        Assert.That(await DevSetupRunner.Start([], environment, console), Is.Zero);

        Assert.That(console.Lines.Single(), Is.EqualTo(DevSetupRunner.Help));
        Assert.That(console.Lines.Single(), Does.StartWith(DevSetupRunner.Purpose));
        Assert.That(console.Reads, Is.Zero);
        Assert.That(environment.PauseChecks, Is.Zero);
    }

    [Test]
    public async Task Direct_arguments_pass_through_without_showing_menu()
    {
        var console = new ConsoleStub([]);
        string[] args = ["--skip-azure", "--yes"];
        var seen = Array.Empty<string>();

        Assert.That(await DevSetupRunner.Start(args, new NoMachineEnvironment(false), console,
            values => { seen = values; return Task.FromResult(3); }), Is.EqualTo(3));

        Assert.That(seen, Is.EqualTo(args));
        Assert.That(console.Lines, Is.Empty);
        Assert.That(console.Reads, Is.Zero);
    }

    [TestCase("1")]
    [TestCase("2")]
    [TestCase("3")]
    public async Task Unelevated_setup_actions_are_rejected_before_their_prompts(string choice)
    {
        var console = new ConsoleStub([choice, "0"]);
        Assert.That(await DevSetupRunner.Start([], new NoMachineEnvironment(false), console,
            _ => throw new AssertionException("No command expected")), Is.Zero);

        Assert.That(console.Prompts, Is.EqualTo(new[] { "Choice: ", "Choice: " }));
        Assert.That(console.Lines.Count(line => line.StartsWith("Administrator: no -", StringComparison.Ordinal)), Is.EqualTo(2));
        Assert.That(console.Lines, Does.Not.Contain("Action ended with exit code 2."));
    }

    [Test]
    public async Task Incorrect_replace_token_does_not_run_the_command()
    {
        var console = new ConsoleStub(["3", "replace", "", "0"]);
        Assert.That(await DevSetupRunner.Start([], new NoMachineEnvironment(true), console,
            _ => throw new AssertionException("No command expected")), Is.Zero);

        Assert.That(console.Prompts, Does.Contain("Type REPLACE to continue: "));
        Assert.That(console.Lines, Does.Contain("Cancelled. No further steps were run."));
        Assert.That(console.Lines, Does.Not.Contain("Action ended with exit code 2."));
    }

    [Test]
    public async Task Invalid_input_and_failed_actions_return_to_the_menu_until_end_of_input()
    {
        var console = new ConsoleStub(["invalid", "09", ""]);
        var calls = new List<string[]>();
        var environment = new NoMachineEnvironment(true, pause: true);

        Assert.That(await DevSetupRunner.Start([], environment, console,
            args => { calls.Add(args); return Task.FromResult(2); }), Is.Zero);

        Assert.That(calls.Single(), Is.EqualTo(new[] { "--help" }));
        Assert.That(console.Lines, Does.Contain("Invalid choice. Try again.").And.Contain("Action ended with exit code 2."));
        Assert.That(console.Lines.Count(line => line == "Press Enter to return to the menu"), Is.EqualTo(1));
        Assert.That(console.Lines.Count(line => line == DevSetupRunner.Purpose), Is.EqualTo(2));
        Assert.That(environment.PauseChecks, Is.Zero);
    }

    [Test]
    public async Task Setup_menu_reoffers_accepted_folders_after_an_action_fails()
    {
        File.WriteAllText(Path.Combine(folder, "ISTDocAi.sln"), "");
        var properties = Path.Combine(folder, "ISTDocAi.UI", "ISTDocAi.UI.Server", "Properties");
        Directory.CreateDirectory(properties);
        File.WriteAllText(Path.Combine(properties, "launchSettings.json"), "{}");
        var kit = Path.Combine(folder, "Forwarding.MvcApp");
        Directory.CreateDirectory(kit);
        File.WriteAllText(Path.Combine(kit, "Web.config"), "<configuration><appSettings file='App_Data/docai.secrets.config'/></configuration>");
        var console = new ConsoleStub(["1", folder, folder, "", "1", "", "", "", "0"]);
        var environment = new NoMachineEnvironment(true, pause: true);

        Assert.That(await DevSetupRunner.Start([], environment, console), Is.Zero);

        Assert.That(console.Prompts, Does.Contain($"ISTDocAi folder (contains ISTDocAi.sln) [{folder}]: "));
        Assert.That(console.Prompts, Does.Contain($"Kit folder (ForwardingUniFreight.Solution or Forwarding.MvcApp) [{kit}]: "));
        Assert.That(console.Lines.Count(line => line == "Action ended with exit code 2."), Is.EqualTo(2));
        Assert.That(environment.PauseChecks, Is.Zero);
    }

    private sealed class NoMachineEnvironment(bool elevated, bool pause = false) : SetupEnvironment
    {
        public override bool Elevated => elevated;
        public int PauseChecks { get; private set; }
        public override bool PauseAtExit { get { PauseChecks++; return pause; } }
        public override string Account => throw new AssertionException("No machine access expected");
        public override ProcessResult Process(string executable, params string[] arguments) => throw new AssertionException("No process expected");
    }
    private sealed class ConsoleStub(string[] answers) : IInteractiveProvisionConsole
    {
        private readonly Queue<string> input = new(answers);
        public bool IsInputRedirected { get; init; }
        public int Reads { get; private set; }
        public List<string> Lines { get; } = [];
        public List<string> Prompts { get; } = [];
        public string? ReadLine() { Reads++; return input.TryDequeue(out var line) ? line : null; }
        public ConsoleKeyInfo ReadKey() => throw new AssertionException("No secret prompt expected");
        public void Write(string text) => Prompts.Add(text);
        public void WriteLine(string text) => Lines.Add(text);
        public void ReplaceInput(int echoedLength, string replacement)
        {
            Prompts.RemoveRange(Prompts.Count - echoedLength, echoedLength);
            if (replacement.Length > 0) Prompts.Add(replacement);
        }
    }
}
