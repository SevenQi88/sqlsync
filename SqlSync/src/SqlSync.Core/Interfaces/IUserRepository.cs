using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface IUserRepository
{
    Task<AppUser?> GetByUsernameAsync(string username);
    Task<AppUser?> GetByIdAsync(int userId);
    Task<IEnumerable<AppUser>> GetAllAsync();
    Task<int> CreateAsync(AppUser user);
    Task UpdateAsync(AppUser user);
    Task UpdatePasswordAsync(int userId, string passwordHash);
    Task UpdateLastLoginAsync(int userId);
    Task DeleteAsync(int userId);
    Task<IEnumerable<int>> GetAccessibleGroupIdsAsync(int userId);
    Task<IEnumerable<UserSyncGroupAccess>> GetGroupAccessAsync(int userId);
    Task GrantGroupAccessAsync(int userId, int groupId);
    Task RevokeGroupAccessAsync(int userId, int groupId);
    Task ReplaceGroupAccessAsync(int userId, IEnumerable<int> groupIds);
}
