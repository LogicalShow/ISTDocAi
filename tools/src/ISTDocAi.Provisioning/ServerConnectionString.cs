using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Provisioning;

internal sealed class ServerConnectionString(
    string server, string database, bool trustServerCertificate, string? sqlLogin, string? password,
    string encrypt, bool multiSubnetFailover, int connectTimeout, string? applicationName)
{
    public string Server { get; } = server;
    public string Database { get; } = database;
    public bool TrustServerCertificate { get; } = trustServerCertificate;
    public string? SqlLogin { get; } = sqlLogin;
    public string? Password { get; } = password;
    public string Encrypt { get; } = encrypt;
    public bool MultiSubnetFailover { get; } = multiSubnetFailover;
    public int ConnectTimeout { get; } = connectTimeout;
    public string? ApplicationName { get; } = applicationName;

    // ShouldSerialize maps synonyms to the explicitly set canonical keys.
    private static readonly SqlConnectionStringBuilder AllowedKeywords = new()
    {
        DataSource = "", InitialCatalog = "", IntegratedSecurity = false, UserID = "", Password = "",
        TrustServerCertificate = false, Encrypt = SqlConnectionEncryptOption.Mandatory, MultiSubnetFailover = false,
        ConnectTimeout = 15, ApplicationName = "", PersistSecurityInfo = false
    };
    private static readonly SqlConnectionStringBuilder PasswordKeyword = new() { Password = "" };
    private static readonly SqlConnectionStringBuilder PersistSecurityInfoKeyword = new() { PersistSecurityInfo = false };
    private static readonly SqlConnectionStringBuilder UserIdKeyword = new() { UserID = "" };
    private static readonly Regex XmlEscapes = new(@"&(?:amp|quot|apos|lt|gt);", RegexOptions.CultureInvariant);
    private static readonly Regex SettingName = new("""\A\s*(?:"DefaultConnection"|DefaultConnection\s*:|connectionString\s*=)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Locate the original values for console redaction, including duplicate and empty password fields.
    // Both quote styles escape an embedded quote by doubling it.
    private const string FieldStartPattern = @"\G [\s;]* (?<keyword> (?> (?: [^;=\0]+ | == )+ ) ) =";
    private const RegexOptions FieldOptions = RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant;
    private static readonly Regex FieldStart = new(FieldStartPattern, FieldOptions);
    private static readonly Regex Field = new(FieldStartPattern + """
        (?<value> \s* (?: "(?:[^"\0]|"")*" | '(?:[^'\0]|'')*' | [^"';\s\0][^;\0]* )? )
        \s* (?: ; | \z )
        """, FieldOptions);

    internal void ApplyTransport(SqlConnectionStringBuilder builder)
    {
        builder.TrustServerCertificate = TrustServerCertificate;
        builder.Encrypt = SqlConnectionEncryptOption.Parse(Encrypt);
        builder.MultiSubnetFailover = MultiSubnetFailover;
        builder.ConnectTimeout = ConnectTimeout;
        if (ApplicationName is not null) builder.ApplicationName = ApplicationName;
    }

    internal static ServerConnectionString Paste(IProvisionConsole console, string label,
        Action<string>? validateDatabase = null, bool serverSetup = false)
    {
        console.WriteLine("""
            Paste the connection string on ONE line, then press Enter.
            Copy only the value, for example:
              Server=sqlhost;Database=ISTDocAi;User ID=docai;Password=YourPassword;Encrypt=True
              Server=.\SQLEXPRESS;Database=ISTDocAi;Integrated Security=True;TrustServerCertificate=True
            Quotes around the whole value are fine: "Server=...;..." works too.
            From appsettings.json, copy what is between the quotes; a \\ there means one \ (setup fixes it in the server name).
            From Web.config, copy what is inside connectionString="..."; &amp; there means & (setup fixes it).
            If the password contains ; or =, put it in quotes: Password="a;b".
            Allowed keywords: Server, Database, Integrated Security, User ID, Password, TrustServerCertificate, Encrypt, MultiSubnetFailover, Connect Timeout, Application Name.
            """);
        console.WriteLine(serverSetup
            ? "The password shows while you paste and becomes ******** after Enter. It is saved only in appsettings.Production.json."
            : "The password shows while you paste and becomes ******** after Enter. It is kept in memory only and never saved.");
        return Parse(CliPrompts.ConnectionString(console, label), console: console, validateDatabase: validateDatabase, serverSetup: serverSetup);
    }

    internal static ServerConnectionString Parse(string text, bool fromCommandLine = false, IProvisionConsole? console = null,
        Action<string>? validateDatabase = null, bool serverSetup = true, bool requireAuthentication = true)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new CliRefusal("Paste a connection string or choose 1.");
        if (SettingName.IsMatch(text)) throw CopyOnlyValue();
        var input = NormalizeInput(text);
        text = input.Text;
        if (input.Escapes.Length > 0)
            console?.WriteLine("NOTE: Replaced XML escapes copied from Web.config (&amp; becomes &).");
        if (SettingName.IsMatch(text)) throw CopyOnlyValue();
        try
        {
            _ = new DbConnectionStringBuilder { ConnectionString = text };
            // Inspect the original keys as well, since an empty value can remove a key from the builder.
            var fields = Field.Matches(text).ToArray();
            if (fromCommandLine && HasPasswordKeyword(text, fields)) throw CommandLinePassword(serverSetup);
            if (!HasOnlyTrailingSeparators(text, fields)) throw Invalid();

            foreach (var field in fields)
            {
                var keyword = Keyword(field);
                if (!AllowedKeywords.ContainsKey(keyword)) throw Invalid();
                if (!AllowedKeywords.ShouldSerialize(keyword)) throw Unsupported(keyword, serverSetup);
                if (PersistSecurityInfoKeyword.ShouldSerialize(keyword))
                {
                    var setting = new SqlConnectionStringBuilder(field.Value);
                    if (!setting.ShouldSerialize(keyword) || setting.PersistSecurityInfo) throw Unsupported(keyword, serverSetup);
                }
            }

            var sql = new SqlConnectionStringBuilder(text);
            var server = sql.DataSource;
            if (server.Contains(@"\\", StringComparison.Ordinal))
            {
                server = server.Replace(@"\\", @"\", StringComparison.Ordinal);
                console?.WriteLine(@"NOTE: Replaced \\ with \ in the server name (JSON writes one backslash as two).");
            }
            server = SqlNames.SqlServerName(server);
            if (validateDatabase is not null) validateDatabase(sql.InitialCatalog);
            else if (!Regex.IsMatch(sql.InitialCatalog, @"\A[A-Za-z][A-Za-z0-9_]{0,127}\z"))
                throw new CliRefusal("Invalid database name.");

            var hasUserId = fields.Any(field => UserIdKeyword.ShouldSerialize(Keyword(field)));
            if (sql.IntegratedSecurity && hasUserId)
                throw new CliRefusal("Use either Integrated Security or User ID, not both.");
            if (requireAuthentication && !sql.IntegratedSecurity && !hasUserId)
                throw new CliRefusal("The connection string needs Integrated Security=true or a User ID.");
            var login = hasUserId ? ServerSetupModel.SqlLoginName(sql.UserID) : null;
            var hasPassword = fields.Any(field => PasswordKeyword.ShouldSerialize(Keyword(field)));
            var password = login is not null && hasPassword ? ServerSetupModel.AppPassword(sql.Password) : null;

            if (sql.ConnectTimeout is < 1 or > 300)
                throw new CliRefusal("Connect Timeout must be 1 to 300 seconds.");
            var applicationName = sql.ShouldSerialize("Application Name") ? sql.ApplicationName : null;
            if (applicationName is not null && (applicationName.Length > 128 || applicationName.Any(char.IsControl)))
                throw new CliRefusal("Application Name must be at most 128 characters and contain no control characters.");

            var encrypt = sql.Encrypt.Equals(SqlConnectionEncryptOption.Optional) ? "Optional"
                : sql.Encrypt.Equals(SqlConnectionEncryptOption.Strict) ? "Strict" : "Mandatory";
            return new ServerConnectionString(server, sql.InitialCatalog, sql.TrustServerCertificate, login, password,
                encrypt, sql.MultiSubnetFailover, sql.ConnectTimeout, applicationName);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            if (fromCommandLine && HasPasswordKeyword(text, Field.Matches(text).ToArray())) throw CommandLinePassword(serverSetup);
            throw Invalid();
        }
    }

    internal static string MaskPassword(string text)
    {
        if (SettingName.IsMatch(text)) return "";
        var input = NormalizeInput(text);
        if (SettingName.IsMatch(input.Text)) return "";
        var fields = Field.Matches(input.Text).ToArray();
        if (!HasOnlyTrailingSeparators(input.Text, fields)) return "";
        var masked = new StringBuilder(text.Length);
        var copied = 0;
        foreach (var field in fields)
        {
            if (!PasswordKeyword.ShouldSerialize(Keyword(field))) continue;
            var value = field.Groups["value"];
            var start = value.Index + value.Length - value.ValueSpan.TrimStart().Length;
            var originalStart = input.OriginalOffset(start);
            masked.Append(text, copied, originalStart - copied).Append("********");
            copied = input.OriginalOffset(start + value.ValueSpan.Trim().Length);
        }
        return copied == 0 ? text : masked.Append(text, copied, text.Length - copied).ToString();
    }

    private static InputText NormalizeInput(string text)
    {
        var trimmedStart = text.TrimStart();
        var start = text.Length - trimmedStart.Length;
        var value = trimmedStart.TrimEnd();
        if (value.Length >= 2 && value[0] is '"' or '\'' && value[0] == value[^1])
        {
            value = value[1..^1];
            start++;
        }
        var escapes = XmlEscapes.Matches(value).ToArray();
        if (escapes.Length > 0) value = XmlEscapes.Replace(value, escape => WebUtility.HtmlDecode(escape.Value));
        return new InputText(value, start, escapes);
    }

    private sealed record InputText(string Text, int Start, Match[] Escapes)
    {
        // Redact in the original input so quotes, escapes and spacing outside the password survive.
        internal int OriginalOffset(int offset)
        {
            foreach (var escape in Escapes)
            {
                if (escape.Index >= offset) break;
                offset += escape.Length - 1;
            }
            return Start + offset;
        }
    }

    private static bool HasPasswordKeyword(string text, Match[] fields)
    {
        if (fields.Any(field => PasswordKeyword.ShouldSerialize(Keyword(field)))) return true;
        // The next field may have a valid key and an invalid value, such as an unclosed quote.
        var next = FieldStart.Match(text, EndOfFields(fields));
        return next.Success && PasswordKeyword.ShouldSerialize(Keyword(next));
    }

    private static int EndOfFields(Match[] fields) => fields.Length == 0 ? 0 : fields[^1].Index + fields[^1].Length;
    private static bool HasOnlyTrailingSeparators(string text, Match[] fields) =>
        text.Skip(EndOfFields(fields)).All(character => character == ';' || char.IsWhiteSpace(character));

    private static string Keyword(Match field) => field.Groups["keyword"].Value.Trim();
    private static CliRefusal Invalid() => new("The connection string is not valid.");
    private static CliRefusal CopyOnlyValue() => new("Copy only the value, without the setting name.");
    private static CliRefusal CommandLinePassword(bool serverSetup) =>
        new($"Remove the password from --connection-string. {(serverSetup ? "install" : "The tool")} asks for it, so it never appears in the command history or process list.");
    private static CliRefusal Unsupported(string keyword, bool serverSetup) =>
        new($"The connection string keyword \"{keyword}\" is not supported{(serverSetup ? " by ServerSetup" : "")}. Remove it and paste again.");
}
