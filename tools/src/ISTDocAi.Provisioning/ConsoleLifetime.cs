using System.Runtime.InteropServices;

namespace ISTDocAi.Provisioning;

public static class ConsoleLifetime
{
    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    public static Task<int> Run(string[] args, bool kit, IProvisionConsole console, ServerEnvironment? environment = null)
    {
        var server = environment ?? new ServerEnvironment();
        var guided = new GuidedConsole(console);
        return Run(args, kit, guided, () => kit ? IisDiscovery.IsElevated() : server.Elevated,
            (values, fromMenu) => kit ? ProvisionRunner.Run(values, true, guided) : ServerSetupRunner.Execute(values, server, guided, fromMenu),
            () => OperatingSystem.IsWindows() && GetConsoleProcessList(new uint[2], 2) == 1);
    }

    public static async Task<int> Run(string[] args, bool kit, IProvisionConsole console,
        Func<bool> elevated, Func<string[], bool, Task<int>> command, Func<bool> alone)
    {
        if (SetupMenu.ShouldStart(args, console))
        {
            var menu = kit ? SetupToolMenus.Kit(console, elevated()) : SetupToolMenus.Server(console, elevated());
            return await menu.Run(values => command(values, true));
        }

        var pause = args.Length != 0 && alone();
        try { return await command(args.Length == 0 ? ["--help"] : args, false); }
        finally { SetupFlow.Flush(console); Pause(pause, console); }
    }

    public static void Pause(bool alone, IProvisionConsole console)
    {
        if (!alone) return;
        console.WriteLine("Press Enter to close");
        console.ReadLine();
    }
}

internal static class SetupToolMenus
{
    public const string KitPurpose = "Connects one customer's kit site to the DocAi service. Run it on the customer's kit server.";
    public const string ServerPurpose = "Installs and maintains the DocAi service on the IST server (IIS).";

    private const string KitSteps = """
        Steps in order
        1. Stop the kit site, run 1, then start the site again.
        2. Run 2 and send the pairing code privately to the DocAi administrator.
        3. Wait for ServerSetup "Register a customer" to finish, then wait one more minute.
        4. Run 3, then upload one B/L with Extract with AI to confirm.
        """;

    private const string ServerSteps = """
        Steps in order
        1. On the build computer (source code and .NET SDK), run 1.
           No identity PFX yet? Run c first. It needs an Azure administrator account.
           Copy the package folder and the identity PFX to the server.
        2. On the server, run 2, then 4 to check the service and its AI models.
        3. Run 3 with the pairing code from KitSetup, once for every customer.
        """;

    public static SetupMenu Kit(IProvisionConsole console, bool elevated)
    {
        string? folder = null, account = null;
        string[] KitCommand(string command) => folder is null ? [command] : [command, "--path", folder, "--pool-account", account!];
        string[] DatabaseCommand() => folder is null ? ["database"] : ["database", "--path", folder];

        string[]? ChooseFolder()
        {
            var chosenFolder = CliPrompts.Ask(console, "Kit folder (leave blank to clear)").Trim().Trim('"');
            if (chosenFolder.Length == 0) { folder = account = null; return null; }
            if (!Path.IsPathFullyQualified(chosenFolder)) throw new CliRefusal("Use an absolute kit folder.");
            var chosenAccount = Codes.Text(CliPrompts.Ask(console, "Pool account").Trim(), "pool account", 256);
            folder = chosenFolder;
            account = chosenAccount;
            return null;
        }

        return new SetupMenu(console, "ISTDocAi KitSetup", KitPurpose, KitSteps,
        [
            SetupFlow.Item(SetupRoute.KitDatabase, DatabaseCommand),
            SetupFlow.Item(SetupRoute.KitPrepare, () => KitCommand("prepare")),
            SetupFlow.Item(SetupRoute.KitActivate, () => KitCommand("activate")),
            SetupFlow.Item(SetupRoute.KitStatus, () => KitCommand("status")),
            SetupFlow.Item(SetupRoute.KitPairing, () => KitCommand("pairing")),
            SetupFlow.Item(SetupRoute.KitCancel, () => KitCommand("cancel")),
            SetupFlow.Item(SetupRoute.KitExport, () => SetupMenu.ExportArguments(console, "KitSetup")),
            SetupFlow.Item(SetupRoute.KitTrust, () => KitCommand("trust-certificate")),
            new("c", "Choose the kit folder by hand (only when IIS does not list the site)", false, ChooseFolder),
            new("9", "Show all commands", false, () => ["--help"])
        ], elevated, () => folder is null ? null : "Kit folder: " + folder + Environment.NewLine + "Pool account: " + account);
    }

    public static SetupMenu Server(IProvisionConsole console, bool elevated) => new(console, "ISTDocAi ServerSetup", ServerPurpose, ServerSteps,
    [
        SetupFlow.Item(SetupRoute.ServerPackage, () => ["package"]),
        SetupFlow.Item(SetupRoute.ServerInstall, () => ["install"]),
        SetupFlow.Item(SetupRoute.ServerApply, () => ["apply"]),
        SetupFlow.Item(SetupRoute.ServerCheck, () => ["check"]),
        SetupFlow.Item(SetupRoute.ServerStatus, () => ["status"]),
        SetupFlow.Item(SetupRoute.ServerUpdate, () => ["update"]),
        SetupFlow.Item(SetupRoute.ServerRenew, () => ["identity-renew"]),
        SetupFlow.Item(SetupRoute.ServerExport, () => SetupMenu.ExportArguments(console, "ServerSetup")),
        SetupFlow.Item(SetupRoute.ServerRemove, () => ["remove"]),
        SetupFlow.Item(SetupRoute.ServerCertificate, () => ["azure", "identity"]),
        new("h", "Show all commands", false, () => ["--help"])
    ], elevated);
}
