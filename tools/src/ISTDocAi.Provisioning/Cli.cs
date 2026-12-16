using System.Text;
using System.Globalization;

namespace ISTDocAi.Provisioning;

public sealed class CliRefusal(string message) : Exception(message);
public sealed class CliEnvironment(string message) : Exception(message);
public sealed class CliCancelled : Exception;

public sealed record CliArguments(string Command, IReadOnlyDictionary<string, string> Values, bool Yes, bool Help)
{
    public bool Remove { get; init; }
    public string? Get(string name) => Values.GetValueOrDefault(name);
    public static CliArguments Parse(string[] args, bool kit)
    {
        var command = args.FirstOrDefault() ?? "--help";
        if (command is "--help" or "-h")
        {
            if (args.Length > 1) throw new CliRefusal("Unknown arguments. Run --help.");
            return new("", new Dictionary<string, string>(), false, true);
        }
        var commands = kit ? new[] { "prepare", "activate", "status", "cancel", "pairing", "database", "trust-certificate" } : ["apply", "status"];
        if (!commands.Contains(command)) throw new CliRefusal("Unknown command. Run --help.");
        var allowed = new List<string> { "site", "path", "pool-account" };
        if (command == "prepare") allowed.AddRange(["product", "tenant", "name", "callback-url", "docai-url"]);
        if (command == "database") allowed.AddRange(["product", "tenant", "sql-server", "database", "sql-user", "connection-string"]);
        if (command == "apply") allowed.AddRange(["pages", "operator", "note", "out"]);
        if (command == "trust-certificate") allowed.Add("thumbprint");
        var values = new Dictionary<string, string>(); bool yes = false, help = false, remove = false, trust = false;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == "--yes" && !yes) { yes = true; continue; }
            if (args[i] == "--help" && !help) { help = true; continue; }
            if (args[i] == "--remove" && command == "trust-certificate" && !remove) { remove = true; continue; }
            if (args[i] == "--trust-server-certificate" && command == "database" && !trust) { trust = true; continue; }
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || !allowed.Contains(args[i][2..]) || i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new CliRefusal("Unknown or incomplete argument. Run --help.");
            var key = args[i][2..];
            if (!values.TryAdd(key, args[++i])) throw new CliRefusal("Duplicate argument. Run --help.");
        }
        if (values.ContainsKey("connection-string") && (trust || values.ContainsKey("sql-server") || values.ContainsKey("database") || values.ContainsKey("sql-user")))
            throw new CliRefusal("Use --connection-string or the separate SQL options, not both.");
        if (trust) throw new CliRefusal("Unknown or incomplete argument. Run --help.");
        if (command != "database" && (values.ContainsKey("path") != values.ContainsKey("pool-account") || values.ContainsKey("path") && values.ContainsKey("site")))
            throw new CliRefusal("Use --site OR --path together with --pool-account.");
        return new(command, values, yes, help) { Remove = remove };
    }
}

public interface IProvisionConsole
{
    string? ReadLine();
    ConsoleKeyInfo ReadKey();
    void Write(string text);
    void WriteLine(string text);
    int EchoInput(char character)
    {
        Write(character.ToString());
        return 1;
    }
    void ReplaceInput(int echoedLength, string replacement);
}
public interface IInteractiveProvisionConsole : IProvisionConsole
{
    bool IsInputRedirected { get; }
    bool IsOutputRedirected => false;
}
public sealed class ProvisionConsole : IInteractiveProvisionConsole
{
    public bool IsInputRedirected => Console.IsInputRedirected;
    public bool IsOutputRedirected => Console.IsOutputRedirected;
    public string? ReadLine() => Console.ReadLine();
    public ConsoleKeyInfo ReadKey() => Console.ReadKey(true);
    public void Write(string text) => Console.Write(text);
    public void WriteLine(string text) => Console.WriteLine(text);

    public int EchoInput(char character)
    {
        var writing = false;
        try
        {
            var width = Console.BufferWidth;
            var cursor = Console.GetCursorPosition();
            writing = true;
            return WriteInputCharacter(character, width, ref cursor);
        }
        catch (IOException)
        {
            return writing ? 1 : 0;
        }
    }

