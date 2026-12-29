using System.Security.Claims;

namespace SqlSync.Web.Services;

public static class UserClaims
{
    // One claim for each AD user or group record that let a Windows account in. Absent for username and password sign-in.
    public const string WindowsRecordId = "WindowsRecordId";

    // The AppUsers record that owns whatever this user creates.
    public static int GetUserId(this ClaimsPrincipal user) => int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    // Every AppUsers record that gives this user access: their own and those of their AD groups.
    public static int[] GetUserIds(this ClaimsPrincipal user) =>
        user.IsWindowsUser() ? user.FindAll(WindowsRecordId).Select(c => int.Parse(c.Value)).ToArray() : new[] { user.GetUserId() };

    public static bool IsWindowsUser(this ClaimsPrincipal user) => user.HasClaim(c => c.Type == WindowsRecordId);
}
