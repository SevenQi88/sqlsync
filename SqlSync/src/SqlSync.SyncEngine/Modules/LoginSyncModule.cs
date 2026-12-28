using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.DTOs;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.SyncEngine.Modules;

public class LoginSyncModule : ISyncModule
{
    private readonly ILogger<LoginSyncModule> _logger;
    public string ModuleName => "Logins";

    public LoginSyncModule(ILogger<LoginSyncModule> logger) => _logger = logger;

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            var primaryLogins = await GetLoginsAsync(primConn);
            var secondaryLogins = (await GetLoginsAsync(secConn)).ToDictionary(l => l.LoginName, StringComparer.OrdinalIgnoreCase);

            var excludes = GetExcludeList(config.ExcludeLoginList);

            foreach (var login in primaryLogins)
            {
                if (excludes.Contains(login.LoginName)) { result.ObjectsSkipped++; continue; }

                try
                {
                    if (!secondaryLogins.ContainsKey(login.LoginName))
                    {
                        await CreateLoginAsync(secConn, login);
                        result.ObjectsCreated++;
                        result.Messages.Add($"Created login: {login.LoginName}");
                    }
                    else
                    {
                        var secLogin = secondaryLogins[login.LoginName];
                        bool updated = false;

                        if (login.LoginType == "S")
                        {
                            // Password policy flags — mirror the primary, only when they differ.
                            if (login.IsPolicyChecked != secLogin.IsPolicyChecked ||
                                login.IsExpirationChecked != secLogin.IsExpirationChecked)
                            {
                                // CHECK_EXPIRATION must be turned off before/with CHECK_POLICY OFF and
                                // requires CHECK_POLICY ON, so set both together in a valid order.
                                var policy = login.IsPolicyChecked ? "ON" : "OFF";
                                var expiration = login.IsExpirationChecked ? "ON" : "OFF";
                                await secConn.ExecuteAsync(login.IsPolicyChecked
                                    ? $"ALTER LOGIN {Q(login.LoginName)} WITH CHECK_POLICY = {policy}, CHECK_EXPIRATION = {expiration}"
                                    : $"ALTER LOGIN {Q(login.LoginName)} WITH CHECK_EXPIRATION = {expiration}, CHECK_POLICY = {policy}");
                                updated = true;
                                result.Messages.Add($"Updated password policy: {login.LoginName} (CHECK_POLICY={policy}, CHECK_EXPIRATION={expiration})");
                            }

                            // Password — only when the hash on the secondary differs from the primary.
                            if (login.PasswordHash != null &&
                                (secLogin.PasswordHash == null || !login.PasswordHash.AsSpan().SequenceEqual(secLogin.PasswordHash)))
                            {
                                await UpdateLoginPasswordAsync(secConn, login);
                                updated = true;
                                result.Messages.Add($"Synced password: {login.LoginName}");
                            }
                        }

                        // Sync enabled/disabled state
                        if (login.IsDisabled != secLogin.IsDisabled)
                        {
                            var state = login.IsDisabled ? "DISABLE" : "ENABLE";
                            await secConn.ExecuteAsync($"ALTER LOGIN {Q(login.LoginName)} {state}");
                            updated = true;
                            result.Messages.Add($"{(login.IsDisabled ? "Disabled" : "Enabled")} login: {login.LoginName}");
                        }

                        if (updated)
                            result.ObjectsUpdated++;
                        else
                            result.ObjectsUnchanged++;   // identical — nothing written to the secondary
                    }
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Messages.Add($"Failed login [{login.LoginName}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to sync login {Login}", login.LoginName);
                }
            }

            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _logger.LogError(ex, "LoginSyncModule failed");
        }
        return result;
    }

    private async Task<List<LoginInfo>> GetLoginsAsync(SqlConnection conn)
    {
        const string sql = @"
            SELECT
                sp.name           AS LoginName,
                sp.sid            AS Sid,
                sp.type           AS LoginType,
                sp.is_disabled    AS IsDisabled,
                sp.default_database_name AS DefaultDatabase,
                sl.password_hash  AS PasswordHash,
                CAST(LOGINPROPERTY(sp.name, 'IsMustChange') AS BIT) AS IsMustChange,
                CAST(ISNULL(sl.is_policy_checked, 0) AS BIT)     AS IsPolicyChecked,
                CAST(ISNULL(sl.is_expiration_checked, 0) AS BIT) AS IsExpirationChecked
            FROM sys.server_principals sp
            LEFT JOIN sys.sql_logins sl ON sp.principal_id = sl.principal_id
            WHERE sp.type IN ('S', 'U', 'G')
              AND sp.name NOT LIKE '##%##'
              AND sp.name NOT IN ('sa')
              AND sp.name NOT LIKE 'NT AUTHORITY\%'
              AND sp.name NOT LIKE 'NT SERVICE\%'
            ORDER BY sp.name";
        return (await conn.QueryAsync<LoginInfo>(sql)).ToList();
    }

    private async Task CreateLoginAsync(SqlConnection conn, LoginInfo login)
    {
        if (login.LoginType == "S" && login.PasswordHash != null)
        {
            var pwdHex = "0x" + BitConverter.ToString(login.PasswordHash).Replace("-", "");
            var sidHex = login.Sid != null ? "0x" + BitConverter.ToString(login.Sid).Replace("-", "") : null;
            // Mirror the primary's password policy flags instead of forcing them off.
            var policy = login.IsPolicyChecked ? "ON" : "OFF";
            var expiration = login.IsExpirationChecked ? "ON" : "OFF";
            var sql = sidHex != null
                ? $"CREATE LOGIN {Q(login.LoginName)} WITH PASSWORD = {pwdHex} HASHED, SID = {sidHex}, DEFAULT_DATABASE = {Q(login.DefaultDatabase ?? "master")}, CHECK_POLICY = {policy}, CHECK_EXPIRATION = {expiration}"
                : $"CREATE LOGIN {Q(login.LoginName)} WITH PASSWORD = {pwdHex} HASHED, DEFAULT_DATABASE = {Q(login.DefaultDatabase ?? "master")}, CHECK_POLICY = {policy}, CHECK_EXPIRATION = {expiration}";
            await conn.ExecuteAsync(sql);
        }
        else if (login.LoginType is "U" or "G")
        {
            await conn.ExecuteAsync(
                $"CREATE LOGIN {Q(login.LoginName)} FROM WINDOWS WITH DEFAULT_DATABASE = {Q(login.DefaultDatabase ?? "master")}");
        }

        if (login.IsDisabled)
            await conn.ExecuteAsync($"ALTER LOGIN {Q(login.LoginName)} DISABLE");
    }

    // Sets only the password hash; the policy flags are synced separately so they are left as they are.
    private async Task UpdateLoginPasswordAsync(SqlConnection conn, LoginInfo login)
    {
        if (login.PasswordHash == null) return;
        var pwdHex = "0x" + BitConverter.ToString(login.PasswordHash).Replace("-", "");
        await conn.ExecuteAsync($"ALTER LOGIN {Q(login.LoginName)} WITH PASSWORD = {pwdHex} HASHED");
    }

    // Bracket-quotes an identifier (equivalent to QUOTENAME), so names containing ']' can't break the statement.
    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    private HashSet<string> GetExcludeList(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new(), StringComparer.OrdinalIgnoreCase);
}
