using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace SqlSync.Core.Helpers;

// Reads and writes the password in a connection string. The builder adds quotes where needed,
// so passwords containing ';', '=' or quotes stay intact.
public static class ConnectionStringPassword
{
    private static readonly string[] Keys = { "Password", "Pwd" };

    // All methods throw ArgumentException if the SQL client would not accept the connection string.
    public static string Strip(string connectionString)
    {
        var builder = Parse(connectionString);
        foreach (var key in Keys) builder.Remove(key);
        return builder.ConnectionString;
    }

    public static string Inject(string connectionString, string? password)
    {
        var builder = Parse(connectionString);
        foreach (var key in Keys) builder.Remove(key);
        // A Windows account needs no password, so an old one is not kept.
        if (!string.IsNullOrEmpty(password) && !UsesWindowsAccount(connectionString)) builder["Password"] = password;
        return builder.ConnectionString;
    }

    public static string Extract(string connectionString)
    {
        var builder = Parse(connectionString);
        foreach (var key in Keys)
            if (builder.TryGetValue(key, out var value)) return value?.ToString() ?? string.Empty;
        return string.Empty;
    }

    // Mistakes that SQL Server would report in a confusing way, or not at all. Null when there are none.
    public static string? FindMistake(string connectionString)
    {
        Parse(connectionString);
        var builder = new SqlConnectionStringBuilder(connectionString);
        // An empty name connects to the default instance on this computer.
        if (string.IsNullOrWhiteSpace(builder.DataSource)) return "Enter the server name after Server=.";
        // SQL Server logins cannot contain a backslash, so DOMAIN\name can never work here.
        if (!builder.IntegratedSecurity && builder.UserID.Contains('\\'))
            return "User Id is a Windows account or group, and SQL Server accepts only SQL logins there. Choose \"Windows account\" above instead.";
        return null;
    }

    private static bool UsesWindowsAccount(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString).IntegratedSecurity;

    private static DbConnectionStringBuilder Parse(string connectionString)
    {
        // The generic builder accepts any keyword, so the leftovers of an unquoted password ("...=ab;cd;...")
        // would pass as one. SqlConnectionStringBuilder rejects them.
        try { _ = new SqlConnectionStringBuilder(connectionString); }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException) { throw new ArgumentException(ex.Message, ex); }

        return new DbConnectionStringBuilder { ConnectionString = connectionString };
    }
}
