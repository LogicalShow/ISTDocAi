using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Provisioning;

public class ProvisionEnvironment
{
    internal const string KitRootFriendlyName = "ISTDocAi DocAi HTTPS (added by KitSetup)";

    public virtual bool Elevated => IisDiscovery.IsElevated();
    public virtual string WindowsAccount { get { using var identity = WindowsIdentity.GetCurrent(); return identity.Name; } }
    public virtual string Read(string path) => File.ReadAllText(path);
    public virtual byte[] ReadBytes(string path) => File.ReadAllBytes(path);
    public virtual void Sql(string connection, string sql) => new ServerEnvironment().Sql(connection, sql);
    public virtual bool OpenSqlProbe(string connection, string database) => SqlConnectionTest.Open(connection, database);
    public virtual CompanyIdentity Identity(string connection, string product) => CompanyIdentityCheck.Query(connection, product);
    public virtual Task<HttpsTrust> HttpsTrust(string url) => HttpsTrustProbe.Probe(url);
    public virtual void TrustRoot(byte[] rawData, string friendlyName)
    {
        using var certificate = X509CertificateLoader.LoadCertificate(rawData);
        certificate.FriendlyName = friendlyName;
        using var store = OpenRoot(OpenFlags.ReadWrite);
        // Add only a new entry. A concurrent import must never be overwritten or relabeled.
        const uint addNew = 1;
        const int alreadyExists = unchecked((int)0x80092005);
        var added = CertAddCertificateContextToStore(store.StoreHandle, certificate.Handle, addNew, IntPtr.Zero);
        var error = Marshal.GetLastPInvokeError();
        GC.KeepAlive(certificate);
        GC.KeepAlive(store);
        if (added) return;
        if (error == alreadyExists && InspectRoot(store, certificate.Thumbprint, existing =>
        {
            RequireKitRootOwner(existing.FriendlyName);
            if (!existing.RawData.AsSpan().SequenceEqual(rawData))
                throw new CliRefusal("A different certificate has the same thumbprint. Nothing changed.");
        })) return;
        throw new CliEnvironment("Cannot add the certificate to Local Computer > Trusted Root Certification Authorities.");
    }

    public virtual void RemoveRoot(string thumbprint)
    {
        using var store = OpenRoot(OpenFlags.ReadWrite);
        InspectRoot(store, thumbprint, certificate =>
        {
            RequireKitRootOwner(certificate.FriendlyName);
            // Delete the checked store context directly. The delete call consumes the duplicated reference.
            var context = CertDuplicateCertificateContext(certificate.Handle);
            GC.KeepAlive(certificate);
            if (context == IntPtr.Zero || !CertDeleteCertificateFromStore(context))
                throw new CliEnvironment("Cannot remove the certificate from Local Computer > Trusted Root Certification Authorities.");
        });
    }

    public virtual bool RootContains(string thumbprint)
    {
        using var store = OpenRoot(OpenFlags.ReadOnly);
        return InspectRoot(store, thumbprint);
    }

    internal static void RequireKitRootOwner(string friendlyName)
    {
        if (friendlyName != KitRootFriendlyName)
            throw new CliRefusal("That certificate was not added by KitSetup. Remove it by hand if you are sure.");
    }

    private static X509Store OpenRoot(OpenFlags flags)
    {
        var store = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        try { store.Open(flags | OpenFlags.OpenExistingOnly); return store; }
        catch { store.Dispose(); throw; }
    }

