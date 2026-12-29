using SqlSync.Core.Helpers;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using Microsoft.Data.SqlClient;
using Dapper;

namespace SqlSync.Data;

public class ValidationResult
{
    public string ObjectType { get; set; } = string.Empty;
    public string ObjectName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty; // InSync | Missing | Differs
    public string? Detail { get; set; }
    public string TargetInstance { get; set; } = string.Empty;
}

public class ValidationService
{
    private readonly ISyncGroupRepository _groupRepo;
    private readonly IInstanceRepository _instanceRepo;

    public ValidationService(ISyncGroupRepository groupRepo, IInstanceRepository instanceRepo)
    {
        _groupRepo = groupRepo;
        _instanceRepo = instanceRepo;
    }

    public async Task<List<ValidationResult>> ValidateGroupAsync(int groupId)
    {
        var results = new List<ValidationResult>();
        var group = await _groupRepo.GetByIdAsync(groupId);
        if (group == null) return results;

        var primary = await _instanceRepo.GetByIdAsync(group.PrimaryInstanceId);
        if (primary == null || primary.Role != "Primary") return results;

        var excludedLogins = ExcludeList.Parse(group.Configuration?.ExcludeLoginList);
        var excludedJobs = ExcludeList.ParseJobs(group.Configuration?.ExcludeJobList);

        var members = await _groupRepo.GetMembersAsync(groupId);
        foreach (var member in members)
        {
            var secondary = await _instanceRepo.GetByIdAsync(member.SecondaryInstanceId);
            if (secondary == null) continue;

            results.AddRange(await ValidateLoginsAsync(primary, secondary, excludedLogins));
            results.AddRange(await ValidateRolesAsync(primary, secondary, excludedLogins));
            results.AddRange(await ValidatePermissionsAsync(primary, secondary, excludedLogins));
            results.AddRange(await ValidateJobsAsync(primary, secondary, excludedJobs));
            results.AddRange(await ValidateOperatorsAsync(primary, secondary));
            results.AddRange(await ValidateLinkedServersAsync(primary, secondary));
        }
        return results;
    }

    // Private DTO used only inside ValidateLoginsAsync
    private class LoginSummary
    {
        public string Name { get; set; } = string.Empty;
        public string LoginType { get; set; } = string.Empty;  // S=SQL, U=Windows, G=WindowsGroup
        public bool IsDisabled { get; set; }
        public byte[]? PasswordHash { get; set; }
        public byte[]? Sid { get; set; }
        public string? DefaultDatabase { get; set; }
    }

