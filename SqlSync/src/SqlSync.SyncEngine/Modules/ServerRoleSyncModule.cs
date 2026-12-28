using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.Helpers;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.SyncEngine.Modules;

public class ServerRoleSyncModule : ISyncModule
{
    private readonly ILogger<ServerRoleSyncModule> _logger;
    public string ModuleName => "ServerRoles";

    public ServerRoleSyncModule(ILogger<ServerRoleSyncModule> logger) => _logger = logger;

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            var excludes = ExcludeList.Parse(config.ExcludeLoginList);

            // ─── Step 1: Create user-defined server roles that exist on primary but not on secondary ───
            var primaryUserRoles = (await primConn.QueryAsync<string>(@"
                SELECT name FROM sys.server_principals
                WHERE type = 'R' AND is_fixed_role = 0 AND principal_id > 2")).ToList();

            var secondaryRoles = (await secConn.QueryAsync<string>(@"
                SELECT name FROM sys.server_principals WHERE type = 'R'"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var roleName in primaryUserRoles)
            {
                if (secondaryRoles.Contains(roleName)) continue;
                try
                {
                    await secConn.ExecuteAsync($"CREATE SERVER ROLE {SqlName.Quote(roleName)}");
                    secondaryRoles.Add(roleName);
                    result.ObjectsCreated++;
                    result.Log("Created", roleName, $"Created server role [{roleName}]");
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Log("Failed", roleName, $"Failed to create server role [{roleName}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to create server role {Role}", roleName);
                }
            }

            // ─── Step 2: Add missing role memberships ───
            const string memberSql = @"
                SELECT r.name AS RoleName, m.name AS MemberName
                FROM sys.server_role_members rm
                JOIN sys.server_principals r ON rm.role_principal_id = r.principal_id
                JOIN sys.server_principals m ON rm.member_principal_id = m.principal_id
                WHERE m.name NOT LIKE 'NT %' AND m.name NOT LIKE '##%##' AND m.name <> 'sa'";

            var primaryMembers = (await primConn.QueryAsync<(string RoleName, string MemberName)>(memberSql)).ToList();
            var secondaryMembers = (await secConn.QueryAsync<(string RoleName, string MemberName)>(memberSql))
                .Select(r => $"{r.RoleName}|{r.MemberName}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var (roleName, memberName) in primaryMembers)
            {
                var key = $"{roleName}|{memberName}";
                if (excludes.Contains(memberName)) { result.ObjectsSkipped++; continue; }
                if (secondaryMembers.Contains(key)) continue;

                try
                {
                    // Member login must exist on secondary (LoginSyncModule normally creates it earlier in the run)
                    var loginExists = await secConn.ExecuteScalarAsync<int>(
                        "SELECT COUNT(1) FROM sys.server_principals WHERE name = @Name AND type IN ('S','U','G')",
                        new { Name = memberName });
                    if (loginExists == 0)
                    {
                        result.ObjectsSkipped++;
                        result.Log("Skipped", $"{memberName} → {roleName}", $"Skipped [{memberName}] → [{roleName}]: login missing on secondary");
                        continue;
                    }

                    // Role must exist on secondary (Step 1 should have ensured this for user-defined roles)
                    if (!secondaryRoles.Contains(roleName))
                    {
                        result.ObjectsSkipped++;
                        result.Log("Skipped", $"{memberName} → {roleName}", $"Skipped [{memberName}] → [{roleName}]: role missing on secondary");
                        continue;
                    }

                    await secConn.ExecuteAsync($"ALTER SERVER ROLE {SqlName.Quote(roleName)} ADD MEMBER {SqlName.Quote(memberName)}");
                    result.ObjectsCreated++;
                    result.Log("Created", $"{memberName} → {roleName}", $"Added [{memberName}] to role [{roleName}]");
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Log("Failed", $"{memberName} → {roleName}", $"Failed role [{roleName}/{memberName}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to sync role {Role}/{Member}", roleName, memberName);
                }
            }

            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _logger.LogError(ex, "ServerRoleSyncModule failed");
        }
        return result;
    }
}
