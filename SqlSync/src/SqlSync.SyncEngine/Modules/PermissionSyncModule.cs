using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.Helpers;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;

namespace SqlSync.SyncEngine.Modules;

// Copies server-level permissions given directly to logins and user-defined server roles.
// Runs after logins and roles, which must exist first. Never removes a permission that only the secondary has.
public class PermissionSyncModule : ISyncModule
{
    private readonly ILogger<PermissionSyncModule> _logger;
    public string ModuleName => "Permissions";

    public PermissionSyncModule(ILogger<PermissionSyncModule> logger) => _logger = logger;

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            var comparisons = ServerPermissions.Compare(
                await ServerPermissions.ReadAsync(primConn),
                await ServerPermissions.ReadAsync(secConn),
                ExcludeList.Parse(config.ExcludeLoginList));

            foreach (var item in comparisons)
            {
                var permission = item.Permission;
                if (item.InSync) { result.ObjectsUnchanged++; continue; }

                if (item.Blocked != null)
                {
                    result.ObjectsSkipped++;
                    result.Log("Skipped", permission.Grantee, $"Skipped {permission.Describe()} for [{permission.Grantee}]: {item.Blocked}");
                    continue;
                }

                try
                {
                    await secConn.ExecuteAsync(BuildStatement(permission));
                    if (item.Current == null)
                    {
                        result.ObjectsCreated++;
                        result.Log("Created", permission.Grantee, $"{permission.Describe()} to [{permission.Grantee}]");
                    }
                    else
                    {
                        var before = (permission with { State = item.Current }).Describe();
                        result.ObjectsUpdated++;
                        result.Log("Updated", permission.Grantee, $"{permission.Describe()} to [{permission.Grantee}] (was {before})");
                    }
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Log("Failed", permission.Grantee, $"Failed {permission.Describe()} for [{permission.Grantee}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to sync permission {Permission} for {Grantee}", permission.Permission, permission.Grantee);
                }
            }
            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _logger.LogError(ex, "PermissionSyncModule failed");
        }
        return result;
    }

    // The permission name comes from SQL Server's own fixed list, so only the object names need quoting.
    private static string BuildStatement(ServerPermission p) =>
        (p.State == ServerPermission.Deny ? "DENY " : "GRANT ") + p.Permission
        + (p.Target == null ? "" : $" ON {p.TargetType}::{SqlName.Quote(p.Target)}")
        + $" TO {SqlName.Quote(p.Grantee)}"
        + (p.State == ServerPermission.GrantWithOption ? " WITH GRANT OPTION" : "");
}
