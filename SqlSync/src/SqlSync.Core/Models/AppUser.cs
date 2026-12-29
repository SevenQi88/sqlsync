namespace SqlSync.Core.Models;

public class AppUser
{
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = "User";
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    // Set when this record is an Active Directory user or group, which signs in with Windows and has no password here.
    // All members of a group get the role and sync groups of its record. The SID stays the same after a rename.
    public string? WindowsSid { get; set; }
    public bool IsWindowsGroup { get; set; }
    public bool IsWindows => WindowsSid != null;

    public const string SysAdmin = "SysAdmin";

    // Someone who matches several records gets the highest role among them.
    public static string HighestRole(IEnumerable<AppUser> users) => users.Any(u => u.Role == SysAdmin) ? SysAdmin : "User";
}
