using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Data.Repositories;

public class AgRoleMismatchRepository : IAgRoleMismatchRepository
{
    private readonly DbConnectionFactory _factory;

    public AgRoleMismatchRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<int> InsertAsync(AgRoleMismatch mismatch)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO AgRoleMismatchLog (InstanceId, ConfiguredRole, ActualAgRole, DetectedAt, IsResolved)
            VALUES (@InstanceId, @ConfiguredRole, @ActualAgRole, GETDATE(), 0);
            SELECT SCOPE_IDENTITY();", mismatch);
    }

    public async Task MarkResolvedAsync(int instanceId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            UPDATE AgRoleMismatchLog
            SET IsResolved = 1, ResolvedAt = GETDATE()
            WHERE InstanceId = @InstanceId AND IsResolved = 0",
            new { InstanceId = instanceId });
    }

    public async Task UpdateAlertSentDateAsync(int mismatchId, DateTime sentDate)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            UPDATE AgRoleMismatchLog SET AlertEmailSentDate = @SentDate WHERE MismatchId = @MismatchId",
            new { MismatchId = mismatchId, SentDate = sentDate });
    }

    public async Task<IEnumerable<AgRoleMismatch>> GetUnresolvedAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<AgRoleMismatch>(@"
            SELECT m.*, i.InstanceName
            FROM AgRoleMismatchLog m
            JOIN SqlInstances i ON m.InstanceId = i.InstanceId
            WHERE m.IsResolved = 0
            ORDER BY m.DetectedAt DESC");
    }

    public async Task<IEnumerable<AgRoleMismatch>> GetAllAsync(int count = 100)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<AgRoleMismatch>(@"
            SELECT TOP (@Count) m.*, i.InstanceName
            FROM AgRoleMismatchLog m
            JOIN SqlInstances i ON m.InstanceId = i.InstanceId
            ORDER BY m.DetectedAt DESC",
            new { Count = count });
    }

    public async Task<AgRoleMismatch?> GetActiveForInstanceAsync(int instanceId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<AgRoleMismatch>(@"
            SELECT m.*, i.InstanceName
            FROM AgRoleMismatchLog m
            JOIN SqlInstances i ON m.InstanceId = i.InstanceId
            WHERE m.InstanceId = @InstanceId AND m.IsResolved = 0",
            new { InstanceId = instanceId });
    }

    public async Task<IEnumerable<AgRoleMismatch>> GetUnnotifiedDetectionsAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<AgRoleMismatch>(@"
            SELECT m.*, i.InstanceName
            FROM AgRoleMismatchLog m
            JOIN SqlInstances i ON m.InstanceId = i.InstanceId
            WHERE m.IsResolved = 0 AND m.AlertEmailSentDate IS NULL
            ORDER BY m.DetectedAt");
    }

    public async Task<IEnumerable<AgRoleMismatch>> GetUnnotifiedResolutionsAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<AgRoleMismatch>(@"
            SELECT m.*, i.InstanceName
            FROM AgRoleMismatchLog m
            JOIN SqlInstances i ON m.InstanceId = i.InstanceId
            WHERE m.IsResolved = 1 AND m.ResolutionEmailSentAt IS NULL
            ORDER BY m.ResolvedAt");
    }

    public async Task MarkDetectionEmailSentAsync(int mismatchId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "UPDATE AgRoleMismatchLog SET AlertEmailSentDate = CAST(GETDATE() AS DATE) WHERE MismatchId = @MismatchId",
            new { MismatchId = mismatchId });
    }

    public async Task MarkResolutionEmailSentAsync(int mismatchId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(
            "UPDATE AgRoleMismatchLog SET ResolutionEmailSentAt = GETDATE() WHERE MismatchId = @MismatchId",
            new { MismatchId = mismatchId });
    }

    public async Task<int> PurgeResolvedAsync(int olderThanDays)
    {
        // Only resolved rows: active (IsResolved = 0) rows drive the role-check state and alert
        // e-mails, so deleting one would cause the mismatch to be re-detected and re-alerted.
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteAsync(@"
            DELETE FROM AgRoleMismatchLog
            WHERE IsResolved = 1
              AND ResolvedAt IS NOT NULL
              AND ResolvedAt < DATEADD(DAY, -@Days, GETDATE())",
            new { Days = olderThanDays }, commandTimeout: 300);
    }
}
