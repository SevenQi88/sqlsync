using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;

namespace SqlSync.SyncEngine.Modules;

// Copies what alerts and jobs depend on: custom messages, Database Mail, and SQL Agent proxies with their
// credentials. All of it is one transaction: if one object fails, nothing in this group is copied.
// Runs before alerts and jobs. Existing mail objects, proxies and credentials are never changed, because
// they can differ on purpose. Passwords cannot be read, so they are not copied.
public class SupportObjectSyncModule : ISyncModule
{
    private readonly ILogger<SupportObjectSyncModule> _logger;
    public string ModuleName => "SupportObjects";

    public SupportObjectSyncModule(ILogger<SupportObjectSyncModule> logger) => _logger = logger;

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        var current = "group";
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);
            await secConn.OpenAsync();

            var messages = UserMessages.Compare(await UserMessages.ReadAsync(primConn), await UserMessages.ReadAsync(secConn));
            var mailSource = await MailObjects.ReadAsync(primConn);
            var mailTarget = await MailObjects.ReadAsync(secConn);
            var proxies = AgentProxies.Compare(await AgentProxies.ReadAsync(primConn), await AgentProxies.ReadAsync(secConn));
            var mailIsOff = await secConn.ExecuteScalarAsync<int>(
                "SELECT CAST(value_in_use AS INT) FROM sys.configurations WHERE name = 'Database Mail XPs'") == 0;

            // Disposing the transaction without a commit undoes everything.
            using var tx = secConn.BeginTransaction();
            var done = new List<SyncItem>();
            var unchanged = 0;

            foreach (var (message, status, detail) in messages)
            {
                if (status == "InSync") { unchanged++; continue; }
                var name = $"{message.MessageId} ({message.Language})";
                current = $"message {name}";
                await AddMessageAsync(tx, message, replace: status == "Differs");
                done.Add(status == "Missing"
                    ? new SyncItem("Created", name, $"Created message {name}")
                    : new SyncItem("Updated", name, $"Updated message {message.MessageId}, {detail}"));
            }

            foreach (var (account, status, _) in MailObjects.CompareAccounts(mailSource, mailTarget))
            {
                if (status != "Missing") { unchanged++; continue; }
                current = $"mail account [{account.Name}]";
                done.Add(new SyncItem("Created", account.Name, $"Created mail account: {account.Name}.{await AddMailAccountAsync(tx, account)}"));
            }

            foreach (var (profile, status, _) in MailObjects.CompareProfiles(mailSource, mailTarget))
            {
                if (status != "Missing") { unchanged++; continue; }
                current = $"mail profile [{profile.Name}]";
                var note = await AddMailProfileAsync(tx, profile);
                if (mailIsOff) note += " Database Mail is turned off on the secondary ('Database Mail XPs').";
                done.Add(new SyncItem("Created", profile.Name, $"Created mail profile: {profile.Name}.{note}"));
            }

            foreach (var (proxy, status, _) in proxies)
            {
                if (status != "Missing") { unchanged++; continue; }
                current = $"proxy [{proxy.Name}]";
                done.Add(new SyncItem("Created", proxy.Name, $"Created proxy: {proxy.Name}.{await AddProxyAsync(tx, proxy)}"));
            }

            current = "group";
            tx.Commit();

            // Reported only now, because until the commit nothing was really copied.
            result.Items.AddRange(done);
            result.ObjectsCreated = done.Count(i => i.Action == "Created");
            result.ObjectsUpdated = done.Count(i => i.Action == "Updated");
            result.ObjectsUnchanged = unchanged;
            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = $"No custom messages, Database Mail or proxies were copied, because {current} failed: {ex.Message}";
            _logger.LogError(ex, "SupportObjectSyncModule failed at {Object}", current);
        }
        return result;
    }

    // Severity and the event log setting belong to the whole message and are set through its English version.
    private static Task AddMessageAsync(SqlTransaction tx, UserMessage message, bool replace) =>
        tx.Connection.ExecuteAsync(@"
            EXEC sp_addmessage @msgnum = @MessageId, @severity = @Severity, @msgtext = @Text,
                               @lang = @Language, @with_log = @WithLog, @replace = @Replace",
            new
            {
                message.MessageId, message.Severity, message.Text, message.Language,
                WithLog = message.LanguageId == UserMessage.English && message.IsLogged ? "TRUE" : "FALSE",
                Replace = replace ? "replace" : null
            }, tx);

    private static async Task<string> AddMailAccountAsync(SqlTransaction tx, MailAccount account)
    {
        await tx.Connection.ExecuteAsync(@"
            EXEC msdb.dbo.sysmail_add_account_sp
                @account_name = @Name, @description = @Description, @email_address = @EmailAddress,
                @display_name = @DisplayName, @replyto_address = @ReplyTo, @mailserver_type = @ServerType,
                @mailserver_name = @ServerName, @port = @Port, @username = @Username,
                @use_default_credentials = @UseDefaultCredentials, @enable_ssl = @EnableSsl", account, tx);
        return account.Username == null ? "" : " PASSWORD NEEDED: enter the SMTP password on the secondary.";
    }

    // Returns a note about anything left out.
    private static async Task<string> AddMailProfileAsync(SqlTransaction tx, MailProfile profile)
    {
        var conn = tx.Connection;
        await conn.ExecuteAsync("EXEC msdb.dbo.sysmail_add_profile_sp @profile_name = @Name, @description = @Description",
            new { profile.Name, profile.Description }, tx);

        foreach (var (account, sequence) in profile.Accounts)
            await conn.ExecuteAsync("EXEC msdb.dbo.sysmail_add_profileaccount_sp @profile_name = @Name, @account_name = @account, @sequence_number = @sequence",
                new { profile.Name, account, sequence }, tx);

        var skipped = new List<string>();
        foreach (var (principal, isDefault) in profile.Principals)
        {
            if (principal != "public" && !await ExistsAsync(tx, "msdb.sys.database_principals", principal)) { skipped.Add(principal); continue; }

            // Making this profile the default would take that away from the one the secondary uses now.
            var hasDefault = await conn.ExecuteScalarAsync<int>(@"
                SELECT COUNT(*) FROM msdb.dbo.sysmail_principalprofile
                WHERE is_default = 1 AND principal_sid = CASE WHEN @principal = N'public' THEN 0x00
                      ELSE (SELECT sid FROM msdb.sys.database_principals WHERE name = @principal) END", new { principal }, tx) > 0;
            await conn.ExecuteAsync("EXEC msdb.dbo.sysmail_add_principalprofile_sp @principal_name = @principal, @profile_name = @Name, @is_default = @isDefault",
                new { principal, profile.Name, isDefault = isDefault && !hasDefault }, tx);
        }
        return LeftOut(skipped);
    }

    // Returns a note about what is left to do.
    private static async Task<string> AddProxyAsync(SqlTransaction tx, AgentProxy proxy)
    {
        var conn = tx.Connection;
        var note = "";

        var identity = await conn.ExecuteScalarAsync<string?>(
            "SELECT credential_identity FROM sys.credentials WHERE name = @CredentialName", new { proxy.CredentialName }, tx);
        if (identity == null)
        {
            await conn.ExecuteAsync(
                $"CREATE CREDENTIAL {SqlName.Quote(proxy.CredentialName)} WITH IDENTITY = N'{proxy.CredentialIdentity.Replace("'", "''")}'", transaction: tx);
            note = $" PASSWORD NEEDED: enter the password of credential [{proxy.CredentialName}] on the secondary.";
        }
        else if (!string.Equals(identity, proxy.CredentialIdentity, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"credential [{proxy.CredentialName}] on the secondary uses a different account ({identity}).");

        await conn.ExecuteAsync("EXEC msdb.dbo.sp_add_proxy @proxy_name = @Name, @enabled = @Enabled, @description = @Description, @credential_name = @CredentialName",
            new { proxy.Name, proxy.Enabled, proxy.Description, proxy.CredentialName }, tx);

        var available = (await conn.QueryAsync<string>("SELECT subsystem FROM msdb.dbo.syssubsystems", transaction: tx))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skipped = proxy.Subsystems.Where(s => !available.Contains(s)).ToList();
        foreach (var subsystem in proxy.Subsystems.Where(available.Contains))
            await conn.ExecuteAsync("EXEC msdb.dbo.sp_grant_proxy_to_subsystem @proxy_name = @Name, @subsystem_name = @subsystem",
                new { proxy.Name, subsystem }, tx);

        foreach (var (kind, user) in proxy.Users)
        {
            if (!await ExistsAsync(tx, kind == 2 ? "msdb.sys.database_principals" : "sys.server_principals", user)) { skipped.Add(user); continue; }
            var parameter = kind switch { 1 => "@fixed_server_role", 2 => "@msdb_role", _ => "@login_name" };
            await conn.ExecuteAsync($"EXEC msdb.dbo.sp_grant_login_to_proxy @proxy_name = @Name, {parameter} = @user", new { proxy.Name, user }, tx);
        }
        return note + LeftOut(skipped);
    }

    private static async Task<bool> ExistsAsync(SqlTransaction tx, string view, string name) =>
        await tx.Connection.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {view} WHERE name = @name", new { name }, tx) > 0;

    private static string LeftOut(List<string> names) =>
        names.Count == 0 ? "" : $" Not on the secondary, so left out: {string.Join(", ", names)}.";
}
