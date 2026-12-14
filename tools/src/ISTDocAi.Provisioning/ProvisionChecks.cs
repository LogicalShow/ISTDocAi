using System.Text.Json;
using System.Text;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Provisioning;

public static class KitPrepareAddresses
{
    private const string WebhookPath = "/api/DocAi/Webhook";

    public static (string CallbackUrl, string DocAiUrl) Read(CliArguments args, IisApplication app, string? storedCallback,
        string? storedDocAiUrl, IProvisionConsole console)
    {
        var callbackOption = args.Get("callback-url");
        var callbackDefault = storedCallback ?? app.Callback;
        var siteDefault = callbackDefault is null ? null : WithoutWebhook(callbackDefault);
        var siteInput = callbackOption ?? CliPrompts.Ask(console, "Kit site address (for example https://kit.example.com)", siteDefault);
        if (callbackOption is null && siteInput == siteDefault && callbackDefault is not null) siteInput = callbackDefault;
        var (kitUri, kitAddress) = HttpsAddress(siteInput);
        string callback;
        if (kitUri.AbsolutePath.TrimEnd('/').EndsWith(WebhookPath, StringComparison.OrdinalIgnoreCase))
            callback = Codes.CallbackUrl(kitAddress.TrimEnd('/'));
        else
        {
            var path = args.Get("path") is null
                ? ApplicationPath(app.Name)
                : SitePath(kitUri, "kit site", args.Yes || callbackOption is not null, console);
            callback = Codes.CallbackUrl(kitUri.GetLeftPart(UriPartial.Authority) + path + WebhookPath);
        }

        var docAiOption = args.Get("docai-url");
        var docAiInput = docAiOption ?? CliPrompts.Ask(console, "DocAi URL", storedDocAiUrl);
        var (docAiUri, docAiAddress) = HttpsAddress(docAiInput);
        var keepDocAiPath = args.Yes || docAiOption is not null || docAiInput == storedDocAiUrl;
        var docAiPath = SitePath(docAiUri, "DocAi service", keepDocAiPath, console);
        // Two applications may share one HTTPS address, but then DocAi needs a path of its own.
        if (kitUri.Port == docAiUri.Port && string.Equals(kitUri.IdnHost.TrimEnd('.'), docAiUri.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) &&
            (docAiPath.Length == 0 || docAiPath.Equals(new Uri(WithoutWebhook(callback)).AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)))
            throw new CliRefusal("The DocAi URL has the same host and port as the kit site. Enter the DocAi service address.");
        var docAiUrl = Codes.BaseUrl(docAiPath.Length > 0 ? docAiAddress : docAiUri.GetLeftPart(UriPartial.Authority));
        return (callback, docAiUrl);
    }

    private static (Uri Uri, string Address) HttpsAddress(string input)
    {
        var address = input.Trim().Trim('"', '\'').Trim();
        if (address.Contains('\\')) throw new ArgumentException("HTTPS site addresses cannot contain backslashes.");
        var suffix = address.IndexOfAny(['?', '#']);
        if (suffix >= 0) address = address[..suffix];
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var slash = address.IndexOf('/');
            var authority = slash < 0 ? address : address[..slash];
            var colon = authority.IndexOf(':');
            if (colon > 0 && Uri.CheckSchemeName(authority[..colon]))
            {
                var port = authority[(colon + 1)..];
                if (port.Length == 0 || !port.All(char.IsAsciiDigit))
                    throw new ArgumentException("HTTPS is required for site addresses.");
            }
            address = "https://" + address;
        }
        Codes.BaseUrl(address);
        return (new Uri(address, UriKind.Absolute), address);
    }

    private static string WithoutWebhook(string callback)
    {
        if (callback.EndsWith(WebhookPath, StringComparison.OrdinalIgnoreCase)) return callback[..^WebhookPath.Length];
        if (Uri.TryCreate(callback, UriKind.Absolute, out var uri) && uri.AbsolutePath.EndsWith(WebhookPath, StringComparison.OrdinalIgnoreCase))
            return uri.GetLeftPart(UriPartial.Path)[..^WebhookPath.Length];
        return callback;
    }

    private static string ApplicationPath(string applicationName)
    {
        var slash = applicationName.IndexOf('/');
        return slash < 0 ? "" : applicationName[slash..].TrimEnd('/');
    }

    private static string SitePath(Uri uri, string site, bool keepPath, IProvisionConsole console)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0 || keepPath) return path;
        var answer = CliPrompts.Ask(console, $"Is the path {path} part of the {site} address? yes/no", "no");
        return string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase) ? path : "";
    }
}

