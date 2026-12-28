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
        if (user == null || !user.IsActive) return null;
        if (!VerifyPassword(password, user.PasswordHash)) return null;
        await _userRepo.UpdateLastLoginAsync(user.UserId);
        return user;
    }

    public async Task<(bool Success, string Error)> ChangePasswordAsync(int userId, string currentPassword, string newPassword)
    {
        var user = await _userRepo.GetByIdAsync(userId);
        if (user == null) return (false, "User not found.");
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
