namespace SqlSync.SyncEngine;

internal static class SqlName
{
    // Bracket-quotes an identifier (equivalent to QUOTENAME), so names containing ']' can't break the statement.
    public static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
}
