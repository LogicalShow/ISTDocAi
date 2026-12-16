using System.ComponentModel;
using System.Data;
using System.Security.Authentication;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.Provisioning;

internal static class SqlConnectionTest
{
    internal static string? Run(IProvisionConsole console, string connectionString, Func<string, string, bool> open,
        bool serverSetup = false)
    {
        var master = new SqlConnectionStringBuilder(connectionString) { Pooling = false };
        var database = master.InitialCatalog;
        master.InitialCatalog = "master";
        bool exists;
        try
        {
            exists = open(master.ConnectionString, database);
        }
        catch (Exception error) when (CertificateFailure(error))
        {
            return "SQL Server's TLS certificate is not trusted by this machine. Install a trusted certificate on SQL Server, or set TrustServerCertificate.";
        }
        catch (SqlException error) when (error.Number == 18456)
        {
            if (!serverSetup) return "SQL Server refused the login or its password.";
            if (master.IntegratedSecurity)
            {
                // The service runs as the application pool account, not as the person running setup.
                console.WriteLine("NOTE: SQL Server is reachable but refused your Windows account. The application pool account is verified before the site starts.");
                return null;
            }
            console.WriteLine("NOTE: SQL Server is reachable but refused the DocAi SQL login. That is expected if setup creates the login in the App-login step (choice 1). If your DBA already created it, the name or password is wrong.");
            return null;
        }
        catch (Exception error) when (error is SqlException or Win32Exception or IOException or TimeoutException)
        {
            var number = error switch { SqlException sql => sql.Number, Win32Exception native => native.NativeErrorCode, _ => error.HResult };
            return Unreachable(master.DataSource, number);
        }

        console.WriteLine($"OK SQL connection test passed (server {master.DataSource}, database {database}, login {(master.IntegratedSecurity ? "Windows" : master.UserID)}).");
        if (serverSetup && master.IntegratedSecurity)
            console.WriteLine("NOTE: Tested with your Windows account. The application pool account is verified before the site starts.");
        if (exists)
            console.WriteLine($"Database {database} exists.");
        else
            console.WriteLine($"Database {database} does not exist yet." + (serverSetup
                ? " The DocAi service creates it on first start (its login needs dbcreator, which the App-login step grants)."
                : ""));
        return null;
    }

    internal static bool Open(string masterConnectionString, string database)
    {
        using var connection = new SqlConnection(masterConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_ID(@database)";
        command.Parameters.Add("@database", SqlDbType.NVarChar, 128).Value = database;
        return command.ExecuteScalar() is int;
    }

    private static string Unreachable(string server, int number) =>
        $"Cannot reach SQL Server {server} (SQL error {number}). Check the server name, port, firewall and that SQL Server is running.";

    private static bool CertificateFailure(Exception error)
    {
        const int UntrustedAuthority = unchecked((int)0x80090325); // SEC_E_UNTRUSTED_ROOT (Schannel)
        const int UntrustedRoot = unchecked((int)0x800B0109); // CERT_E_UNTRUSTEDROOT
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is AuthenticationException || cause.HResult is UntrustedAuthority or UntrustedRoot ||
                cause is Win32Exception { NativeErrorCode: UntrustedAuthority or UntrustedRoot } ||
                cause is SqlException sql && sql.Errors.Cast<SqlError>().Any(issue => issue.Number is UntrustedAuthority or UntrustedRoot))
                return true;
        }
        return false;
    }
}
