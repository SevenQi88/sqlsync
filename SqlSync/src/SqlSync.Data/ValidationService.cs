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

    // Compares either the objects that SqlSync can sync, or the ones it never copies.
    public async Task<List<ValidationResult>> ValidateGroupAsync(int groupId, bool notSynced = false)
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

            if (notSynced)
            {
                results.AddRange(await ValidateNotSyncedAsync(primary, secondary));
                continue;
            }

            results.AddRange(await ValidateLoginsAsync(primary, secondary, excludedLogins));
            results.AddRange(await ValidateRolesAsync(primary, secondary, excludedLogins));
            results.AddRange(await ValidatePermissionsAsync(primary, secondary, excludedLogins));
            results.AddRange(await ValidateJobsAsync(primary, secondary, excludedJobs));
            results.AddRange(await ValidateOperatorsAsync(primary, secondary));
            results.AddRange(await ValidateLinkedServersAsync(primary, secondary));
            results.AddRange(await ValidateOtherObjectsAsync(primary, secondary));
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

    private static ValidationResult Row(string type, string name, string status, string detail, SqlInstance secondary) =>
        new() { ObjectType = type, ObjectName = name, Status = status, Detail = detail, TargetInstance = secondary.InstanceName };

    // Each kind of object is read separately, so an error in one does not hide the others.
    private static async Task CheckAsync(List<ValidationResult> results, string type, SqlInstance primary, SqlInstance secondary,
        Func<SqlConnection, SqlConnection, Task> compare)
    {
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);
            await compare(primConn, secConn);
        }
        catch (Exception ex) { results.Add(Row(type, "ERROR", "Error", ex.Message, secondary)); }
    }

    // Custom messages, alerts, proxies and Database Mail.
    private static async Task<List<ValidationResult>> ValidateOtherObjectsAsync(SqlInstance primary, SqlInstance secondary)
    {
        var results = new List<ValidationResult>();
        Task Check(string type, Func<SqlConnection, SqlConnection, Task> compare) => CheckAsync(results, type, primary, secondary, compare);

        await Check("Message", async (prim, sec) =>
        {
            foreach (var (m, status, detail) in UserMessages.Compare(await UserMessages.ReadAsync(prim), await UserMessages.ReadAsync(sec)))
                results.Add(Row("Message", m.MessageId.ToString(), status, detail, secondary));
        });
        await Check("Alert", async (prim, sec) =>
        {
            const string sql = "SELECT name FROM msdb.dbo.sysalerts ORDER BY name";
            var existing = (await sec.QueryAsync<string>(sql)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in (await prim.QueryAsync<string>(sql)).Where(n => !existing.Contains(n)))
                results.Add(Row("Alert", name, "Missing", "Not found on secondary", secondary));
        });
        await Check("Proxy", async (prim, sec) =>
        {
            foreach (var (p, status, detail) in AgentProxies.Compare(await AgentProxies.ReadAsync(prim), await AgentProxies.ReadAsync(sec)))
                results.Add(Row("Proxy", p.Name, status, detail, secondary));
        });
        await Check("DatabaseMail", async (prim, sec) =>
        {
            var source = await MailObjects.ReadAsync(prim);
            var target = await MailObjects.ReadAsync(sec);
            foreach (var (a, status, detail) in MailObjects.CompareAccounts(source, target))
                results.Add(Row("DatabaseMail", a.Name, status, detail, secondary));
            foreach (var (p, status, detail) in MailObjects.CompareProfiles(source, target))
                results.Add(Row("DatabaseMail", p.Name, status, detail, secondary));
        });
        return results;
    }

    // Objects that SqlSync never copies, so any difference has to be fixed by hand.
    private static async Task<List<ValidationResult>> ValidateNotSyncedAsync(SqlInstance primary, SqlInstance secondary)
    {
        var results = new List<ValidationResult>();
        Task Check(string type, Func<SqlConnection, SqlConnection, SqlInstance, Task<List<ValidationResult>>> compare) =>
            CheckAsync(results, type, primary, secondary, async (prim, sec) =>
            {
                await RequireViewDefinitionAsync(prim);
                await RequireViewDefinitionAsync(sec);
                results.AddRange(await compare(prim, sec, secondary));
            });

        await Check("Certificate", CompareCertificatesAsync);
        await Check("ServerSetting", CompareSettingsAsync);
        await Check("ServerTrigger", CompareTriggersAsync);
        await Check("Credential", CompareCredentialsAsync);
        await Check("PublicPermission", ComparePublicPermissionsAsync);
        return results;
    }

    // Without this permission SQL Server hides rows instead of failing, so objects would silently be left out.
    private static async Task RequireViewDefinitionAsync(SqlConnection conn)
    {
        if (await conn.ExecuteScalarAsync<int?>("SELECT HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION')") != 1)
            throw new InvalidOperationException($"SqlSync's login on '{conn.DataSource}' needs VIEW ANY DEFINITION for this check.");
    }

    private const string NotCopied = "SqlSync does not copy this.";

    // Server-level triggers, such as logon triggers.
    private static async Task<List<ValidationResult>> CompareTriggersAsync(SqlConnection prim, SqlConnection sec, SqlInstance secondary)
    {
        const string sql = @"
            SELECT t.name AS Name, t.is_disabled AS IsDisabled, m.definition AS Definition
            FROM sys.server_triggers t LEFT JOIN sys.server_sql_modules m ON m.object_id = t.object_id
            WHERE t.is_ms_shipped = 0 ORDER BY t.name";
        var existing = (await sec.QueryAsync<(string Name, bool IsDisabled, string? Definition)>(sql)).ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        return (await prim.QueryAsync<(string Name, bool IsDisabled, string? Definition)>(sql)).Select(p =>
        {
            if (!existing.TryGetValue(p.Name, out var s))
                return Row("ServerTrigger", p.Name, "Missing", $"Not found on secondary. {NotCopied}", secondary);
            var diffs = new List<string>();
            if (p.Definition?.Trim() != s.Definition?.Trim()) diffs.Add("code");
            if (p.IsDisabled != s.IsDisabled) diffs.Add("enabled state");
            if (diffs.Count > 0)
                return Row("ServerTrigger", p.Name, "Differs", $"Different {string.Join(", ", diffs)}. {NotCopied}", secondary);
            return Row("ServerTrigger", p.Name, "InSync", p.Definition == null ? "Its code is hidden and was not compared." : "", secondary);
        }).ToList();
    }

    // Credentials, except those used by a SQL Agent proxy, which are synced together with the proxy.
    private static async Task<List<ValidationResult>> CompareCredentialsAsync(SqlConnection prim, SqlConnection sec, SqlInstance secondary)
    {
        const string sql = "SELECT name AS Name, credential_identity AS [Identity] FROM sys.credentials";
        var existing = (await sec.QueryAsync<(string Name, string Identity)>(sql)).ToDictionary(c => c.Name, c => c.Identity, StringComparer.OrdinalIgnoreCase);
        return (await prim.QueryAsync<(string Name, string Identity)>(
                sql + " WHERE credential_id NOT IN (SELECT credential_id FROM msdb.dbo.sysproxies) ORDER BY name")).Select(p =>
        {
            if (!existing.TryGetValue(p.Name, out var identity))
                return Row("Credential", p.Name, "Missing", $"Not found on secondary. {NotCopied}", secondary);
            return string.Equals(p.Identity, identity, StringComparison.OrdinalIgnoreCase)
                ? Row("Credential", p.Name, "InSync", "Passwords cannot be compared.", secondary)
                : Row("Credential", p.Name, "Differs", $"Primary: {p.Identity}, secondary: {identity}. {NotCopied}", secondary);
        }).ToList();
    }

    // Permissions of the public role, which every login has. Only differences get a line, in both directions,
    // because a permission that was removed on the primary is still open to everyone on the secondary.
    private static async Task<List<ValidationResult>> ComparePublicPermissionsAsync(SqlConnection prim, SqlConnection sec, SqlInstance secondary)
    {
        const string sql = @"
            SELECT DISTINCT pe.permission_name + CASE WHEN pe.class = 100 THEN ''
                       ELSE ' ON ' + pe.class_desc + ' ' + COALESCE(e.name, t.name, CAST(pe.major_id AS VARCHAR(12))) END COLLATE DATABASE_DEFAULT AS Name,
                   pe.state_desc COLLATE DATABASE_DEFAULT AS State
            FROM sys.server_permissions pe
            LEFT JOIN sys.endpoints e ON pe.class = 105 AND e.endpoint_id = pe.major_id
            LEFT JOIN sys.server_principals t ON pe.class = 101 AND t.principal_id = pe.major_id
            WHERE pe.grantee_principal_id = SUSER_ID('public')";
        async Task<Dictionary<string, string>> Read(SqlConnection conn) =>
            (await conn.QueryAsync<(string Name, string State)>(sql)).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(p => p.State).Order()), StringComparer.OrdinalIgnoreCase);

        var source = await Read(prim);
        var target = await Read(sec);
        return source.Keys.Union(target.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(name => source.GetValueOrDefault(name) != target.GetValueOrDefault(name))
            .Select(name => Row("PublicPermission", name, target.ContainsKey(name) ? "Differs" : "Missing",
                $"Primary: {source.GetValueOrDefault(name) ?? "none"}, secondary: {target.GetValueOrDefault(name) ?? "none"}. {NotCopied}", secondary))
            .ToList();
    }

    // Certificates in master, matched by thumbprint. Without its certificate an encrypted database cannot be opened.
    private static async Task<List<ValidationResult>> CompareCertificatesAsync(SqlConnection prim, SqlConnection sec, SqlInstance secondary)
    {
        const string sql = @"
            SELECT name AS Name, CONVERT(VARCHAR(100), thumbprint, 2) AS Thumbprint,
                   CAST(CASE WHEN pvt_key_encryption_type = 'NA' THEN 0 ELSE 1 END AS BIT) AS HasPrivateKey
            FROM master.sys.certificates WHERE name NOT LIKE '##%' ORDER BY name";
        var existing = (await sec.QueryAsync<(string Name, string Thumbprint, bool HasPrivateKey)>(sql)).ToLookup(c => c.Thumbprint);
        var databases = (await prim.QueryAsync<(string Thumbprint, string Database)>(@"
            SELECT CONVERT(VARCHAR(100), encryptor_thumbprint, 2), DB_NAME(database_id)
            FROM sys.dm_database_encryption_keys WHERE DB_NAME(database_id) <> 'tempdb'")).ToLookup(d => d.Thumbprint, d => d.Database);

        return (await prim.QueryAsync<(string Name, string Thumbprint, bool HasPrivateKey)>(sql)).Select(c =>
        {
            var usedBy = databases[c.Thumbprint].ToList();
            var use = usedBy.Count == 0 ? "" : $" Encrypts: {string.Join(", ", usedBy)}. They cannot be restored or opened without it.";
            if (!existing.Contains(c.Thumbprint))
                return Row("Certificate", c.Name, "Missing", $"No certificate with the same thumbprint on secondary.{use} {NotCopied}", secondary);
            return c.HasPrivateKey && !existing[c.Thumbprint].Any(s => s.HasPrivateKey)
                ? Row("Certificate", c.Name, "Differs", $"The secondary has it without its private key.{use} {NotCopied}", secondary)
                : Row("Certificate", c.Name, "InSync", usedBy.Count == 0 ? "" : $"Encrypts: {string.Join(", ", usedBy)}", secondary);
        }).ToList();
    }

    // sp_configure settings that both versions have. Only differences get a line.
    private static async Task<List<ValidationResult>> CompareSettingsAsync(SqlConnection prim, SqlConnection sec, SqlInstance secondary)
    {
        const string sql = "SELECT name, CAST(value_in_use AS BIGINT) FROM sys.configurations ORDER BY name";
        var existing = (await sec.QueryAsync<(string Name, long Value)>(sql)).ToDictionary(s => s.Name, s => s.Value, StringComparer.OrdinalIgnoreCase);
        return (await prim.QueryAsync<(string Name, long Value)>(sql))
            .Where(p => existing.TryGetValue(p.Name, out var value) && value != p.Value)
            .Select(p => Row("ServerSetting", p.Name, "Differs", $"Primary: {p.Value}, secondary: {existing[p.Name]}. {NotCopied}", secondary))
            .ToList();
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
