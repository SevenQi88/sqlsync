using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlSync.Data;

public class MailAccount
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string EmailAddress { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? ReplyTo { get; set; }
    public string ServerType { get; set; } = string.Empty;
    public string ServerName { get; set; } = string.Empty;
    public int Port { get; set; }
    public string? Username { get; set; }
    public bool UseDefaultCredentials { get; set; }
    public bool EnableSsl { get; set; }
}

public class MailProfile
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    // Accounts in the order they are tried.
    public List<(string Account, int Sequence)> Accounts { get; set; } = new();
    // msdb users and roles that may use the profile ("public" = everyone).
    public List<(string Principal, bool IsDefault)> Principals { get; set; } = new();
}

// The Database Mail accounts and profiles of one instance. Used by both sync and Validate.
public record MailObjects(List<MailAccount> Accounts, List<MailProfile> Profiles)
{
    public static async Task<MailObjects> ReadAsync(SqlConnection conn)
    {
        var accounts = (await conn.QueryAsync<MailAccount>(@"
            SELECT a.name AS Name, a.description AS Description, a.email_address AS EmailAddress, a.display_name AS DisplayName,
                   a.replyto_address AS ReplyTo, s.servertype AS ServerType, s.servername AS ServerName, s.port AS Port,
                   s.username AS Username, s.use_default_credentials AS UseDefaultCredentials, s.enable_ssl AS EnableSsl
            FROM msdb.dbo.sysmail_account a
            JOIN msdb.dbo.sysmail_server s ON s.account_id = a.account_id
            ORDER BY a.name")).ToList();

        var profiles = (await conn.QueryAsync<MailProfile>(
            "SELECT name AS Name, description AS Description FROM msdb.dbo.sysmail_profile ORDER BY name")).ToList();

        var links = (await conn.QueryAsync<(string Profile, string Account, int Sequence)>(@"
            SELECT p.name, a.name, pa.sequence_number
            FROM msdb.dbo.sysmail_profileaccount pa
            JOIN msdb.dbo.sysmail_profile p ON p.profile_id = pa.profile_id
            JOIN msdb.dbo.sysmail_account a ON a.account_id = pa.account_id
            ORDER BY pa.sequence_number")).ToLookup(l => l.Profile);

        var principals = (await conn.QueryAsync<(string Profile, string Principal, bool IsDefault)>(@"
            SELECT p.name, CASE WHEN pp.principal_sid = 0x00 THEN N'public' ELSE dp.name END, pp.is_default
            FROM msdb.dbo.sysmail_principalprofile pp
            JOIN msdb.dbo.sysmail_profile p ON p.profile_id = pp.profile_id
            LEFT JOIN msdb.sys.database_principals dp ON dp.sid = pp.principal_sid
            WHERE pp.principal_sid = 0x00 OR dp.name IS NOT NULL")).ToLookup(l => l.Profile);

        foreach (var profile in profiles)
        {
            profile.Accounts = links[profile.Name].Select(l => (l.Account, l.Sequence)).ToList();
            profile.Principals = principals[profile.Name].Select(l => (l.Principal, l.IsDefault)).ToList();
        }
        return new MailObjects(accounts, profiles);
    }

    // Existing accounts and profiles are never changed, because their sender names are often different on each server.
    private const string KeptNote = "The secondary's own settings are kept.";

    public static List<ObjectComparison<MailAccount>> CompareAccounts(MailObjects primary, MailObjects secondary)
    {
        var existing = secondary.Accounts.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
        return primary.Accounts.Select(p =>
        {
            if (!existing.TryGetValue(p.Name, out var s))
                return new ObjectComparison<MailAccount>(p, "Missing", "Mail account" + (p.Username == null ? "" : " (its password must be entered by hand)"));

            var diffs = new List<string>();
            if (!Same(p.EmailAddress, s.EmailAddress)) diffs.Add("email address");
            if (!Same(p.DisplayName, s.DisplayName)) diffs.Add("display name");
            if (!Same(p.ReplyTo, s.ReplyTo)) diffs.Add("reply address");
            if (!Same(p.ServerName, s.ServerName) || p.Port != s.Port) diffs.Add("mail server");
            if (!Same(p.Username, s.Username) || p.UseDefaultCredentials != s.UseDefaultCredentials) diffs.Add("sign-in");
            if (p.EnableSsl != s.EnableSsl) diffs.Add("SSL");
            return diffs.Count == 0
                ? new ObjectComparison<MailAccount>(p, "InSync", "Mail account")
                : new ObjectComparison<MailAccount>(p, "Differs", $"Mail account: different {string.Join(", ", diffs)}. {KeptNote}");
        }).ToList();
    }

    public static List<ObjectComparison<MailProfile>> CompareProfiles(MailObjects primary, MailObjects secondary)
    {
        var existing = secondary.Profiles.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        return primary.Profiles.Select(p =>
        {
            if (!existing.TryGetValue(p.Name, out var s))
                return new ObjectComparison<MailProfile>(p, "Missing", "Mail profile");
            return p.Accounts.Select(a => a.Account).SequenceEqual(s.Accounts.Select(a => a.Account), StringComparer.OrdinalIgnoreCase)
                ? new ObjectComparison<MailProfile>(p, "InSync", "Mail profile")
                : new ObjectComparison<MailProfile>(p, "Differs", $"Mail profile: different accounts. {KeptNote}");
        }).ToList();
    }

    private static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);
}
