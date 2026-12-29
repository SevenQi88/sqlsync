using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Data.Repositories;

public class UserRepository : IUserRepository
{
    private readonly DbConnectionFactory _factory;

    public UserRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<AppUser?> GetByUsernameAsync(string username)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<AppUser>(
            "SELECT * FROM AppUsers WHERE Username = @Username",
            new { Username = username });
    }

    public async Task<AppUser?> GetByIdAsync(int userId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<AppUser>(
            "SELECT * FROM AppUsers WHERE UserId = @UserId",
            new { UserId = userId });
    }

    public async Task<IEnumerable<AppUser>> GetAllAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<AppUser>(
            "SELECT * FROM AppUsers ORDER BY Username");
    }

    public async Task<IEnumerable<AppUser>> GetActiveByIdsAsync(int[] userIds)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<AppUser>(
            "SELECT * FROM AppUsers WHERE IsActive = 1 AND UserId IN @UserIds",
            new { UserIds = userIds });
    }

    public async Task<IEnumerable<AppUser>> GetActiveWindowsRecordsAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<AppUser>(
            "SELECT * FROM AppUsers WHERE IsActive = 1 AND WindowsSid IS NOT NULL");
    }

    public async Task<int> CreateAsync(AppUser user)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO AppUsers (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt, WindowsSid, IsWindowsGroup)
            VALUES (@Username, @DisplayName, @PasswordHash, @Role, @IsActive, GETUTCDATE(), @WindowsSid, @IsWindowsGroup);
            SELECT SCOPE_IDENTITY();", user);
    }

    public async Task UpdateAsync(AppUser user)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            UPDATE AppUsers SET
                DisplayName = @DisplayName,
                Role = @Role,
                IsActive = @IsActive
            WHERE UserId = @UserId", user);
    }

    public async Task UpdatePasswordAsync(int userId, string passwordHash)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "UPDATE AppUsers SET PasswordHash = @Hash WHERE UserId = @UserId",
            new { Hash = passwordHash, UserId = userId });
    }

    public async Task UpdateLastLoginAsync(int userId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "UPDATE AppUsers SET LastLoginAt = GETUTCDATE() WHERE UserId = @UserId",
            new { UserId = userId });
    }

    public async Task DeleteAsync(int userId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "UPDATE AppUsers SET IsActive = 0 WHERE UserId = @UserId",
            new { UserId = userId });
    }

    public async Task<IEnumerable<int>> GetAccessibleGroupIdsAsync(int[] userIds)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<int>(
            "SELECT DISTINCT GroupId FROM UserSyncGroupAccess WHERE UserId IN @UserIds",
            new { UserIds = userIds });
    }

    public async Task<IEnumerable<UserSyncGroupAccess>> GetGroupAccessAsync(int userId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<UserSyncGroupAccess>(@"
            SELECT a.*, g.GroupName
            FROM UserSyncGroupAccess a
            JOIN SyncGroups g ON a.GroupId = g.GroupId
            WHERE a.UserId = @UserId
            ORDER BY g.GroupName",
            new { UserId = userId });
    }

    public async Task GrantGroupAccessAsync(int userId, int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            IF NOT EXISTS (SELECT 1 FROM UserSyncGroupAccess WHERE UserId = @UserId AND GroupId = @GroupId)
                INSERT INTO UserSyncGroupAccess (UserId, GroupId) VALUES (@UserId, @GroupId)",
            new { UserId = userId, GroupId = groupId });
    }

    public async Task RevokeGroupAccessAsync(int userId, int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "DELETE FROM UserSyncGroupAccess WHERE UserId = @UserId AND GroupId = @GroupId",
            new { UserId = userId, GroupId = groupId });
    }

    public async Task ReplaceGroupAccessAsync(int userId, IEnumerable<int> groupIds)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "DELETE FROM UserSyncGroupAccess WHERE UserId = @UserId",
            new { UserId = userId });

        foreach (var gid in groupIds)
        {
            await conn.ExecuteAsync(
                "INSERT INTO UserSyncGroupAccess (UserId, GroupId) VALUES (@UserId, @GroupId)",
                new { UserId = userId, GroupId = gid });
        }
    }
}
