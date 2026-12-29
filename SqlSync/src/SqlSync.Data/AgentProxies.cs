using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlSync.Data;

// A SQL Agent proxy and the credential it uses.
public class AgentProxy
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool Enabled { get; set; }
    public string CredentialName { get; set; } = string.Empty;
    public string CredentialIdentity { get; set; } = string.Empty;
    public List<string> Subsystems { get; set; } = new();
    // Who may use the proxy. Kind is 0 = login, 1 = fixed server role, 2 = msdb role, as in sysproxylogin.flags.
    public List<(int Kind, string Name)> Users { get; set; } = new();
}

public static class AgentProxies
{
    public static async Task<List<AgentProxy>> ReadAsync(SqlConnection conn)
    {
        var proxies = (await conn.QueryAsync<AgentProxy>(@"
            SELECT p.name AS Name, p.description AS Description, CAST(p.enabled AS BIT) AS Enabled,
                   c.name AS CredentialName, c.credential_identity AS CredentialIdentity
            FROM msdb.dbo.sysproxies p
            JOIN master.sys.credentials c ON c.credential_id = p.credential_id
            ORDER BY p.name")).ToList();

        var subsystems = (await conn.QueryAsync<(string Proxy, string Subsystem)>(@"
            SELECT p.name, s.subsystem
            FROM msdb.dbo.sysproxysubsystem ps
            JOIN msdb.dbo.sysproxies p ON p.proxy_id = ps.proxy_id
            JOIN msdb.dbo.syssubsystems s ON s.subsystem_id = ps.subsystem_id
            ORDER BY s.subsystem")).ToLookup(r => r.Proxy, r => r.Subsystem);

        var users = (await conn.QueryAsync<(string Proxy, int Kind, string? Name)>(@"
            SELECT p.name, pl.flags, CASE WHEN pl.flags = 2 THEN dp.name ELSE SUSER_SNAME(pl.sid) END
            FROM msdb.dbo.sysproxylogin pl
            JOIN msdb.dbo.sysproxies p ON p.proxy_id = pl.proxy_id
            LEFT JOIN msdb.sys.database_principals dp ON pl.flags = 2 AND dp.sid = pl.sid")).Where(r => r.Name != null).ToLookup(r => r.Proxy);

        foreach (var proxy in proxies)
        {
            proxy.Subsystems = subsystems[proxy.Name].ToList();
            proxy.Users = users[proxy.Name].Select(u => (u.Kind, u.Name!)).ToList();
        }
        return proxies;
    }

    // Existing proxies are never changed, because their passwords cannot be compared or copied.
    public static List<ObjectComparison<AgentProxy>> Compare(List<AgentProxy> primary, List<AgentProxy> secondary)
    {
        var existing = secondary.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        return primary.Select(p =>
        {
            if (!existing.TryGetValue(p.Name, out var s))
                return new ObjectComparison<AgentProxy>(p, "Missing", $"Runs as {p.CredentialIdentity} (its password must be entered by hand)");

            var diffs = new List<string>();
            if (!string.Equals(p.CredentialIdentity, s.CredentialIdentity, StringComparison.OrdinalIgnoreCase)) diffs.Add("account");
            if (!p.Subsystems.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(s.Subsystems)) diffs.Add("subsystems");
            if (p.Enabled != s.Enabled) diffs.Add("enabled state");
            return diffs.Count == 0
                ? new ObjectComparison<AgentProxy>(p, "InSync", $"Runs as {p.CredentialIdentity}")
                : new ObjectComparison<AgentProxy>(p, "Differs", $"Different {string.Join(", ", diffs)}. The secondary's own settings are kept.");
        }).ToList();
    }
}