    public void ReplaceInput(int echoedLength, string replacement)
    {
        if (!IsOutputRedirected)
        {
            try
            {
                var width = Console.BufferWidth;
                var (left, top) = Console.GetCursorPosition();
                var start = InputStart(left, top, width, echoedLength);
                var visibleLength = top * width + left - start;
                var cursor = (Left: start % width, Top: start / width);
                Console.SetCursorPosition(cursor.Left, cursor.Top);
                var replacementLength = 0;
                foreach (var character in replacement)
                    replacementLength += WriteInputCharacter(character, width, ref cursor);

                var padding = visibleLength - replacementLength;
                if (padding > 0)
                {
                    Console.Write(new string(' ', padding));
                    var (endLeft, endTop) = Console.GetCursorPosition();
                    var end = InputStart(endLeft, endTop, width, padding);
                    Console.SetCursorPosition(end % width, end / width);
                }
                return;
            }
            catch (IOException)
            {
                // A host can be unable to move the cursor even when stdout is not redirected.
            }
        }

        Console.WriteLine();
        Console.Write(replacement);
    }

    private static int WriteInputCharacter(char character, int width, ref (int Left, int Top) cursor)
    {
        Console.Write(character);
        var next = Console.GetCursorPosition();
        var advance = InputAdvance(cursor, next, width);
        cursor = next;
        return advance;
    }

    // A single character that scrolls the buffer advances across the last row.
    internal static int InputAdvance((int Left, int Top) cursor, (int Left, int Top) next, int width)
    {
        var advance = (next.Top - cursor.Top) * width + next.Left - cursor.Left;
        return advance < 0 ? advance + width : advance;
    }

    // Use the live cursor because writing the input may have scrolled the buffer.
    internal static int InputStart(int left, int top, int width, int echoedLength) =>
        Math.Max(0, top * width + left - echoedLength);
}
public static class CliPrompts
{
    public static string Ask(IProvisionConsole console, string label, string? fallback = null)
    {
        console.Write(label + (fallback is null ? ": " : $" [{fallback}]: "));
        var input = console.ReadLine() ?? throw new CliCancelled();
        return input.Length == 0 ? fallback ?? "" : input;
    }
    public static void Confirm(IProvisionConsole console, bool yes)
    {
        if (!yes && !string.Equals(Ask(console, "Continue? yes/no", "no"), "yes", StringComparison.OrdinalIgnoreCase)) throw new CliCancelled();
    }
    public static string Hidden(IProvisionConsole console) => Secret(console, false);

    // Readable while typing. Enter replaces it with stars, so it stays out of the window history and screenshots.
    public static string Password(IProvisionConsole console, string label)
    {
        console.Write(label + " (visible while you type): ");
        return Secret(console, true);
    }

