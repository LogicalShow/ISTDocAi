using System.Globalization;
using ISTDocAi.Provisioning;

namespace ISTDocAi.OperatorTool;

// OperatorTool and ServerSetup ask the same questions. ServerSetup compiles this file too (see its project file).
public static class AzureIdentityQuestions
{
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DocAi", "backups");

    public static string[] Ask(IProvisionConsole console, bool renew, string environment, string? tenant = null, string? client = null)
    {
        var args = new List<string> { "azure", "identity", renew ? "renew" : "create" };
        void Add(string key, string value) => args.AddRange(["--" + key, value]);

        console.WriteLine("A browser opens for the Azure sign-in. The account must be allowed to manage app registrations.");
        if (renew)
        {
            console.WriteLine("The identity JSON file beside the current PFX holds both ids.");
            Add("client-id", Valid(console, "Client id (clientId)", client, AzureIdentity.GuidValue));
        }
        Add("tenant", Valid(console, renew ? "Tenant id (tenantId)" : "Tenant id", tenant, AzureIdentity.GuidValue));
        if (renew)
        {
            var name = CliPrompts.Ask(console, "Certificate name (Enter: same as the identity)").Trim();
            if (name.Length > 0) Add("name", name);
        }
        else
        {
            environment = Valid(console, "Environment (dev/prod)", environment,
                value => value is "dev" or "prod" ? value : throw new CliRefusal("Environment must be dev or prod."));
            Add("env", environment);
            Add("name", Valid(console, "Identity name", "docai-" + environment + "-onprem", value => value));
        }
        Add("months", Valid(console, "Certificate lifetime in months (1-24)", AzureIdentity.DefaultMonths.ToString(CultureInfo.InvariantCulture),
            value => AzureIdentity.Months(value).ToString(CultureInfo.InvariantCulture)));
        Add("output", Valid(console, "Folder for the new PFX and JSON files", DefaultFolder, value => Path.IsPathFullyQualified(value.Trim('"'))
            ? value.Trim('"') : throw new CliRefusal("Enter the full folder path, for example D:\\DocAi-Certificates.")));
        return args.ToArray();
    }

    // ServerSetup: "azure identity" alone asks what is needed. The ids of this server are the defaults.
    public static string[] Server(string[] args, ServerInstall? installed, IProvisionConsole console)
    {
        if (args is ["azure", "identity"])
        {
            console.WriteLine("1) Renew: a new PFX for the identity you already have. It keeps its Azure access.");
            console.WriteLine("2) Create: a new identity with its first PFX. It has no Azure access yet.");
            var renew = Valid(console, "Choice", installed is null ? null : "1",
                value => value is "1" or "2" ? value : throw new CliRefusal("Type 1 or 2.")) == "1";
            return Ask(console, renew, "prod", installed?.TenantId, renew ? installed?.ClientId : null);
        }
        if (args is not ["azure", "identity", "create" or "renew", ..]) throw new CliRefusal("ServerSetup can only create or renew the identity. Use OperatorTool for other Azure commands.");
        return args;
    }

    private static string Valid(IProvisionConsole console, string label, string? fallback, Func<string, string> check)
    {
        while (true)
        {
            var value = CliPrompts.Ask(console, label, fallback).Trim();
            if (value.Length == 0) { console.WriteLine("A value is required."); continue; }
            try { return check(value); }
            catch (CliRefusal e) { console.WriteLine(e.Message); }
        }
    }
}
