using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Data.Repositories;

public class InstanceRepository : IInstanceRepository
{
    private readonly DbConnectionFactory _factory;

    public InstanceRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<IEnumerable<SqlInstance>> GetAllAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<SqlInstance>(
            "SELECT * FROM SqlInstances ORDER BY InstanceName");
    }

    public async Task<IEnumerable<SqlInstance>> GetActiveAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<SqlInstance>(
            "SELECT * FROM SqlInstances WHERE IsActive = 1 ORDER BY InstanceName");
    }

    public async Task<SqlInstance?> GetByIdAsync(int instanceId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<SqlInstance>(
            "SELECT * FROM SqlInstances WHERE InstanceId = @InstanceId",
            new { InstanceId = instanceId });
    }

    public async Task<int> CreateAsync(SqlInstance instance)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO SqlInstances (InstanceName, Description, ConnectionString, Role, IsActive, CreatedAt, UpdatedAt, CreatedByUserId)
            VALUES (@InstanceName, @Description, @ConnectionString, @Role, @IsActive, GETDATE(), GETDATE(), @CreatedByUserId);
            SELECT SCOPE_IDENTITY();", instance);
    }

    public async Task<IEnumerable<int>> GetIdsCreatedByAsync(int[] userIds)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<int>(
            "SELECT InstanceId FROM SqlInstances WHERE CreatedByUserId IN @UserIds",
            new { UserIds = userIds });
    }

    public async Task UpdateAsync(SqlInstance instance)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            UPDATE SqlInstances SET
                InstanceName = @InstanceName,
                Description = @Description,
                ConnectionString = @ConnectionString,
                Role = @Role,
                IsActive = @IsActive,
                UpdatedAt = GETDATE()
            WHERE InstanceId = @InstanceId", instance);
    }

    public async Task DeleteAsync(int instanceId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "UPDATE SqlInstances SET IsActive = 0, UpdatedAt = GETDATE() WHERE InstanceId = @InstanceId",
            new { InstanceId = instanceId });
    }

    public async Task HardDeleteAsync(int instanceId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            BEGIN TRANSACTION;
                DELETE FROM SyncHistoryDetail WHERE TargetInstanceId = @InstanceId;
                DELETE FROM AgRoleMismatchLog WHERE InstanceId = @InstanceId;
                IF OBJECT_ID('DatabaseMigrationHistory','U') IS NOT NULL
                    DELETE FROM DatabaseMigrationHistory
                    WHERE PrimaryInstanceId = @InstanceId OR SecondaryInstanceId = @InstanceId;
                DELETE FROM SqlInstances WHERE InstanceId = @InstanceId;
            COMMIT TRANSACTION;",
            new { InstanceId = instanceId });
    }

    public async Task UpdateRoleAsync(int instanceId, string role)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "UPDATE SqlInstances SET Role = @Role, UpdatedAt = GETDATE() WHERE InstanceId = @InstanceId",
            new { InstanceId = instanceId, Role = role });
    }
}