    public static string ConnectionString(IProvisionConsole console, string label)
    {
        var echo = console is not IInteractiveProvisionConsole { IsOutputRedirected: true };
        console.Write(label + (echo ? " (visible while you type): " : ": "));
        var buffer = new StringBuilder();
        var cellWidths = new List<int>();
        var echoedLength = 0;
        while (true)
        {
            var key = console.ReadKey();
            if (key.Key is ConsoleKey.Enter or ConsoleKey.Escape)
            {
                var input = buffer.ToString();
                var accepted = key.Key == ConsoleKey.Enter;
                console.ReplaceInput(echoedLength, accepted ? ServerConnectionString.MaskPassword(input) : "");
                console.WriteLine("");
                if (!accepted) throw new CliCancelled();
                if (string.IsNullOrWhiteSpace(input)) throw new CliRefusal("Paste a connection string or choose 1.");
                return input;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length == 0) continue;
                buffer.Length--;
                if (!echo) continue;
                var width = cellWidths[^1];
                cellWidths.RemoveAt(cellWidths.Count - 1);
                echoedLength -= width;
                if (width > 0) console.ReplaceInput(width, "");
            }
            else if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
                if (!echo) continue;
                var width = console.EchoInput(key.KeyChar);
                cellWidths.Add(width);
                echoedLength += width;
            }
        }
    }

    private static string Secret(IProvisionConsole console, bool visible)
    {
        // A backspace cannot return to the previous console line, so a very long password shows stars at its end.
        const int readable = 60;
        const string erase = "\b \b";
        var buffer = new StringBuilder();
        while (true)
        {
            var key = console.ReadKey();
            if (key.Key is ConsoleKey.Enter or ConsoleKey.Escape)
            {
                if (visible && buffer.Length > 0) console.Write(string.Concat(Enumerable.Repeat(erase, buffer.Length)) + "********");
                console.WriteLine("");
                return key.Key == ConsoleKey.Enter ? buffer.ToString() : throw new CliCancelled();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length == 0) continue;
                buffer.Length--;
                if (visible) console.Write(erase);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                if (buffer.Length >= 17000) throw new CliRefusal("Pairing code is too long. Paste it again.");
                buffer.Append(key.KeyChar);
                if (visible) console.Write(buffer.Length > readable ? "*" : key.KeyChar.ToString());
            }
        }
    }
}
public sealed record SetupMenuItem(string Choice, string Label, bool RequiresAdministrator, Func<string[]?> BuildArguments);

