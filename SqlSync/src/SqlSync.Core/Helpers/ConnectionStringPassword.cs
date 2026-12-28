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
        if (!string.IsNullOrEmpty(password)) builder["Password"] = password;
        return builder.ConnectionString;
    }

    public static string Extract(string connectionString)
    {
        var builder = Parse(connectionString);
        foreach (var key in Keys)
            if (builder.TryGetValue(key, out var value)) return value?.ToString() ?? string.Empty;
        return string.Empty;
    }

    private static DbConnectionStringBuilder Parse(string connectionString)
    {
        // The generic builder accepts any keyword, so the leftovers of an unquoted password ("...=ab;cd;...")
        // would pass as one. SqlConnectionStringBuilder rejects them.
        try { _ = new SqlConnectionStringBuilder(connectionString); }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException) { throw new ArgumentException(ex.Message, ex); }

        return new DbConnectionStringBuilder { ConnectionString = connectionString };
    }
}
