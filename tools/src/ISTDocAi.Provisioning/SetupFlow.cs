namespace ISTDocAi.Provisioning;

public enum SetupRoute
{
    KitDatabase, KitPrepare, KitActivate, KitStatus, KitPairing, KitCancel, KitExport,
    ServerPackage, ServerInstall, ServerApply, ServerCheck, ServerStatus, ServerUpdate, ServerRenew, ServerExport, ServerRemove, ServerCertificate,
    DevSetup, DevSkipAzure, DevRotate, DevExport,
    KitTrust
}

public enum SetupOutcome
{
    KitTablesReady, KitTablesExported, KitPrepared, KitPreparedStatus, KitActive, KitActivationComplete, KitRecycleNeeded,
    KitAwaitingRegistration, KitUnreachable, KitCancelled, KitNotProvisioned, KitUnknownState,
    ServerNotInstalled, ServerPackageBuilt, ServerLoginExported, ServerLoginDba, ServerInstalled, ServerHealthy, ServerHealthyWithCustomer,
    ServerRegistered, ServerRegistrationPending, ServerStatusShown, ServerUpdated, ServerRenewed,
    DevDatabaseMissing, DevComplete, DevWithoutAzure,
    OperatorServerIdentityCreated, OperatorDeveloperIdentityCreated, OperatorIdentityRenewed,
    KitCertificateTrusted, KitCertificateTrustNeeded
}

public sealed record SetupStep(SetupRoute Route, string Tool, string Choice, string Label, bool RequiresAdministrator, string Command)
{
    public string Name => Choice + ") " + Label;
    public string NameWithCommand => Command.Length == 0 || Label.Contains("(" + Command, StringComparison.Ordinal) ? Name : Name + "  (command: " + Command + ")";
}

// Holds the next step back until the caller has printed the exit code, so it is the last thing on the screen.
internal sealed class GuidedConsole(IProvisionConsole inner) : IInteractiveProvisionConsole
{
    private IReadOnlyList<string>? guidance;
    public bool HasGuidance => guidance is not null;
    public bool IsInputRedirected => inner is IInteractiveProvisionConsole input ? input.IsInputRedirected : Console.IsInputRedirected;
    public bool IsOutputRedirected => inner is IInteractiveProvisionConsole output && output.IsOutputRedirected;
    public string? ReadLine() => inner.ReadLine();
    public ConsoleKeyInfo ReadKey() => inner.ReadKey();
    public void Write(string text) => inner.Write(text);
    public void WriteLine(string text) => inner.WriteLine(text);
    public int EchoInput(char character) => inner.EchoInput(character);
    public void ReplaceInput(int echoedLength, string replacement) => inner.ReplaceInput(echoedLength, replacement);
    public void Set(IReadOnlyList<string> lines) => guidance = lines;
    public void Flush()
    {
        var lines = guidance;
        guidance = null;
        foreach (var line in lines ?? []) inner.WriteLine(line);
    }
}

// One table for the menus and the next-step texts: a number in a text can never differ from the menu.
public static class SetupFlow
{
    public const string KitTool = "ISTDocAi.KitSetup.exe";
    public const string ServerTool = "ISTDocAi.ServerSetup.exe";
    public const string DevTool = "ISTDocAi.DevSetup.exe";
    public const string RemoveOldCertificate = "3) Remove old Azure certificate";
    public const string AzureInfrastructure = "4) Azure infrastructure";

    private const int Width = 100;
    private const string Here = "this computer";
    private const string KitServer = "the customer's kit server";
    private const string DocAiServer = "the DocAi server";
    private const string KitTest = "in the kit open Operations > Houses > Extract with AI, upload one B/L and confirm that the result returns.";

