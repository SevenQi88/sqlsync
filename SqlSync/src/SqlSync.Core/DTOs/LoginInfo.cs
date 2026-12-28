namespace SqlSync.Core.DTOs;

public class LoginInfo
{
    public string LoginName { get; set; } = string.Empty;
    public byte[]? Sid { get; set; }
    public string LoginType { get; set; } = string.Empty; // S=SQL, U=Windows, G=WindowsGroup
    public bool IsDisabled { get; set; }
    public string DefaultDatabase { get; set; } = "master";
    public byte[]? PasswordHash { get; set; }
    public bool IsMustChange { get; set; }
    public bool IsPolicyChecked { get; set; }      // SQL logins only: CHECK_POLICY
    public bool IsExpirationChecked { get; set; }  // SQL logins only: CHECK_EXPIRATION
}
