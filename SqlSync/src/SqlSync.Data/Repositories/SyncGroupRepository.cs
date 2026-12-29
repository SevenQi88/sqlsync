using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Data.Repositories;

public class SyncGroupRepository : ISyncGroupRepository
{
    private readonly DbConnectionFactory _factory;

    public SyncGroupRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<IEnumerable<SyncGroup>> GetAllAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        var groups = (await conn.QueryAsync<SyncGroup, SqlInstance, SyncGroup>(@"
            SELECT g.*, i.*
            FROM SyncGroups g
            JOIN SqlInstances i ON g.PrimaryInstanceId = i.InstanceId
            ORDER BY g.GroupName",
            (g, i) => { g.PrimaryInstance = i; return g; },
            splitOn: "InstanceId")).ToList();
        return groups;
    }

    public async Task<IEnumerable<SyncGroup>> GetActiveAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        var groups = (await conn.QueryAsync<SyncGroup, SqlInstance, SyncGroup>(@"
            SELECT g.*, i.*
            FROM SyncGroups g
            JOIN SqlInstances i ON g.PrimaryInstanceId = i.InstanceId
            WHERE g.IsActive = 1
            ORDER BY g.GroupName",
            (g, i) => { g.PrimaryInstance = i; return g; },
            splitOn: "InstanceId")).ToList();
        return groups;
    }

    public async Task<SyncGroup?> GetByIdAsync(int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        var groups = await conn.QueryAsync<SyncGroup, SqlInstance, SyncGroup>(@"
            SELECT g.*, i.*
            FROM SyncGroups g
            JOIN SqlInstances i ON g.PrimaryInstanceId = i.InstanceId
            WHERE g.GroupId = @GroupId",
            (g, i) => { g.PrimaryInstance = i; return g; },
            new { GroupId = groupId }, splitOn: "InstanceId");

        var group = groups.FirstOrDefault();
        if (group != null)
        {
            group.Members = (await GetMembersAsync(groupId)).ToList();
            group.Configuration = await GetConfigurationAsync(groupId);
        }
        return group;
    }

    public async Task<int> CreateAsync(SyncGroup group)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO SyncGroups (GroupName, Description, PrimaryInstanceId, IsActive, CreatedAt, CreatedByUserId)
            VALUES (@GroupName, @Description, @PrimaryInstanceId, @IsActive, GETDATE(), @CreatedByUserId);
            SELECT SCOPE_IDENTITY();", group);
    }

    public async Task UpdateAsync(SyncGroup group)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            UPDATE SyncGroups SET
                GroupName = @GroupName,
                Description = @Description,
                PrimaryInstanceId = @PrimaryInstanceId,
                IsActive = @IsActive
            WHERE GroupId = @GroupId", group);
    }

    public async Task DeleteAsync(int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync("UPDATE SyncGroups SET IsActive = 0 WHERE GroupId = @GroupId", new { GroupId = groupId });
    }

    public async Task HardDeleteAsync(int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            BEGIN TRANSACTION;
                DELETE shd FROM SyncHistoryDetail shd
                  JOIN SyncHistory sh ON shd.HistoryId = sh.HistoryId
                  WHERE sh.GroupId = @GroupId;
                DELETE FROM EmailReportHistory     WHERE GroupId = @GroupId;
                DELETE FROM SyncHistory            WHERE GroupId = @GroupId;
                DELETE FROM EmailReportConfiguration WHERE GroupId = @GroupId;
                DELETE FROM SyncGroupMembers       WHERE GroupId = @GroupId;
                DELETE FROM SyncConfiguration      WHERE GroupId = @GroupId;
                DELETE FROM UserSyncGroupAccess    WHERE GroupId = @GroupId;
                IF OBJECT_ID('DatabaseMigrationHistory','U') IS NOT NULL
                    DELETE FROM DatabaseMigrationHistory WHERE GroupId = @GroupId;
                DELETE FROM SyncGroups WHERE GroupId = @GroupId;
            COMMIT TRANSACTION;",
            new { GroupId = groupId });
    }

    public async Task<IEnumerable<SyncGroupMember>> GetMembersAsync(int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<SyncGroupMember, SqlInstance, SyncGroupMember>(@"
            SELECT m.*, i.*
            FROM SyncGroupMembers m
            JOIN SqlInstances i ON m.SecondaryInstanceId = i.InstanceId
            WHERE m.GroupId = @GroupId
            ORDER BY m.SyncOrder",
            (m, i) => { m.SecondaryInstance = i; return m; },
            new { GroupId = groupId }, splitOn: "InstanceId");
    }

    public async Task AddMemberAsync(SyncGroupMember member)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            INSERT INTO SyncGroupMembers (GroupId, SecondaryInstanceId, SyncOrder)
            VALUES (@GroupId, @SecondaryInstanceId, @SyncOrder)", member);
    }

    public async Task RemoveMemberAsync(int memberId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync("DELETE FROM SyncGroupMembers WHERE MemberId = @MemberId", new { MemberId = memberId });
    }

    public async Task RemoveAllMembersAsync(int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync("DELETE FROM SyncGroupMembers WHERE GroupId = @GroupId", new { GroupId = groupId });
    }

    public async Task<SyncConfiguration?> GetConfigurationAsync(int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<SyncConfiguration>(
            "SELECT * FROM SyncConfiguration WHERE GroupId = @GroupId", new { GroupId = groupId });
    }

    public async Task<bool> IsInstanceInSyncGroupAsync(int instanceId)
    {
        using var conn = _factory.CreateCentralConnection();
        var count = await conn.ExecuteScalarAsync<int>(@"
            SELECT (SELECT COUNT(1) FROM SyncGroups        WHERE PrimaryInstanceId   = @Id)
                 + (SELECT COUNT(1) FROM SyncGroupMembers  WHERE SecondaryInstanceId = @Id)",
            new { Id = instanceId });
        return count > 0;
    }

    public async Task<IEnumerable<SyncGroup>> GetAllForUserAsync(int[] userIds)
    {
        using var conn = _factory.CreateCentralConnection();
        var groups = (await conn.QueryAsync<SyncGroup, SqlInstance, SyncGroup>(@"
            SELECT g.*, i.*
            FROM SyncGroups g
            JOIN SqlInstances i ON g.PrimaryInstanceId = i.InstanceId
            WHERE g.GroupId IN (SELECT GroupId FROM UserSyncGroupAccess WHERE UserId IN @UserIds)
            ORDER BY g.GroupName",
            (g, i) => { g.PrimaryInstance = i; return g; },
            new { UserIds = userIds }, splitOn: "InstanceId")).ToList();
        return groups;
    }

    public async Task<IEnumerable<SyncGroup>> GetActiveForUserAsync(int[] userIds)
    {
        using var conn = _factory.CreateCentralConnection();
        var groups = (await conn.QueryAsync<SyncGroup, SqlInstance, SyncGroup>(@"
            SELECT g.*, i.*
            FROM SyncGroups g
            JOIN SqlInstances i ON g.PrimaryInstanceId = i.InstanceId
            WHERE g.GroupId IN (SELECT GroupId FROM UserSyncGroupAccess WHERE UserId IN @UserIds) AND g.IsActive = 1
            ORDER BY g.GroupName",
            (g, i) => { g.PrimaryInstance = i; return g; },
            new { UserIds = userIds }, splitOn: "InstanceId")).ToList();
        return groups;
    }

    public async Task SaveConfigurationAsync(SyncConfiguration config)
    {
        using var conn = _factory.CreateCentralConnection();
        var existing = await GetConfigurationAsync(config.GroupId);
        if (existing == null)
        {
            await conn.ExecuteAsync(@"
                INSERT INTO SyncConfiguration
                (GroupId, SyncLogins, SyncServerRoles, SyncOperators, SyncAlerts, SyncJobs, SyncDatabaseMail, SyncLinkedServers,
                 ScheduleType, IntervalMinutes, ExcludeLoginList, ExcludeJobList)
                VALUES (@GroupId, @SyncLogins, @SyncServerRoles, @SyncOperators, @SyncAlerts, @SyncJobs,
                        @SyncDatabaseMail, @SyncLinkedServers, @ScheduleType, @IntervalMinutes, @ExcludeLoginList, @ExcludeJobList)",
                config);
        }
        else
        {
            await conn.ExecuteAsync(@"
                UPDATE SyncConfiguration SET
                    SyncLogins = @SyncLogins, SyncServerRoles = @SyncServerRoles,
                    SyncOperators = @SyncOperators, SyncAlerts = @SyncAlerts,
                    SyncJobs = @SyncJobs, SyncDatabaseMail = @SyncDatabaseMail, SyncLinkedServers = @SyncLinkedServers,
                    ScheduleType = @ScheduleType, IntervalMinutes = @IntervalMinutes,
                    ExcludeLoginList = @ExcludeLoginList, ExcludeJobList = @ExcludeJobList
                WHERE GroupId = @GroupId", config);
        }
    }
}