    public static readonly IReadOnlyList<SetupStep> Steps =
    [
        new(SetupRoute.KitDatabase, KitTool, "1", "Create the AI tables in the company database", false, "database"),
        new(SetupRoute.KitPrepare, KitTool, "2", "Prepare and get the pairing code", true, "prepare"),
        new(SetupRoute.KitActivate, KitTool, "3", "Activate", true, "activate"),
        new(SetupRoute.KitStatus, KitTool, "4", "Status", false, "status"),
        new(SetupRoute.KitPairing, KitTool, "5", "Show the pairing code again", true, "pairing"),
        new(SetupRoute.KitCancel, KitTool, "6", "Cancel a prepared setup (before Activate only)", true, "cancel"),
        new(SetupRoute.KitExport, KitTool, "7", "Export the tables SQL for the DBA (instead of 1)", false, "--export-sql"),
        new(SetupRoute.KitTrust, KitTool, "8", "Trust the DocAi HTTPS certificate (self-signed DocAi certificate only)", true, "trust-certificate"),
        new(SetupRoute.ServerPackage, ServerTool, "1", "Build the install package (the folder you copy to the server)", false, "package"),
        new(SetupRoute.ServerInstall, ServerTool, "2", "Install", true, "install"),
        new(SetupRoute.ServerApply, ServerTool, "3", "Register a customer (apply)", true, "apply"),
        new(SetupRoute.ServerCheck, ServerTool, "4", "Health check", true, "check"),
        new(SetupRoute.ServerStatus, ServerTool, "5", "Status", true, "status"),
        new(SetupRoute.ServerUpdate, ServerTool, "6", "Update to a new version (needs a new package from 1)", true, "update"),
        new(SetupRoute.ServerRenew, ServerTool, "7", "Renew the Azure identity certificate", true, "identity-renew"),
        new(SetupRoute.ServerExport, ServerTool, "8", "Export the app login SQL for the DBA", false, "--export-sql"),
        new(SetupRoute.ServerRemove, ServerTool, "9", "Remove the service", true, "remove"),
        new(SetupRoute.ServerCertificate, ServerTool, "c", "Create or renew the Azure certificate (PFX)", false, "azure identity"),
        new(SetupRoute.DevSetup, DevTool, "1", "Set up this computer (safe to run again)", true, ""),
        new(SetupRoute.DevSkipAzure, DevTool, "2", "Set up without the Azure certificate (--skip-azure)", true, "--skip-azure"),
        new(SetupRoute.DevRotate, DevTool, "3", "Replace the saved credentials (--rotate, only when setup reports inconsistent credentials)", true, "--rotate"),
        new(SetupRoute.DevExport, DevTool, "4", "Export the SQL scripts", false, "--export-sql")
    ];

    public static SetupStep Step(SetupRoute route) => Steps.Single(step => step.Route == route);

    public static SetupMenuItem Item(SetupRoute route, Func<string[]?> arguments)
    {
        var step = Step(route);
        return new(step.Choice, step.Label, step.RequiresAdministrator, arguments);
    }

    // Null means the arguments do not name one step (help or an unknown command), so nothing is suggested.
    public static SetupRoute? Match(string tool, string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h")) return null;
        if (tool == DevTool)
            return args.Contains("--export-sql") ? SetupRoute.DevExport : args.Contains("--rotate") ? SetupRoute.DevRotate :
                args.Contains("--skip-azure") ? SetupRoute.DevSkipAzure : SetupRoute.DevSetup;
        return args.Length == 0 ? null : Steps.FirstOrDefault(step => step.Tool == tool && step.Command.Split(' ')[0] == args[0])?.Route;
    }

    public static async Task<int> Track(IProvisionConsole console, SetupRoute? route, Func<IProvisionConsole, Task<int>> action)
    {
        var guided = console as GuidedConsole ?? new GuidedConsole(console);
        var result = await action(guided);
        if (result != 0 && route is { } step && !guided.HasGuidance)
            guided.Set(Sentence(result == 3 ? "Cancelled. When you are ready, run" : "After fixing the problem above, run again", step));
        // A shared console belongs to the menu or the launcher, which prints the exit code first.
        if (!ReferenceEquals(guided, console)) guided.Flush();
        return result;
    }

    public static void Flush(IProvisionConsole console) => (console as GuidedConsole)?.Flush();

    // For an outcome that leaves nothing to do: it also stops the general "run again" advice.
    public static void Nothing(IProvisionConsole console) => Put(console, []);

    public static void Unchanged(IProvisionConsole console, SetupRoute route) => Put(console, Sentence("Nothing was changed. When you are ready, run", route));

    public static void Show(IProvisionConsole console, SetupOutcome outcome, SetupRoute? current = null) => Put(console, Text(outcome, current));

