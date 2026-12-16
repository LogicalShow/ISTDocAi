using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Provisioning;

public sealed record ServerSettings(string TenantId, string ClientId, string Thumbprint, DateTimeOffset NotAfter,
    string BlobEndpoint, string DocumentIntelligenceEndpoint, string Version, DateTimeOffset PackagedAt);
public sealed record ServerInstall(string Package, string Site, string Host, int Port, string TlsThumbprint,
    string Folder, string Account, string SqlServer, string Database, bool TrustServerCertificate,
    string TenantId, string ClientId, string Thumbprint, string Pfx, string? SqlLogin = null,
    [property: JsonPropertyName("sqlEncrypt")] string? SqlEncrypt = null,
    [property: JsonPropertyName("multiSubnetFailover")] bool MultiSubnetFailover = false,
    [property: JsonPropertyName("sqlConnectTimeout")] int? SqlConnectTimeout = null,
    [property: JsonPropertyName("sqlApplicationName")] string? SqlApplicationName = null);
public sealed class ServerJournal
{
    public int Version { get; set; } = 1;
    public required ServerInstall Install { get; set; }
    public List<string> Started { get; set; } = [];
    public List<string> Done { get; set; } = [];
    public List<string> Removed { get; set; } = [];
    public bool Complete { get; set; }
    public bool Removing { get; set; }
    public bool KeyRuleAdded { get; set; }
    public bool LoginDbaConfirmed { get; set; }
    public bool LoginCreated { get; set; }
    public bool CertificatePreexisting { get; set; }
    public List<string> PreviousIdentityThumbprints { get; set; } = [];
    public string? PendingIdentityThumbprint { get; set; }
}
public static class ServerSetupModel
{
    public static readonly string[] InstallSteps = ["certificate", "pool", "key-read", "secrets", "logs", "files", "configuration", "folder-read", "site", "binding", "login", "start", "health"];
    public static string AppLogin(ServerInstall i) => string.IsNullOrEmpty(i.SqlLogin) ? i.Account : SqlLoginName(i.SqlLogin);
    public static string SqlLoginName(string value)
    {
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9_.@-]{1,128}\z")) throw new CliRefusal("Invalid SQL login name.");
        return value;
    }
    internal static string AppPassword(string? password)
    {
        if (password is not { Length: >= 1 and <= 128 }) throw new CliRefusal("DocAi SQL login password must be 1 to 128 characters.");
        return password;
    }
    public static string Connection(ServerInstall i, string? database = null, string? password = null) =>
        string.IsNullOrEmpty(i.SqlLogin)
            ? ConnectionForLogin(i, database ?? i.Database)
            : ConnectionForLogin(i, database ?? i.Database, AppLogin(i), AppPassword(password));

    internal static string ConnectionForLogin(ServerInstall i, string database, string? login = null, string? password = null)
    {
        var connection = new SqlConnectionStringBuilder
        {
            DataSource = i.SqlServer, InitialCatalog = database, IntegratedSecurity = login is null,
            Encrypt = i.SqlEncrypt is null ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Parse(i.SqlEncrypt),
            TrustServerCertificate = i.TrustServerCertificate, ConnectTimeout = i.SqlConnectTimeout ?? 15
        };
        if (i.MultiSubnetFailover) connection.MultiSubnetFailover = true;
        if (i.SqlApplicationName is not null) connection.ApplicationName = i.SqlApplicationName;
        if (login is not null)
        {
            connection.UserID = login;
            connection.Password = password!;
            connection.PersistSecurityInfo = false;
        }
        return connection.ConnectionString;
    }
    public static string AppLoginSql(string account)
    {
        if (!Regex.IsMatch(account, @"\A[A-Za-z0-9_. $\\-]{1,128}\z")) throw new CliRefusal("Invalid Windows login name.");
        return "-- DocAi creates the database on first start and becomes its owner.\r\n-- No database user or role is needed for the application identity.\r\nUSE [master];\r\nGO\r\n" +
            $"IF SUSER_ID(N'{account}') IS NULL CREATE LOGIN [{account}] FROM WINDOWS;\r\nGO\r\n" +
            $"IF NOT EXISTS (SELECT 1 FROM sys.server_role_members WHERE role_principal_id=SUSER_ID(N'dbcreator') AND member_principal_id=SUSER_ID(N'{account}')) ALTER SERVER ROLE [dbcreator] ADD MEMBER [{account}];\r\nGO\r\n";
    }
    internal const string CreateSqlLogin = """
        IF SUSER_ID(@login) IS NULL
        BEGIN
            DECLARE @create nvarchar(max) = N'CREATE LOGIN ' + QUOTENAME(@login)
                + N' WITH PASSWORD = N' + QUOTENAME(@password, '''')
                + N', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [master]';
            EXEC sys.sp_executesql @create;
        END;
        IF IS_SRVROLEMEMBER('dbcreator', @login) = 0
        BEGIN
            DECLARE @role nvarchar(max) = N'ALTER SERVER ROLE [dbcreator] ADD MEMBER ' + QUOTENAME(@login);
            EXEC sys.sp_executesql @role;
        END;
        """;
    internal static string AppLoginDbaSql(string login) =>
        "-- Replace the placeholder with the same password the installer enters, escaping any single quotes.\r\n" +
        "USE [master];\r\nGO\r\n" +
        $"IF SUSER_ID(N'{SqlLoginName(login)}') IS NULL CREATE LOGIN [{login}] WITH PASSWORD = N'<SAME PASSWORD YOU ENTER IN INSTALL>', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF;\r\nGO\r\n" +
        $"IF IS_SRVROLEMEMBER('dbcreator', N'{login}') = 0 ALTER SERVER ROLE [dbcreator] ADD MEMBER [{login}];\r\nGO\r\n";
    public static string Endpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new CliRefusal("A keyless HTTPS endpoint is required.");
        return uri.AbsoluteUri;
    }
    public static void ValidateIdentity(string tenant, string client, string thumb, DateTimeOffset expiry)
    {
        if (!Guid.TryParse(tenant, out _) || !Guid.TryParse(client, out _) || !Regex.IsMatch(thumb, @"\A[0-9a-fA-F]{40}\z") || expiry <= DateTimeOffset.UtcNow)
            throw new CliRefusal("Identity requires tenantId/clientId GUIDs, thumbprint and a future notAfter.");
    }
    internal static void SetAppConnection(JsonObject root, ServerInstall install, string? password)
    {
        var connection = Connection(install, password: password);
        if (root["ConnectionStrings"] is null) root["ConnectionStrings"] = new JsonObject();
        root["ConnectionStrings"]!["DefaultConnection"] = connection;
    }
    public static JsonObject Configuration(JsonObject root, ServerInstall i, string stateRoot, ServerSettings settings, string? password = null)
    {
        void Set(string key, JsonNode value)
        {
            var current = root; var keys = key.Split(':');
            foreach (var part in keys[..^1]) { if (current[part] is null) current[part] = new JsonObject(); current = current[part]!.AsObject(); }
            current[keys[^1]] = value;
        }
        SetAppConnection(root, i, password);
        Set("DocAi:Identity", new JsonObject { ["Mode"] = "ClientCertificate", ["StoreLocation"] = "LocalMachine", ["TenantId"] = i.TenantId, ["ClientId"] = i.ClientId, ["CertificateThumbprint"] = i.Thumbprint });
        Set("DocAi:Blob:AccountUrl", JsonValue.Create(settings.BlobEndpoint)!);
        Set("DocAi:DocumentIntelligence:Endpoint", JsonValue.Create(settings.DocumentIntelligenceEndpoint)!);
        Set("DocAi:KeyVault:Url", JsonValue.Create("")!);
        Set("DocAi:Secrets", new JsonObject { ["Provider"] = "ProtectedFile", ["ProtectedFile"] = new JsonObject { ["Path"] = Path.Combine(stateRoot, "secrets", "webhook-secrets.json") } });
        Set("DocAi:Database", new JsonObject { ["MigrateOnStartup"] = true, ["AllowDatabaseCreation"] = true, ["CommandTimeoutSeconds"] = 300, ["InitializationTimeoutSeconds"] = 900 });
        Set("Worker", new JsonObject { ["Enabled"] = true, ["MaxParallelJobs"] = 4 });
        Set("Retention", new JsonObject { ["Enabled"] = true, ["RunAtUtc"] = "02:00:00" });
        Set("AzurePriceRefresh", new JsonObject { ["Enabled"] = true, ["Interval"] = "12:00:00", ["StartupDelay"] = "00:01:00" });
        Set("Signals", new JsonObject { ["Enabled"] = true }); Set("Webhooks:Enabled", JsonValue.Create(true)!);
        Set("Serilog:Using", new JsonArray("Serilog.Sinks.Console", "Serilog.Sinks.File"));
        Set("Serilog:WriteTo", new JsonArray(new JsonObject { ["Name"] = "Console" }, new JsonObject { ["Name"] = "File", ["Args"] = new JsonObject { ["path"] = Path.Combine(stateRoot, "logs", "istdocai-.log"), ["rollingInterval"] = "Day", ["retainedFileCountLimit"] = 7 } }));
        return root;
    }
}
