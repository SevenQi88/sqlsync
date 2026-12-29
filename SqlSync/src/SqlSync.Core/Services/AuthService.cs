using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Core.Services;

public class AuthService
{
    private readonly IUserRepository _userRepo;

    public AuthService(IUserRepository userRepo) => _userRepo = userRepo;

    public string HashPassword(string plainText)
        => BCrypt.Net.BCrypt.HashPassword(plainText, workFactor: 12);

    public bool VerifyPassword(string plainText, string hash)
        => BCrypt.Net.BCrypt.Verify(plainText, hash);

    public async Task<AppUser?> ValidateCredentialsAsync(string username, string password)
    {
        var user = await _userRepo.GetByUsernameAsync(username);
        if (user == null || !user.IsActive || user.IsWindows) return null;
        if (!VerifyPassword(password, user.PasswordHash)) return null;
        await _userRepo.UpdateLastLoginAsync(user.UserId);
        return user;
    }

    // The active records that match a Windows account or its groups. The first one will own whatever the user creates:
    // a SysAdmin record if there is one, otherwise the user's own record before those of groups.
    public async Task<List<AppUser>> SignInWithWindowsAsync(IReadOnlySet<string> sids)
    {
        var matches = (await _userRepo.GetActiveWindowsRecordsAsync())
            .Where(u => sids.Contains(u.WindowsSid!))
            .OrderByDescending(u => u.Role == AppUser.SysAdmin).ThenBy(u => u.IsWindowsGroup).ThenBy(u => u.UserId)
            .ToList();
        foreach (var match in matches) await _userRepo.UpdateLastLoginAsync(match.UserId);
        return matches;
    }

    public async Task<(bool Success, string Error)> ChangePasswordAsync(int userId, string currentPassword, string newPassword)
    {
        var user = await _userRepo.GetByIdAsync(userId);
        if (user == null) return (false, "User not found.");
        if (user.IsWindows) return (false, "Your password is managed in Active Directory.");
        if (!VerifyPassword(currentPassword, user.PasswordHash))
            return (false, "Current password is incorrect.");
        await _userRepo.UpdatePasswordAsync(userId, HashPassword(newPassword));
        return (true, "");
    }

    public async Task SeedDefaultAdminAsync(string? initialPassword)
    {
        var existing = await _userRepo.GetByUsernameAsync("admin");
        if (existing != null) return;

        if (string.IsNullOrWhiteSpace(initialPassword))
            throw new InvalidOperationException("No admin account exists and DefaultAdmin:Password is not set.");

        var admin = new AppUser
        {
            Username = "admin",
            DisplayName = "System Administrator",
            PasswordHash = HashPassword(initialPassword),
            Role = "SysAdmin",
            IsActive = true
        };
        await _userRepo.CreateAsync(admin);
    }
}
