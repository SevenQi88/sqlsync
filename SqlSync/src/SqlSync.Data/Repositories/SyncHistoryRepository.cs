using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Data.Repositories;

public class SyncHistoryRepository : ISyncHistoryRepository
{
    private readonly DbConnectionFactory _factory;

    public SyncHistoryRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<int> InsertHistoryAsync(SyncHistory history)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO SyncHistory (GroupId, SyncType, TriggerType, StartedAt, Status)
            VALUES (@GroupId, @SyncType, @TriggerType, @StartedAt, @Status);
            SELECT SCOPE_IDENTITY();", history);
    }

    public async Task UpdateHistoryAsync(SyncHistory history)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            UPDATE SyncHistory SET
                CompletedAt = @CompletedAt,
                Status = @Status,
                Summary = @Summary,
                ErrorMessage = @ErrorMessage
            WHERE HistoryId = @HistoryId", history);
    }

    public async Task InsertDetailAsync(SyncHistoryDetail detail)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            INSERT INTO SyncHistoryDetail (HistoryId, TargetInstanceId, ObjectType, ObjectName, Action, Message)
            VALUES (@HistoryId, @TargetInstanceId, @ObjectType, @ObjectName, @Action, @Message)", detail);
    }

    public async Task<IEnumerable<SyncHistory>> GetRecentAsync(int count = 50)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<SyncHistory>(@"
            SELECT TOP (@Count) h.*, g.GroupName
            FROM SyncHistory h
            JOIN SyncGroups g ON h.GroupId = g.GroupId
            ORDER BY h.StartedAt DESC",
            new { Count = count });
    }

    public async Task<IEnumerable<SyncHistory>> GetByGroupAsync(int groupId, int count = 20)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<SyncHistory>(@"
            SELECT TOP (@Count) h.*, g.GroupName
            FROM SyncHistory h
            JOIN SyncGroups g ON h.GroupId = g.GroupId
            WHERE h.GroupId = @GroupId
            ORDER BY h.StartedAt DESC",
            new { GroupId = groupId, Count = count });
    }

    public async Task<SyncHistory?> GetByIdAsync(int historyId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<SyncHistory>(@"
            SELECT h.*, g.GroupName
            FROM SyncHistory h
            JOIN SyncGroups g ON h.GroupId = g.GroupId
            WHERE h.HistoryId = @HistoryId",
            new { HistoryId = historyId });
    }

    public async Task<IEnumerable<SyncHistoryDetail>> GetDetailsAsync(int historyId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<SyncHistoryDetail>(@"
            SELECT d.*, i.InstanceName AS TargetInstanceName
            FROM SyncHistoryDetail d
            JOIN SqlInstances i ON d.TargetInstanceId = i.InstanceId
            WHERE d.HistoryId = @HistoryId
            ORDER BY d.ObjectType, d.ObjectName",
            new { HistoryId = historyId });
    }

    public async Task<IEnumerable<SyncHistory>> GetRecentForUserAsync(int[] userIds, int count = 50)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<SyncHistory>(@"
            SELECT TOP (@Count) h.*, g.GroupName
            FROM SyncHistory h
            JOIN SyncGroups g ON h.GroupId = g.GroupId
            WHERE h.GroupId IN (SELECT GroupId FROM UserSyncGroupAccess WHERE UserId IN @UserIds)
            ORDER BY h.StartedAt DESC",
            new { UserIds = userIds, Count = count });
    }

    public async Task<int> PurgeAsync(int olderThanDays)
    {
        // EmailReportHistory.HistoryId has an FK to SyncHistory, so those references must be
        // cleared before SyncHistory rows can be deleted. Everything runs in one transaction
        // with XACT_ABORT so a failure rolls back instead of leaving orphaned partial deletes.
        // Returns the number of SyncHistory records removed.
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            SET XACT_ABORT ON;
            SET NOCOUNT ON;

            DECLARE @Cutoff DATETIME2 = DATEADD(DAY, -@Days, GETDATE());
            DECLARE @Deleted INT;

            BEGIN TRANSACTION;

                UPDATE e SET HistoryId = NULL
                FROM EmailReportHistory e
                JOIN SyncHistory h ON e.HistoryId = h.HistoryId
                WHERE h.StartedAt < @Cutoff;

                DELETE d FROM SyncHistoryDetail d
                JOIN SyncHistory h ON d.HistoryId = h.HistoryId
                WHERE h.StartedAt < @Cutoff;

                DELETE FROM SyncHistory
                WHERE StartedAt < @Cutoff;

                SET @Deleted = @@ROWCOUNT;

            COMMIT TRANSACTION;

            SELECT @Deleted;",
            new { Days = olderThanDays }, commandTimeout: 300);
    }
}