    private static bool InspectRoot(X509Store store, string thumbprint, Action<X509Certificate2>? inspect = null)
    {
        var certificates = store.Certificates;
        try
        {
            var matches = certificates.Cast<X509Certificate2>()
                .Where(certificate => certificate.Thumbprint.Equals(thumbprint, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0) return false;
            if (matches.Length > 1)
                throw new CliRefusal("More than one certificate has this thumbprint in Local Computer > Trusted Root Certification Authorities. Nothing changed.");
            inspect?.Invoke(matches[0]);
            return true;
        }
        finally
        {
            foreach (var certificate in certificates) certificate.Dispose();
        }
    }

    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CertAddCertificateContextToStore(IntPtr store, IntPtr certificate, uint disposition, IntPtr storeContext);

    [DllImport("crypt32.dll", ExactSpelling = true)]
    private static extern IntPtr CertDuplicateCertificateContext(IntPtr certificate);

    [DllImport("crypt32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CertDeleteCertificateFromStore(IntPtr certificate);

    public virtual async Task<CatalogResult> Catalog(string url, string apiKey, string consumerCode)
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        return await CatalogCheck.Verify(client, url, apiKey, consumerCode);
    }
    public virtual void SaveKitSecrets(string path, KitSecretsFile file, string account)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        file.Save(path, KitSecretsFile.CreateAcl(account));
    }
    public virtual void SaveKitCertificate(string path, KitSecretsFile file, string account) =>
        file.SaveCertificate(path, KitSecretsFile.CreateAcl(account));
}
public static class ConsumerRegistration
{
    public static bool RunNow(string connection, string sql, ProvisionEnvironment environment, IProvisionConsole console)
    {
        SqlConnectionStringBuilder target;
        try { target = new SqlConnectionStringBuilder(connection); }
        catch (ArgumentException) { throw new CliRefusal("The DocAi database connection in the configuration is invalid."); }

        var serviceLogin = false;
        if (!target.IntegratedSecurity && target.UserID.Length > 0)
        {
            var choice = CliPrompts.Ask(console, $"Run the registration SQL on {target.DataSource}/{target.InitialCatalog}: 1) with the DocAi service SQL login from the configuration 2) with my Windows login 3) not now (give the SQL file to the DBA)", "3");
            if (choice == "3") return false;
            if (choice is not ("1" or "2")) throw new CliRefusal("Choose 1, 2 or 3 to run or hand off registration SQL.");
            serviceLogin = choice == "1";
        }
        else if (!ServerSetupRunner.Agree(console, $"Run it now against {target.DataSource}/{target.InitialCatalog} with your Windows login (needs db_owner on the DocAi database)?")) return false;

        if (serviceLogin)
        {
            try { environment.Sql(connection, sql); }
            catch (SqlException error) when (error.Number == 18456) { throw new CliRefusal("SQL Server refused the DocAi service SQL login or its password."); }
            catch (SqlException error) when (error.Number is >= 50000 and <= 51999) { throw new CliRefusal("SQL Server refused the consumer registration. Give the registration SQL file to the DocAi DBA."); }
            catch (SqlException) { throw new CliEnvironment("Cannot run the registration SQL with the DocAi service SQL login."); }
        }
        else
        {
            target.IntegratedSecurity = true; target.Remove("User ID"); target.Remove("Password");
            environment.Sql(target.ConnectionString, sql);
        }
        console.WriteLine("DONE consumer registration");
        return true;
    }
}
public static class KitDatabase
{
    public static byte[] Bytes()
    {
        using var stream = typeof(KitDatabase).Assembly.GetManifestResourceStream("ISTDocAi.Provisioning.CreateAIDocumentTables.sql") ?? throw new InvalidOperationException("Embedded kit SQL missing.");
        using var bytes = new MemoryStream(); stream.CopyTo(bytes); return bytes.ToArray();
    }
    public static void Export(string folder)
    {
        folder = Path.GetFullPath(folder.Trim().Trim('"')); Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "CreateAIDocumentTables.sql");
        if (File.Exists(path)) throw new CliRefusal("SQL export refuses to overwrite existing files.");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); file.Write(Bytes());
    }
    public static string Connection(string webConfig) => (string?)IisDiscovery.Xml(webConfig).Root?.Element("connectionStrings")?.Elements("add")
        .SingleOrDefault(e => string.Equals((string?)e.Attribute("name"), "ConnectionString", StringComparison.OrdinalIgnoreCase))?.Attribute("connectionString") ?? throw new CliRefusal("Kit ConnectionString is missing.");
    public static string Sql(string product, string tenant)
        => Sql(product, tenant, Encoding.UTF8.GetString(Bytes()).TrimStart('\uFEFF'));
    public static string Sql(string product, string tenant, string script)
    {
        product = Codes.Part(product, "ProductCode"); tenant = Codes.Part(tenant, "TenantCode");
        // Export is byte-identical. Runtime parameters replace only the two reviewed declarations.
        foreach (var declaration in new[] { "@ProductCode varchar(100) = 'FWD'", "@TenantCode  varchar(100) = 'UNF'" })
            if (script.Split(declaration, StringSplitOptions.None).Length != 2)
                throw new CliRefusal("Embedded kit SQL format changed; update KitSetup.");
        return script.Replace("@ProductCode varchar(100) = 'FWD'", "@ProductCode varchar(100) = '" + product + "'", StringComparison.Ordinal)
            .Replace("@TenantCode  varchar(100) = 'UNF'", "@TenantCode  varchar(100) = '" + tenant + "'", StringComparison.Ordinal);
    }
    internal static ServerConnectionString? CommandLineConnection(CliArguments args, IProvisionConsole console) =>
        args.Get("connection-string") is { } text
            ? ServerConnectionString.Parse(text, fromCommandLine: true, console: console, validateDatabase: ValidateDatabase, serverSetup: false)
            : null;

    public static int Run(string webConfig, string product, string tenant, CliArguments args, ProvisionEnvironment env, IProvisionConsole console) =>
        Run(webConfig, product, tenant, args, env, console, CommandLineConnection(args, console));

    internal static int Run(string webConfig, string product, string tenant, CliArguments args, ProvisionEnvironment env,
        IProvisionConsole console, ServerConnectionString? commandLineConnection)
    {
        SqlConnectionStringBuilder builder;
        try { builder = new(CompanyIdentityCheck.AdjustConnectionString(Connection(webConfig))); }
        catch (ArgumentException) { throw new CliRefusal("The company database connection in Web.config is invalid."); }
        var webServer = builder.DataSource;
        var webDatabase = builder.InitialCatalog;
        bool pasted;
        if (commandLineConnection is not null)
        {
            builder = PastedConnection(env, console, interactive: false, commandLineConnection);
            pasted = true;
        }
        else
        {
            builder.DataSource = args.Get("sql-server") is { } sqlServer ? SqlNames.SqlServerName(sqlServer)
                : args.Yes ? SqlNames.SqlServerName(webServer, allowEmptyPart: true) : SqlNames.SqlServerName(CliPrompts.Ask(console, "SQL Server", webServer));
            var selectedDatabase = args.Get("database") ?? (args.Yes ? webDatabase : CliPrompts.Ask(console, "Database", webDatabase));
            ValidateDatabase(selectedDatabase);
            builder.InitialCatalog = selectedDatabase;
            (builder, pasted) = ConfigureLogin(args, builder, env, console);
        }
        var server = builder.DataSource;
        var database = builder.InitialCatalog;
        var login = builder.IntegratedSecurity ? $"Windows ({env.WindowsAccount})" : "SQL login " + builder.UserID;
        if (!string.Equals(server, webServer, StringComparison.OrdinalIgnoreCase) || !string.Equals(database, webDatabase, StringComparison.OrdinalIgnoreCase))
            console.WriteLine($"WARNING: The kit site uses {webServer}/{webDatabase} from Web.config. Tables created on {server}/{database} are not used until Web.config points there.");
        console.WriteLine($"Company SQL Server: {server}; database: {database}; login: {login}");
        console.WriteLine("Stop the kit site before running database. Company identity: " + Codes.ConsumerCode(product, tenant));
        CliPrompts.Confirm(console, args.Yes);
        var connection = builder.ConnectionString;
        IdentityDecision decision;
        try
        {
            env.Sql(connection, Sql(product, tenant));
            decision = CompanyIdentityCheck.Decide(env.Identity(connection, product), product, tenant);
        }
        catch (SqlException e) when (e.Number == 18456) { throw new CliRefusal($"SQL Server {server} refused the login or its password."); }
        catch (SqlException e) when (e.Number == 4060) { throw new CliRefusal($"Database {database} does not exist on {server}, or the login cannot open it."); }
        catch (SqlException e) when (e.Number is 262 or 1031 or 2760 or 229)
        { throw new CliRefusal($"The login cannot create tables in {database}. It needs db_owner (or db_ddladmin plus the grants in the SQL file)."); }
        catch (SqlException e) when (pasted && e.Number is >= 50000 and <= 51999)
        { throw new CliRefusal($"SQL Server refused the company database setup (SQL error {e.Number})."); }
        // Only the number is shown: SQL messages can carry server and login names.
        catch (SqlException e) when (e.Number is not (>= 50000 and <= 51999))
        { throw new CliEnvironment($"Cannot create the tables on {server}/{database} (SQL error {e.Number}). Check the server name, that SQL Server is running and reachable from this machine, and the login."); }
        ProvisionRunner.ReportIdentity(decision, console, false); console.WriteLine("DONE company database"); return 0;
    }

    private static void ValidateDatabase(string database)
    {
        if (string.IsNullOrWhiteSpace(database) || database.Length > 128 || database.IndexOfAny([';', '=', '\r', '\n', '\0', ']']) >= 0)
            throw new CliRefusal("Enter a valid database name (1..128 characters, without ; = ] or line breaks).");
    }

    private static (SqlConnectionStringBuilder Builder, bool Pasted) ConfigureLogin(CliArguments args,
        SqlConnectionStringBuilder builder, ProvisionEnvironment env, IProvisionConsole console)
    {
        var webSqlLogin = !builder.IntegratedSecurity && builder.UserID.Length > 0;
        var anotherLogin = webSqlLogin ? "3" : "2";
        var windowsLogin = webSqlLogin ? "2" : "1";
        var paste = webSqlLogin ? "4" : "3";
        var user = args.Get("sql-user");
        var choice = user is not null ? anotherLogin : args.Yes ? "1" : CliPrompts.Ask(console, webSqlLogin
            ? $"Create the tables with: 1) the SQL login in Web.config ({builder.UserID}) 2) my Windows login 3) another SQL login 4) paste a connection string"
            : "Create the tables with: 1) my Windows login 2) another SQL login 3) paste a connection string", "1");
        // The paste choice is reached only from a prompt, so a failed test can always offer to paste again.
        if (choice == paste) return (PastedConnection(env, console, interactive: true), true);
        if (webSqlLogin && choice == "1") return (builder, false);
        if (choice == windowsLogin)
        {
            builder.IntegratedSecurity = true; builder.Remove("User ID"); builder.Remove("Password"); builder.Remove("Authentication");
            return (builder, false);
        }
        if (choice != anotherLogin) throw new CliRefusal("Choose a listed login option.");
        builder.IntegratedSecurity = false; builder.Remove("Authentication");
        builder.UserID = ServerSetupModel.SqlLoginName(user ?? CliPrompts.Ask(console, "SQL login name"));
        builder.Password = CliPrompts.Password(console, "SQL login password");
        builder.PersistSecurityInfo = false;
        return (builder, false);
    }

    private static SqlConnectionStringBuilder PastedConnection(ProvisionEnvironment env, IProvisionConsole console, bool interactive,
        ServerConnectionString? commandLineConnection = null)
    {
        while (true)
        {
            var input = commandLineConnection ?? ServerConnectionString.Paste(console, "SQL connection string", ValidateDatabase);
            var builder = new SqlConnectionStringBuilder
            {
                DataSource = input.Server,
                InitialCatalog = input.Database,
                IntegratedSecurity = input.SqlLogin is null
            };
            input.ApplyTransport(builder);
            if (input.SqlLogin is { } user)
            {
                builder.UserID = user;
                builder.Password = input.Password ?? CliPrompts.Password(console, "SQL login password");
                builder.PersistSecurityInfo = false;
            }
            var failure = SqlConnectionTest.Run(console, builder.ConnectionString, env.OpenSqlProbe);
            if (failure is null) return builder;
            if (!interactive) throw new CliEnvironment(failure);
            console.WriteLine(failure);
            switch (CliPrompts.Ask(console, "SQL connection test failed: 1) paste again 2) cancel", "1"))
            {
                case "1": continue;
                case "2": throw new CliCancelled();
                default: throw new CliRefusal("Choose 1 or 2.");
            }
        }
    }
}
