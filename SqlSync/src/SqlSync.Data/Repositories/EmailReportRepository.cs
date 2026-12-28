using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Data.Repositories;

public class EmailReportRepository : IEmailReportRepository
{
    private readonly DbConnectionFactory _factory;

    public EmailReportRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<EmailReportConfiguration?> GetConfigByGroupAsync(int groupId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<EmailReportConfiguration>(
            "SELECT * FROM EmailReportConfiguration WHERE GroupId = @GroupId",
            new { GroupId = groupId });
    }

    public async Task<IEnumerable<EmailReportConfiguration>> GetAllConfigsAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<EmailReportConfiguration>(
            "SELECT * FROM EmailReportConfiguration");
    }

    public async Task SaveConfigAsync(EmailReportConfiguration config)
    {
        using var conn = _factory.CreateCentralConnection();
        var existing = await GetConfigByGroupAsync(config.GroupId);
        if (existing == null)
        {
            await conn.ExecuteAsync(@"
                INSERT INTO EmailReportConfiguration
                (GroupId, IsEnabled, SendOnFailureOnly, SendAfterEachSync, SendDailySummary,
                 DailySummaryTime, ToAddresses, CcAddresses, MailProfileName, EmailSubjectPrefix,
                 CreatedAt, UpdatedAt)
                VALUES (@GroupId, @IsEnabled, @SendOnFailureOnly, @SendAfterEachSync, @SendDailySummary,
                        @DailySummaryTime, @ToAddresses, @CcAddresses, @MailProfileName, @EmailSubjectPrefix,
                        GETDATE(), GETDATE())", config);
        }
        else
        {
            await conn.ExecuteAsync(@"
                UPDATE EmailReportConfiguration SET
                    IsEnabled = @IsEnabled,
                    SendOnFailureOnly = @SendOnFailureOnly,
                    SendAfterEachSync = @SendAfterEachSync,
                    SendDailySummary = @SendDailySummary,
                    DailySummaryTime = @DailySummaryTime,
                    ToAddresses = @ToAddresses,
                    CcAddresses = @CcAddresses,
                    MailProfileName = @MailProfileName,
                    EmailSubjectPrefix = @EmailSubjectPrefix,
                    UpdatedAt = GETDATE()
                WHERE GroupId = @GroupId", config);
        }
    }

    public async Task<int> InsertHistoryAsync(EmailReportHistory history)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO EmailReportHistory (GroupId, HistoryId, ReportType, SentAt, ToAddresses, Subject, Status, ErrorMessage)
            VALUES (@GroupId, @HistoryId, @ReportType, GETDATE(), @ToAddresses, @Subject, @Status, @ErrorMessage);
            SELECT SCOPE_IDENTITY();", history);
    }

    // True once a daily summary was attempted for the group on that day (server local time).
    public async Task<bool> HasDailySummaryAsync(int groupId, DateTime day)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            SELECT COUNT(1) FROM EmailReportHistory
            WHERE GroupId = @GroupId AND ReportType = 'DailySummary'
              AND SentAt >= @From AND SentAt < @To",
            new { GroupId = groupId, From = day.Date, To = day.Date.AddDays(1) }) > 0;
    }

    public async Task<IEnumerable<EmailReportHistory>> GetHistoryAsync(int count = 100)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<EmailReportHistory>(@"
            SELECT TOP (@Count) h.*, g.GroupName
            FROM EmailReportHistory h
            JOIN SyncGroups g ON h.GroupId = g.GroupId
            ORDER BY h.SentAt DESC",
            new { Count = count });
    }

    public async Task<IEnumerable<EmailReportHistory>> GetHistoryByGroupAsync(int groupId, int count = 20)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<EmailReportHistory>(@"
            SELECT TOP (@Count) h.*, g.GroupName
            FROM EmailReportHistory h
            JOIN SyncGroups g ON h.GroupId = g.GroupId
            WHERE h.GroupId = @GroupId
            ORDER BY h.SentAt DESC",
            new { GroupId = groupId, Count = count });
    }
}
