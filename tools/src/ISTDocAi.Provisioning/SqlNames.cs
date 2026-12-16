namespace ISTDocAi.Provisioning;

public static class SqlNames
{
    public static string SqlServerName(string value) => SqlServerName(value, allowEmptyPart: false);

    internal static string SqlServerName(string value, bool allowEmptyPart)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.IndexOfAny([';', '=', '\r', '\n', '\0']) >= 0)
            throw new CliRefusal("Supply a SQL Server name, never a connection string.");
        var name = value.Trim();
        if (!allowEmptyPart && (name.StartsWith('\\') || name.EndsWith('\\')))
            throw new CliRefusal($"SQL Server name \"{name}\" has an empty instance name. Use . or localhost for the default instance, or .\\NAME for a named instance.");
        return name;
    }
}
