using ISTDocAi.Provisioning;
using Microsoft.Data.SqlClient;

namespace ISTDocAi.OperatorTool;

internal sealed class SqlLoginSession
{
    internal static SqlLoginSession? Current { get; set; }
    private readonly string? user;
    private readonly string? password;
    private readonly ServerConnectionString? pasted;

    private SqlLoginSession(string? user, string? password, ServerConnectionString? pasted = null)
    {
        this.user = user;
        this.password = password;
        this.pasted = pasted;
    }

    internal static string? User => Current?.user;
    internal static bool IsPasted => Current?.pasted is not null;

    internal static void Select(string user, IProvisionConsole console, bool reuse = false)
    {
        if (user.Length == 0)
        {
            Current = null;
            return;
        }

        ServerSetupModel.SqlLoginName(user);
        if (reuse && string.Equals(user, Current?.user, StringComparison.Ordinal)) return;

        Current = new SqlLoginSession(user, ReadPassword(console));
    }

    internal static string? TestAndSelect(ServerConnectionString pasted, IProvisionConsole console, Func<string, string, bool> open)
    {
        var password = pasted.SqlLogin is null ? null : pasted.Password ?? ReadPassword(console);
        var next = new SqlLoginSession(pasted.SqlLogin, password, pasted);
        var builder = SqlRunner.CreateBuilder(pasted.Server, pasted.Database, pasted.TrustServerCertificate);
        next.ApplyOptions(builder);
        var reason = SqlConnectionTest.Run(console, builder.ConnectionString, open);
        if (reason is null) Current = next;
        return reason;
    }

    internal static void Apply(SqlConnectionStringBuilder builder) => Current?.ApplyOptions(builder);

    private void ApplyOptions(SqlConnectionStringBuilder builder)
    {
        if (pasted is not null)
        {
            if (!string.Equals(builder.DataSource, pasted.Server, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(builder.InitialCatalog, pasted.Database, StringComparison.OrdinalIgnoreCase)) return;
            pasted.ApplyTransport(builder);
        }
        if (user is null) return;

        builder.IntegratedSecurity = false;
        builder.UserID = user;
        builder.Password = password!;
        builder.PersistSecurityInfo = false;
    }

    private static string ReadPassword(IProvisionConsole console)
    {
        var password = CliPrompts.Password(console, "SQL login password");
        if (password.Length is < 1 or > 128) throw new CliRefusal("SQL login password must be 1 to 128 characters.");
        return password;
    }
}
