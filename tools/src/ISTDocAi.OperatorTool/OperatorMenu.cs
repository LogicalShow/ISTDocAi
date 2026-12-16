using System.Globalization;
using ISTDocAi.Provisioning;

namespace ISTDocAi.OperatorTool;

// Local extension keeps the shared provisioning console and other tools unchanged.
public interface IOperatorConsole : IProvisionConsole
{
    bool IsInputRedirected { get; }
}

public sealed partial class OperatorMenu(IProvisionConsole console)
{
    public Func<string, string, bool, Task<AzurePriceStatus>>? PriceStatusReader { get; init; }
    internal Func<string, string, bool> SqlProbe { get; init; } = SqlConnectionTest.Open;
    private AzurePriceStatus? priceStatus;
    private bool priceStatusDirty;
    private async Task RefreshPrices()
    {
        priceStatusDirty = false;
        try { priceStatus = await (PriceStatusReader ?? AzurePriceStatus.Read)(server!, database, TrustServerCertificate == true); }
        catch (Exception) { priceStatus = null; }
    }
    internal const string Purpose = """
        Daily work on the running DocAi service: customer pages and balance, reports, and AI models.
        OperatorTool does not install anything. No administrator terminal needed.
        """;
    internal const string Steps = """
        No fixed order. The tool asks for the SQL connection on first use.
        New model version: 4 > 2. A new server registers its first AI models by itself.
        """;
    public const string Text = "ISTDocAi Operator\n" + Purpose + "\n" + Steps + "\n\n" + """
        1) Pages & balance
        2) Customer reports
        3) IST reports
        4) Models
        5) Setup & administration (create or renew the Azure certificate PFX)
        9) Show all commands (command line)
        c) Change SQL connection
        0) Exit
        """;
    private string consumer = "";
    private string? server;
    private string database = "ISTDocAi";
    public bool? TrustServerCertificate { get; private set; }
    public static bool ShouldStart(string[] args, IProvisionConsole console) =>
        args.Length == 0 && !(console is IOperatorConsole input ? input.IsInputRedirected : Console.IsInputRedirected);

    public async Task<int> Run(Func<string[], Task<int>> command)
    {
        string? section = null;
        while (true)
        {
            if (section is null && server is not null)
            {
                if (priceStatusDirty) await RefreshPrices();
                if (priceStatus?.Banner() is { Length: > 0 } banner) console.WriteLine(banner);
            }
            console.WriteLine(section is null ? Text : Submenus[int.Parse(section) - 1]);
            console.Write("Choice: ");
            var choice = console.ReadLine()?.Trim();
            if (choice is null) return 0;
            if (section is not null)
            {
                if (!int.TryParse(choice, out var n) || n < 0 || n > new[] { 6, 6, 4, 9, 5 }[int.Parse(section) - 1])
                { console.WriteLine("Invalid choice. Try again."); continue; }
                choice = n.ToString(CultureInfo.InvariantCulture);
            }
            if (choice == "0") { if (section is null) return 0; section = null; continue; }
            if (section is null && choice is "1" or "2" or "3" or "4" or "5") { section = choice; continue; }
            if (section is null && choice is not ("9" or "c"))
            { console.WriteLine("Invalid choice. Try again."); continue; }
            try
            {
                if (section is null && choice == "c") Connection();
                else if (section == "4" && choice == "2") await Upgrade(command);
                else if (section == "4" && choice == "6") await ApplyReview(command);
                else
                {
                    var args = section is null ? new[] { "--help" } : await Build(section, choice);
                    if (args is not null)
                    {
                        var result = await command(args);
                        if (args is ["prices", "show", ..]) await RefreshPrices();
                        if (result != 0) console.WriteLine($"Action ended with exit code {result}.");
                    }
                }
            }
            catch (CliCancelled) { console.WriteLine("CANCELLED: No further action taken."); }
            catch (CliRefusal e) { console.WriteLine("REFUSED: " + e.Message); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { console.WriteLine("REFUSED: " + e.Message); }
            catch (Exception) { console.WriteLine("REFUSED: Menu action failed; details suppressed."); }
            console.WriteLine("Press Enter to return to the menu");
            if (console.ReadLine() is null) return 0;
        }
    }
    private void Connection()
    {
        var choice = CliPrompts.Ask(console, "SQL connection: 1) answer questions 2) paste connection string", "1").Trim();
        if (choice == "2")
        {
            PasteConnection();
            return;
        }
        if (choice != "1") throw new CliRefusal("Choose 1 or 2.");

        var nextServer = SqlNames.SqlServerName(Required("SQL Server", server));
        var nextDatabase = Required("Database", database);
        SqlRunner.ValidateNames(nextServer, nextDatabase);
        var trust = CliPrompts.Ask(console, "TrustServerCertificate? yes/no", TrustServerCertificate == true ? "yes" : "no").Equals("yes", StringComparison.OrdinalIgnoreCase);
        var sqlUser = CliPrompts.Ask(console, "SQL login (blank = my Windows login)");
        SqlLoginSession.Select(sqlUser, console);
        SetConnection(nextServer, nextDatabase, trust);
    }
    private void PasteConnection()
    {
        while (true)
        {
            var pasted = ServerConnectionString.Paste(console, "SQL connection string", OperatorArguments.ValidatePastedDatabase);
            var failure = SqlLoginSession.TestAndSelect(pasted, console, SqlProbe);
            if (failure is null)
            {
                SetConnection(pasted.Server, pasted.Database, pasted.TrustServerCertificate);
                return;
            }

            console.WriteLine(failure);
            var choice = CliPrompts.Ask(console, "SQL connection test failed: 1) paste again 2) cancel", "1").Trim();
            if (choice == "2") throw new CliCancelled();
            if (choice != "1") throw new CliRefusal("Choose 1 or 2.");
        }
    }
    private void SetConnection(string nextServer, string nextDatabase, bool trust)
    {
        priceStatusDirty = true;
        server = nextServer;
        database = nextDatabase;
        TrustServerCertificate = trust;
    }
    private string Required(string label, string? fallback = null)
    {
        while (true)
        {
            var value = CliPrompts.Ask(console, label, fallback);
            if (!string.IsNullOrWhiteSpace(value)) return value;
            console.WriteLine(label + " is required.");
        }
    }
}