    private static void Put(IProvisionConsole console, IReadOnlyList<string> lines)
    {
        if (console is GuidedConsole guided) { guided.Set(lines); return; }
        foreach (var line in lines) console.WriteLine(line);
    }

    public static IReadOnlyList<string> Text(SetupOutcome outcome, SetupRoute? current = null) => outcome switch
    {
        SetupOutcome.KitTablesReady => Next(SetupRoute.KitPrepare, Here, first: "start the kit site again in IIS Manager."),
        SetupOutcome.KitTablesExported => Next(SetupRoute.KitPrepare, Here,
            first: "stop the kit site. The DBA sets ProductCode and TenantCode in the script and runs it on the company database. Then start the site again."),
        SetupOutcome.KitPrepared => Next(SetupRoute.ServerApply, DocAiServer, bring: "the pairing code shown above. Protect it like a password."),
        SetupOutcome.KitPreparedStatus => Next(SetupRoute.ServerApply, DocAiServer,
            bring: "the pairing code. To print it here: " + Step(SetupRoute.KitPairing).Name + ".",
            then: "wait one minute and run KitSetup " + Step(SetupRoute.KitActivate).Name + " here."),
        SetupOutcome.KitActive => Complete("This kit is already active. Nothing else to run."),
        SetupOutcome.KitActivationComplete => Complete("The kit is connected to DocAi for this customer.", ("Check", KitTest)),
        SetupOutcome.KitRecycleNeeded => Block("NEXT STEP", ("First", "recycle the kit's application pool in IIS Manager. Until then the kit keeps the old settings."), ("Check", KitTest)),
        SetupOutcome.KitAwaitingRegistration => Next(SetupRoute.KitActivate, Here,
            first: "check on the DocAi server that ServerSetup " + Step(SetupRoute.ServerApply).Name + " finished and its SQL was run. Then wait one minute."),
        SetupOutcome.KitUnreachable => Next(SetupRoute.KitActivate, Here,
            first: "check that the DocAi service is running, and that this server can open its address and trusts its HTTPS certificate."),
        SetupOutcome.KitCertificateTrustNeeded => Next(SetupRoute.KitTrust, Here, first: "compare thumbprints first using ServerSetup > " + Step(SetupRoute.ServerCheck).Name + "."),
        SetupOutcome.KitCertificateTrusted => current == SetupRoute.KitActivate
            ? Next(SetupRoute.KitActivate, Here)
            : Next(SetupRoute.KitStatus, Here, first: "open AI Usage in the kit, or check the connection here."),
        SetupOutcome.KitCancelled => Next(SetupRoute.KitPrepare, Here, note: "only if you want to start the setup again."),
        SetupOutcome.KitNotProvisioned => Next(SetupRoute.KitDatabase, Here,
            then: "if the AI tables already exist, go directly to " + Step(SetupRoute.KitPrepare).Name + "."),
        SetupOutcome.KitUnknownState => Block("NEXT STEP",
            ("", "None here. This kit has AI settings that KitSetup did not create (manual or developer setup), and Prepare refuses to replace them.")),
        SetupOutcome.ServerNotInstalled => Next(SetupRoute.ServerInstall, Here, note: "this tool does not manage a service that was installed by hand."),
        SetupOutcome.ServerPackageBuilt => Next(SetupRoute.ServerInstall, DocAiServer,
            first: "copy the whole package folder and the identity PFX file to the DocAi server. Send the PFX password separately.",
            tool: ServerTool + " inside the copied folder",
            then: "if the service is already installed there, choose " + Step(SetupRoute.ServerUpdate).Name + " instead."),
        SetupOutcome.ServerLoginExported => Next(SetupRoute.ServerInstall, DocAiServer,
            first: "the DBA fills in the app login in the exported template and runs it on the SQL Server.",
            then: "answer 2 (DBA already ran it) at the App-login SQL question."),
        SetupOutcome.ServerLoginDba => Next(SetupRoute.ServerInstall, Here,
            first: "the DBA runs app-login.sql (in the package's sql folder) on the SQL Server. For a SQL login, use the same password you enter in Install.",
            then: "answer 2 (DBA already ran it) at the App-login SQL question. Install continues where it stopped."),
        SetupOutcome.ServerInstalled or SetupOutcome.ServerStatusShown or SetupOutcome.ServerUpdated => Next(SetupRoute.ServerCheck, Here),
        SetupOutcome.ServerHealthy => Next(SetupRoute.KitDatabase, KitServer),
        SetupOutcome.ServerHealthyWithCustomer => Complete("The DocAi service is healthy.",
            ("Waiting customer", "run KitSetup " + Step(SetupRoute.KitActivate).Name + " on that customer's kit server."),
            ("New customer", "run KitSetup " + Step(SetupRoute.KitDatabase).Name + " on that customer's kit server.")),
        SetupOutcome.ServerRegistered => Next(SetupRoute.KitActivate, KitServer, first: "wait one minute."),
        SetupOutcome.ServerRegistrationPending => Next(SetupRoute.KitActivate, KitServer,
            first: "the DBA runs this SQL file on the DocAi database, after the service has created it. Then wait one minute."),
        SetupOutcome.ServerRenewed => Next(SetupRoute.ServerCheck, Here,
            then: "test one extraction. If it works, use OperatorTool > Setup & administration > " + RemoveOldCertificate + "."),
        SetupOutcome.DevDatabaseMissing => Next(current ?? SetupRoute.DevSetup, Here,
            first: "start ISTDocAi once from Visual Studio (profile ISTDocAiLocal), wait one minute so it creates its database and AI models, then close it."),
        SetupOutcome.DevComplete => Complete("This computer is ready.",
            ("Check", "start ISTDocAi and the kit from Visual Studio. " + char.ToUpperInvariant(KitTest[0]) + KitTest[1..])),
        SetupOutcome.DevWithoutAzure => Next(SetupRoute.DevSetup, Here,
            first: "get the identity PFX file and its password. Extraction does not work without the Azure certificate."),
        SetupOutcome.OperatorServerIdentityCreated => Next(SetupRoute.ServerPackage, "the build computer (source code and .NET SDK)",
            first: "a new identity has no Azure access. Run OperatorTool > Setup & administration > " + AzureInfrastructure + " for it. Keep its outputs JSON.",
            bring: "the identity JSON shown above and the outputs JSON. Keep the PFX file for the server."),
        SetupOutcome.OperatorDeveloperIdentityCreated => Next(SetupRoute.DevSetup, "each developer's computer",
            bring: "the PFX and JSON files shown above. Send the PFX password separately."),
        SetupOutcome.OperatorIdentityRenewed => Next(SetupRoute.ServerRenew, DocAiServer,
            bring: "the new PFX and JSON files shown above. Send the PFX password separately.",
            then: "keep the old certificate until the health check and one extraction succeed."),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    private static IReadOnlyList<string> Next(SetupRoute route, string place, string? first = null, string? bring = null, string? then = null, string? note = null, string? tool = null)
    {
        var step = Step(route);
        return Block("NEXT STEP", ("First", first), ("Where", place + (step.RequiresAdministrator ? " (administrator)" : "")),
            ("Tool", tool ?? step.Tool), ("Choose", step.NameWithCommand), ("Bring", bring), ("Then", then), ("Note", note));
    }

    private static IReadOnlyList<string> Complete(string achieved, params (string Key, string? Value)[] rows) => Block("SETUP COMPLETE", [("", achieved), .. rows]);

    private static IReadOnlyList<string> Sentence(string text, SetupRoute route) => Block("NEXT STEP", ("", text + ": " + Step(route).NameWithCommand));

    private static IReadOnlyList<string> Block(string title, params (string Key, string? Value)[] rows)
    {
        var lines = new List<string> { "", title };
        foreach (var (key, value) in rows)
        {
            if (value is null) continue;
            var line = key.Length == 0 ? "  " : ("  " + key + ":").PadRight(10);
            if (key.Length > 6) line += " ";
            var indent = new string(' ', key.Length == 0 ? 2 : 10);
            var empty = true;
            foreach (var word in value.Split(' '))
            {
                if (!empty && line.Length + 1 + word.Length > Width) { lines.Add(line); line = indent; empty = true; }
                line += (empty ? "" : " ") + word;
                empty = false;
            }
            lines.Add(line);
        }
        return lines;
    }
}