public sealed record ServerConfiguration(string Provider, string Path, bool WebhooksEnabled)
{
    public static ServerConfiguration Resolve(string primary, string? production, string? programData = null)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        void Add(string json)
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            void Walk(JsonElement element, string prefix)
            {
                foreach (var entry in element.EnumerateObject())
                {
                    var key = prefix + entry.Name;
                    if (entry.Value.ValueKind == JsonValueKind.Object) Walk(entry.Value, key + ":");
                    else values[key] = entry.Value.ValueKind == JsonValueKind.Null ? null : entry.Value.ToString();
                }
            }
            Walk(document.RootElement, "");
        }
        Add(primary); if (production is not null) Add(production);
        var provider = values.GetValueOrDefault("DocAi:Secrets:Provider") ?? "ProtectedFile";
        if (provider != "ProtectedFile") throw new CliRefusal("Secrets provider is not supported by this tool yet. Use ProtectedFile; ask the DocAi administrator.");
        var path = values.GetValueOrDefault("DocAi:Secrets:ProtectedFile:Path") ?? System.IO.Path.Combine(programData ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DocAi", "secrets", "webhook-secrets.json");
        if (!System.IO.Path.IsPathFullyQualified(path)) throw new CliRefusal("Protected file path must be absolute. Correct appsettings configuration.");
        var enabledText = values.GetValueOrDefault("Webhooks:Enabled");
        if (enabledText is not null && !bool.TryParse(enabledText, out _)) throw new CliRefusal("Webhooks:Enabled must be true or false. Correct appsettings configuration.");
        return new(provider, path, bool.TryParse(enabledText, out var enabled) && enabled);
    }
}
public sealed record CompanyIdentity(string Database, string? Company, string? ConsumerCode);
public sealed record IdentityDecision(bool Allowed, string Message);
public static class CompanyIdentityCheck
{
    public static string AdjustConnectionString(string original)
    {
        var builder = new SqlConnectionStringBuilder(original);
        if (!new System.Data.Common.DbConnectionStringBuilder { ConnectionString = original }.ContainsKey("Encrypt")) builder.Encrypt = SqlConnectionEncryptOption.Optional;
        builder.ConnectTimeout = 10;
        return builder.ConnectionString;
    }
    public static IdentityDecision Decide(CompanyIdentity row, string product, string tenant)
    {
        var expected = Codes.ConsumerCode(product, tenant);
        if (row.ConsumerCode is null) return new(false, $"Run `ISTDocAi.KitSetup.exe database --product {product} --tenant {tenant}` on the company database.");
        if (row.ConsumerCode != expected) return new(false, "This company database is " + Codes.Text(row.ConsumerCode, "database consumer code", 30) + ". Select the correct company database.");
        return new(true, $"Company database {Codes.Text(row.Database, "database name", 128)} ({Codes.Text(row.Company ?? "unknown", "company name", 200)}) is {expected}");
    }
    public static IdentityDecision Check(string webConfig, string product, string tenant, Func<string, string, CompanyIdentity> query)
    {
        try
        {
            var entry = IisDiscovery.Xml(webConfig).Root?.Element("connectionStrings")?.Elements("add").SingleOrDefault(e => string.Equals((string?)e.Attribute("name"), "ConnectionString", StringComparison.OrdinalIgnoreCase));
            var connection = (string?)entry?.Attribute("connectionString");
            if (string.IsNullOrWhiteSpace(connection)) return new(true, "WARNING: Company connection unavailable. Ask the company DBA to verify identity; the kit checks it at runtime.");
            return Decide(query(AdjustConnectionString(connection), product), product, tenant);
        }
        catch (SqlException error) when (error.Number == 208) { return new(false, "Run `ISTDocAi.KitSetup.exe database` first"); }
        catch (SqlException error) { return new(true, $"WARNING: Company identity check failed (SQL {error.Number}). Ask the company DBA to verify identity; the kit checks it at runtime."); }
        catch (Exception) { return new(true, "WARNING: Company identity check unavailable. Ask the company DBA to verify identity; the kit checks it at runtime."); }
    }
    public static CompanyIdentity Query(string connectionString, string product)
    {
        using var connection = new SqlConnection(connectionString); connection.Open();
        using var command = connection.CreateCommand(); command.CommandTimeout = 10;
        command.CommandText = "SELECT DB_NAME(), (SELECT TOP (1) CompanyName FROM dbo.Defaults ORDER BY ID); SELECT ConsumerCode FROM dbo.DocAiIdentity WHERE ProductCode=@p";
        command.Parameters.AddWithValue("@p", product);
        using var reader = command.ExecuteReader(); reader.Read();
        var db = reader.GetString(0); var company = reader.IsDBNull(1) ? null : reader.GetString(1);
        reader.NextResult(); var code = reader.Read() ? reader.GetString(0) : null;
        return new(db, company, code);
    }
}
public static class SqlOutputWriter
{
    public static byte[] Encode(string sql) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sql)];
    public static bool Identical(byte[] existing, string sql) => existing.AsSpan().SequenceEqual(Encode(sql));
    public static bool Write(string sql, Func<byte[]?> readExisting, Action<byte[]> createNew)
    {
        bool Keep(byte[] existing)
        {
            if (Identical(existing, sql)) return false;
            throw new CliRefusal("Existing SQL file differs. Move the old file away deliberately, then retry.");
        }
        var existing = readExisting();
        if (existing is not null) return Keep(existing);
        try { createNew(Encode(sql)); return true; }
        catch (IOException)
        {
            existing = readExisting();
            if (existing is null) throw;
            return Keep(existing);
        }
    }
    public static bool Write(string path, string sql)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        return Write(sql, () => File.Exists(path) ? File.ReadAllBytes(path) : null, bytes =>
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes); file.Flush(true);
        });
    }
}