public sealed class SetupMenu(IProvisionConsole console, string title, string purpose, string steps,
    IReadOnlyList<SetupMenuItem> items, bool elevated, Func<string?>? details = null)
{
    private const string NotAdministrator = "Administrator: no - choices marked * need it.\nClose this window, right-click the exe and choose Run as administrator.";

    public static bool ShouldStart(string[] args, IProvisionConsole console) =>
        args.Length == 0 && !(console is IInteractiveProvisionConsole input ? input.IsInputRedirected : Console.IsInputRedirected);

    public static string[] ExportArguments(IProvisionConsole console, string tool)
    {
        var name = tool + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "ISTDocAi", "sql", name);
        var folder = CliPrompts.Ask(console, "Output folder", fallback);
        return ["--export-sql", Path.GetFullPath(folder.Trim().Trim('"'))];
    }

    public async Task<int> Run(Func<string[], Task<int>> command)
    {
        while (true)
        {
            console.WriteLine(title);
            console.WriteLine(purpose);
            console.WriteLine(steps);
            console.WriteLine(elevated ? "Administrator: yes" : NotAdministrator);
            if (details?.Invoke() is { Length: > 0 } summary) console.WriteLine(summary);
            foreach (var item in items) console.WriteLine($"{item.Choice}) {item.Label}{(item.RequiresAdministrator ? " *" : "")}");
            console.WriteLine("0) Exit");
            if (Choose() is not { } selected) return 0;

            try
            {
                if (selected.BuildArguments() is { } arguments)
                {
                    var result = await command(arguments);
                    if (result != 0) console.WriteLine($"Action ended with exit code {result}.");
                }
            }
            catch (CliCancelled) { console.WriteLine("Cancelled. No further steps were run."); }
            catch (CliEnvironment error) { console.WriteLine(error.Message); console.WriteLine("Action ended with exit code 2."); }
            catch (CliRefusal error) { console.WriteLine(error.Message); console.WriteLine("Action ended with exit code 1."); }
            catch (Exception) { console.WriteLine("Action failed; details suppressed."); console.WriteLine("Action ended with exit code 2."); }
            SetupFlow.Flush(console);
            console.WriteLine("Press Enter to return to the menu");
            if (console.ReadLine() is null) return 0;
        }
    }

    // Asks again without reprinting the menu, so the reason stays visible. Null means exit.
    private SetupMenuItem? Choose()
    {
        while (true)
        {
            console.Write("Choice: ");
            var choice = console.ReadLine()?.Trim();
            if (choice is null) return null;
            if (int.TryParse(choice, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
                choice = number.ToString(CultureInfo.InvariantCulture);
            if (choice == "0") return null;
            var selected = items.FirstOrDefault(item => item.Choice.Equals(choice, StringComparison.OrdinalIgnoreCase));
            if (selected is null) console.WriteLine("Invalid choice. Try again.");
            else if (selected.RequiresAdministrator && !elevated) console.WriteLine(NotAdministrator);
            else return selected;
        }
    }
}

public static class ProvisionHelp
{
    public const string Kit = SetupToolMenus.KitPurpose + "\n\n" + """
        ISTDocAi.KitSetup.exe database [--path FOLDER] [--product P] [--tenant T]
          [--connection-string "..." | [--sql-server SERVER] [--database NAME] [--sql-user NAME]] [--yes] [--help]
        ISTDocAi.KitSetup.exe --export-sql FOLDER
        ISTDocAi.KitSetup.exe prepare [--site NAME | --path FOLDER --pool-account ACCOUNT]
          [--product P] [--tenant T] [--name N] [--callback-url URL] [--docai-url URL] [--yes] [--help]
        ISTDocAi.KitSetup.exe activate|status|cancel|pairing [--site NAME | --path FOLDER --pool-account ACCOUNT] [--yes] [--help]
        ISTDocAi.KitSetup.exe trust-certificate [--site NAME | --path FOLDER --pool-account ACCOUNT]
          [--thumbprint SHA1HEX] [--remove] [--yes] [--help]
        prepare accepts bare domains or HTTPS URLs for the kit site address and DocAi URL.
        Pasted queries and fragments are discarded. The kit callback ends in /api/DocAi/Webhook.
        IIS supplies the kit application path unless a full callback is given. For a manual kit folder
        or the DocAi URL, interactive prepare asks before keeping a path. CLI values and --yes keep it.
        database defaults to the server, database and SQL login from Web.config, or your Windows login
        when the kit uses Windows authentication. --yes uses these defaults unless overridden.
        database warns when the selected server or database differs from Web.config.
        A different SQL login always prompts for its password, even with --yes. The password is never stored.
        At the database login prompt, choose paste a connection string to replace the server, database,
        login and transport options. Use --connection-string without a password on the command line.
        The tool tests pasted connections before confirmation. From the menu, you can paste again or cancel
        if the test fails. On the command line, a failed test exits with code 2.
        prepare, activate and status check whether this machine trusts the DocAi HTTPS certificate.
        trust-certificate (option 8) trusts an eligible self-signed DocAi HTTPS certificate for this machine.
        Compare its thumbprint with ServerSetup > 4) Health check before trusting it.
        To trust without a prompt, use --yes with the matching --thumbprint.
        --remove uses the thumbprint recorded by KitSetup. --yes skips removal confirmation.
        Help, database and --export-sql need no elevation.
        status works without elevation when the application files are readable. Use --path FOLDER with
        --pool-account ACCOUNT if IIS discovery needs elevation or the application is missing from the IIS list.
        prepare, activate, cancel, pairing and trust-certificate require an administrator terminal.
        --yes skips final confirmation for preparation, activation, cancellation and pairing.
        activate with --path requires manual app restart.
        Exit: 0 success; 1 invalid/refused; 2 environment; 3 cancelled.
        """;
    public const string Server = SetupToolMenus.ServerPurpose + "\n\n" + """
        ISTDocAi.ServerSetup.exe apply [--site NAME | --path FOLDER --pool-account ACCOUNT]
          [--pages N] [--operator X] [--note Y] [--out FOLDER] [--yes] [--help]
        ISTDocAi.ServerSetup.exe status [--site NAME | --path FOLDER --pool-account ACCOUNT] [--yes] [--help]
        Pairing code is requested with hidden input; never pass it on the command line.
        Help needs no elevation. apply requires an administrator terminal.
        status requires an administrator terminal. Use --path FOLDER with --pool-account ACCOUNT to select an application missing from the IIS list.
        --yes skips final confirmation only. --path requires manual app restart.
        Exit: 0 success; 1 invalid/refused; 2 environment; 3 cancelled.
        """;
}