    private async Task<List<ValidationResult>> ValidateLoginsAsync(SqlInstance primary, SqlInstance secondary, HashSet<string> excludes)
    {
        var results = new List<ValidationResult>();
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn  = new SqlConnection(secondary.ConnectionString);

            // Fetch name, type, disabled state AND password_hash for SQL logins
            const string sql = @"
                SELECT
                    sp.name          AS Name,
                    sp.type          AS LoginType,
                    sp.is_disabled   AS IsDisabled,
                    sp.sid           AS Sid,
                    sp.default_database_name AS DefaultDatabase,
                    sl.password_hash AS PasswordHash
                FROM sys.server_principals sp
                LEFT JOIN sys.sql_logins sl ON sp.principal_id = sl.principal_id
                WHERE sp.type IN ('S','U','G')
                  AND sp.name NOT LIKE '##%##'
                  AND sp.name NOT IN ('sa')
                  AND sp.name NOT LIKE 'NT %'";

            var primaryLogins   = (await primConn.QueryAsync<LoginSummary>(sql))
                                    .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
            var secondaryLogins = (await secConn.QueryAsync<LoginSummary>(sql))
                                    .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var (name, prim) in primaryLogins)
            {
                if (excludes.Contains(name)) continue;
                if (!secondaryLogins.TryGetValue(name, out var sec))
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Login", ObjectName = name,
                        Status = "Missing",
                        Detail = "Login does not exist on secondary",
                        TargetInstance = secondary.InstanceName
                    });
                    continue;
                }

                // Collect all differences for this login
                var diffs = new List<string>();

                // Password check — SQL logins only (Windows logins have no password_hash)
                if (prim.LoginType == "S")
                {
                    var primHash = prim.PasswordHash ?? Array.Empty<byte>();
                    var secHash  = sec.PasswordHash  ?? Array.Empty<byte>();
                    if (!primHash.SequenceEqual(secHash))
                        diffs.Add("Password differs");

                    if (!(prim.Sid ?? Array.Empty<byte>()).SequenceEqual(sec.Sid ?? Array.Empty<byte>()))
                        diffs.Add("SID differs");
                }

                if (!string.Equals(prim.DefaultDatabase, sec.DefaultDatabase, StringComparison.OrdinalIgnoreCase))
                    diffs.Add($"Default database: {prim.DefaultDatabase} vs {sec.DefaultDatabase}");

                // Enabled/disabled state check
                if (prim.IsDisabled != sec.IsDisabled)
                    diffs.Add($"Primary: {(prim.IsDisabled ? "Disabled" : "Enabled")}  |  Secondary: {(sec.IsDisabled ? "Disabled" : "Enabled")}");

                if (diffs.Count > 0)
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Login", ObjectName = name,
                        Status = "Differs",
                        Detail = string.Join("  |  ", diffs),
                        TargetInstance = secondary.InstanceName
                    });
                }
                else
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Login", ObjectName = name,
                        Status = "InSync",
                        TargetInstance = secondary.InstanceName
                    });
                }
            }
        }
        catch (Exception ex)
        {
            results.Add(new ValidationResult { ObjectType = "Login", ObjectName = "ERROR", Status = "Error", Detail = ex.Message, TargetInstance = secondary.InstanceName });
        }
        return results;
    }

    private async Task<List<ValidationResult>> ValidateRolesAsync(SqlInstance primary, SqlInstance secondary, HashSet<string> excludes)
    {
        var results = new List<ValidationResult>();
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            const string sql = @"
                SELECT r.name AS RoleName, m.name AS MemberName
                FROM sys.server_role_members rm
                JOIN sys.server_principals r ON rm.role_principal_id = r.principal_id
                JOIN sys.server_principals m ON rm.member_principal_id = m.principal_id
                WHERE m.name NOT LIKE 'NT %' AND m.name NOT LIKE '##%##' AND m.name <> 'sa'";

            var primaryRoles = (await primConn.QueryAsync<(string RoleName, string MemberName)>(sql)).ToList();

            // Build a set of "RoleName|MemberName" keys on the secondary for fast lookup
            var secondaryRoleSet = (await secConn.QueryAsync<(string RoleName, string MemberName)>(sql))
                .Select(r => $"{r.RoleName}|{r.MemberName}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Separate login existence check — lets us give a precise status
            var secondaryLoginNames = (await secConn.QueryAsync<string>(@"
                SELECT name FROM sys.server_principals
                WHERE type IN ('S','U','G')
                  AND name NOT LIKE '##%##'
                  AND name NOT IN ('sa')
                  AND name NOT LIKE 'NT %'"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var (roleName, memberName) in primaryRoles)
            {
                if (excludes.Contains(memberName)) continue;
                var key = $"{roleName}|{memberName}";
                string status, detail;

                if (secondaryRoleSet.Contains(key))
                {
                    status = "InSync";
                    detail = $"Role: {roleName}";
                }
                else if (secondaryLoginNames.Contains(memberName))
                {
                    // Login exists on secondary but the role is not granted
                    status = "Role granted diffs";
                    detail = $"Login '{memberName}' exists on secondary but is not a member of [{roleName}]";
                }
                else
                {
                    // Login does not exist on secondary at all
                    status = "Missing";
                    detail = $"Login '{memberName}' not found on secondary (expected role: {roleName})";
                }

                results.Add(new ValidationResult
                {
                    ObjectType = "ServerRole",
                    ObjectName = memberName,
                    Status = status,
                    Detail = detail,
                    TargetInstance = secondary.InstanceName
                });
            }
        }
        catch (Exception ex)
        {
            results.Add(new ValidationResult { ObjectType = "ServerRole", ObjectName = "ERROR", Status = "Error", Detail = ex.Message, TargetInstance = secondary.InstanceName });
        }
        return results;
    }

    private static async Task<List<ValidationResult>> ValidatePermissionsAsync(SqlInstance primary, SqlInstance secondary, HashSet<string> excludes)
    {
        var results = new List<ValidationResult>();
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            var comparisons = ServerPermissions.Compare(
                await ServerPermissions.ReadAsync(primConn), await ServerPermissions.ReadAsync(secConn), excludes);

            foreach (var item in comparisons)
            {
                // Every login has CONNECT SQL, so it is only worth a line when it differs.
                if (item.InSync && item.Permission.Permission == "CONNECT SQL") continue;

                var detail = item.Permission.Describe();
                if (!item.InSync && item.Blocked != null) detail += $" ({item.Blocked})";
                else if (!item.InSync && item.Current != null)
                    detail += $" (secondary has {(item.Permission with { State = item.Current }).Describe()})";

                results.Add(new ValidationResult
                {
                    ObjectType = "Permission",
                    ObjectName = item.Permission.Grantee,
                    Status = item.InSync ? "InSync" : item.Current == null ? "Missing" : "Differs",
                    Detail = detail,
                    TargetInstance = secondary.InstanceName
                });
            }
        }
        catch (Exception ex)
        {
            results.Add(new ValidationResult { ObjectType = "Permission", ObjectName = "ERROR", Status = "Error", Detail = ex.Message, TargetInstance = secondary.InstanceName });
        }
        return results;
    }

    private async Task<List<ValidationResult>> ValidateJobsAsync(SqlInstance primary, SqlInstance secondary, HashSet<string> excludes)
    {
        var results = new List<ValidationResult>();
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            const string sql = "SELECT name AS Name, enabled AS Enabled FROM msdb.dbo.sysjobs ORDER BY name";

            var primaryJobs   = (await primConn.QueryAsync<(string Name, bool Enabled)>(sql))
                                  .ToDictionary(r => r.Name, r => r.Enabled, StringComparer.OrdinalIgnoreCase);
            var secondaryJobs = (await secConn.QueryAsync<(string Name, bool Enabled)>(sql))
                                  .ToDictionary(r => r.Name, r => r.Enabled, StringComparer.OrdinalIgnoreCase);

            foreach (var (name, _) in primaryJobs)
            {
                if (excludes.Contains(name)) continue;
                if (!secondaryJobs.TryGetValue(name, out var secEnabled))
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Job", ObjectName = name,
                        Status = "Missing", TargetInstance = secondary.InstanceName
                    });
                }
                else if (secEnabled)
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Job", ObjectName = name,
                        Status = "Differs",
                        Detail = "Enabled on the secondary; jobs should be disabled there",
                        TargetInstance = secondary.InstanceName
                    });
                }
                else
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Job", ObjectName = name,
                        Status = "InSync", TargetInstance = secondary.InstanceName
                    });
                }
            }
        }
        catch (Exception ex)
        {
            results.Add(new ValidationResult { ObjectType = "Job", ObjectName = "ERROR", Status = "Error", Detail = ex.Message, TargetInstance = secondary.InstanceName });
        }
        return results;
    }

    private async Task<List<ValidationResult>> ValidateOperatorsAsync(SqlInstance primary, SqlInstance secondary)
    {
        var results = new List<ValidationResult>();
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            const string sql = "SELECT name AS Name, enabled AS Enabled FROM msdb.dbo.sysoperators";

            var primaryOps   = (await primConn.QueryAsync<(string Name, bool Enabled)>(sql))
                                 .ToDictionary(r => r.Name, r => r.Enabled, StringComparer.OrdinalIgnoreCase);
            var secondaryOps = (await secConn.QueryAsync<(string Name, bool Enabled)>(sql))
                                 .ToDictionary(r => r.Name, r => r.Enabled, StringComparer.OrdinalIgnoreCase);

            foreach (var (name, enabled) in primaryOps)
            {
                if (!secondaryOps.TryGetValue(name, out var secEnabled))
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Operator", ObjectName = name,
                        Status = "Missing", TargetInstance = secondary.InstanceName
                    });
                }
                else if (enabled != secEnabled)
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Operator", ObjectName = name,
                        Status = "Differs",
                        Detail = $"Primary: {(enabled ? "Enabled" : "Disabled")}  |  Secondary: {(secEnabled ? "Enabled" : "Disabled")}",
                        TargetInstance = secondary.InstanceName
                    });
                }
                else
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "Operator", ObjectName = name,
                        Status = "InSync", TargetInstance = secondary.InstanceName
                    });
                }
            }
        }
        catch (Exception ex)
        {
            results.Add(new ValidationResult { ObjectType = "Operator", ObjectName = "ERROR", Status = "Error", Detail = ex.Message, TargetInstance = secondary.InstanceName });
        }
        return results;
    }

    private class LinkedServerSummary
    {
        public string Name { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string ProviderName { get; set; } = string.Empty;
        public string DataSource { get; set; } = string.Empty;
    }

    private async Task<List<ValidationResult>> ValidateLinkedServersAsync(SqlInstance primary, SqlInstance secondary)
    {
        var results = new List<ValidationResult>();
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            const string sql = @"
                SELECT s.name       AS Name,
                       s.product    AS ProductName,
                       s.provider   AS ProviderName,
                       s.data_source AS DataSource
                FROM sys.servers s
                WHERE s.is_linked = 1
                  AND s.name <> @@SERVERNAME";

            var primaryServers = (await primConn.QueryAsync<LinkedServerSummary>(sql))
                .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);
            var secondaryServers = (await secConn.QueryAsync<LinkedServerSummary>(sql))
                .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

            foreach (var (name, prim) in primaryServers)
            {
                if (!secondaryServers.TryGetValue(name, out var sec))
                {
                    results.Add(new ValidationResult
                    {
                        ObjectType = "LinkedServer", ObjectName = name,
                        Status = "Missing",
                        Detail = "Linked server does not exist on secondary",
                        TargetInstance = secondary.InstanceName
                    });
                }
                else
                {
                    var diffs = new List<string>();
                    if (!string.Equals(prim.ProviderName, sec.ProviderName, StringComparison.OrdinalIgnoreCase))
                        diffs.Add($"Provider: {prim.ProviderName} vs {sec.ProviderName}");
                    if (!string.Equals(prim.DataSource, sec.DataSource, StringComparison.OrdinalIgnoreCase))
                        diffs.Add($"DataSource: {prim.DataSource} vs {sec.DataSource}");
                    // Product name is intentionally not compared: the sync creates linked servers with
                    // @srvproduct = '' so provider/data source are honoured, so it always differs.

                    if (diffs.Count > 0)
                    {
                        results.Add(new ValidationResult
                        {
                            ObjectType = "LinkedServer", ObjectName = name,
                            Status = "Differs",
                            Detail = string.Join("  |  ", diffs),
                            TargetInstance = secondary.InstanceName
                        });
                    }
                    else
                    {
                        results.Add(new ValidationResult
                        {
                            ObjectType = "LinkedServer", ObjectName = name,
                            Status = "InSync",
                            TargetInstance = secondary.InstanceName
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            results.Add(new ValidationResult { ObjectType = "LinkedServer", ObjectName = "ERROR", Status = "Error", Detail = ex.Message, TargetInstance = secondary.InstanceName });
        }
        return results;
    }
}
