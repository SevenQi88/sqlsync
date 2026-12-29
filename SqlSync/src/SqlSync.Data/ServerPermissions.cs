using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlSync.Data;

// One permission given directly to a login or a user-defined server role.
// Target is the login, server role or endpoint it applies to, or null for the whole server.
public record ServerPermission(string Grantee, string Permission, string State, string ClassDesc, string? Target, string? TargetType)
{
    public const string Deny = "D", Grant = "G", GrantWithOption = "W";

    public string Key => $"{Grantee}|{Permission}|{ClassDesc}|{TargetType}|{Target}";

    public string Describe() =>
        (State == Deny ? "DENY " : "GRANT ") + Permission
        + (Target == null ? "" : $" ON {TargetType}::[{Target}]")
        + (State == GrantWithOption ? " WITH GRANT OPTION" : "");
}

// Current is the state on the secondary, or null when the permission is missing there.
// Blocked is the reason it cannot be copied, or null.
public record PermissionComparison(ServerPermission Permission, string? Current, string? Blocked)
{
    // The secondary having the grant option as well is extra access, and extra access is never removed.
    public bool InSync => Current == Permission.State
        || (Current == ServerPermission.GrantWithOption && Permission.State == ServerPermission.Grant);
}

// The direct server-level permissions of one instance. Used by both sync and Validate, so they always agree.
public class ServerPermissions
{
    private List<ServerPermission> _permissions = new();
    private HashSet<string> _securables = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<ServerPermissions> ReadAsync(SqlConnection conn)
    {
        // Without this permission SQL Server hides rows instead of failing, so the copy would be silently incomplete.
        if (await conn.ExecuteScalarAsync<int?>("SELECT HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION')") != 1)
            throw new InvalidOperationException($"SqlSync's login on '{conn.DataSource}' needs VIEW ANY DEFINITION to read server permissions.");

        // The same built-in accounts are left out as in login sync, and so is the public role.
        const string permissionSql = @"
            SELECT g.name AS Grantee, pe.permission_name AS Permission, RTRIM(pe.state) AS State, pe.class_desc AS ClassDesc,
                   COALESCE(t.name, e.name) AS Target,
                   CASE WHEN t.type = 'R' THEN 'SERVER ROLE' WHEN t.name IS NOT NULL THEN 'LOGIN'
                        WHEN e.name IS NOT NULL THEN 'ENDPOINT' END AS TargetType
            FROM sys.server_permissions pe
            JOIN sys.server_principals g ON g.principal_id = pe.grantee_principal_id
            LEFT JOIN sys.server_principals t ON pe.class = 101 AND t.principal_id = pe.major_id
            LEFT JOIN sys.endpoints e ON pe.class = 105 AND e.endpoint_id = pe.major_id
            WHERE (g.type IN ('S', 'U', 'G') OR (g.type = 'R' AND g.is_fixed_role = 0 AND g.name <> 'public'))
              AND g.name NOT LIKE '##%##'
              AND g.name <> 'sa'
              AND g.name NOT LIKE 'NT AUTHORITY\%'
              AND g.name NOT LIKE 'NT SERVICE\%'
            ORDER BY g.name, pe.permission_name";

        const string securableSql = @"
            SELECT CASE WHEN type = 'R' THEN 'SERVER ROLE' ELSE 'LOGIN' END + '|' + name FROM sys.server_principals
            UNION ALL
            SELECT 'ENDPOINT|' + name FROM sys.endpoints";

        return new ServerPermissions
        {
            // Different grantors can give the same permission more than once. A DENY always wins.
            _permissions = (await conn.QueryAsync<ServerPermission>(permissionSql))
                .GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(p => p.State switch { ServerPermission.Deny => 0, ServerPermission.GrantWithOption => 1, _ => 2 }).First())
                .ToList(),
            _securables = (await conn.QueryAsync<string>(securableSql)).ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
    }

    // One result for each permission on the primary.
    public static List<PermissionComparison> Compare(ServerPermissions primary, ServerPermissions secondary, HashSet<string> excludedLogins)
    {
        var current = secondary._permissions.ToDictionary(p => p.Key, p => p.State, StringComparer.OrdinalIgnoreCase);

        return primary._permissions
            .Where(p => !excludedLogins.Contains(p.Grantee))
            .Select(p => new PermissionComparison(p, current.GetValueOrDefault(p.Key), secondary.FindBlock(p)))
            .ToList();
    }

    private string? FindBlock(ServerPermission p)
    {
        if (!_securables.Contains($"LOGIN|{p.Grantee}") && !_securables.Contains($"SERVER ROLE|{p.Grantee}"))
            return $"[{p.Grantee}] does not exist on the secondary";
        if (p.Target == null)
            return p.ClassDesc == "SERVER" ? null : $"permissions on {p.ClassDesc.Replace('_', ' ').ToLowerInvariant()} objects are not copied";
        return _securables.Contains($"{p.TargetType}|{p.Target}")
            ? null
            : $"{p.TargetType!.ToLowerInvariant()} [{p.Target}] does not exist on the secondary";
    }
}
