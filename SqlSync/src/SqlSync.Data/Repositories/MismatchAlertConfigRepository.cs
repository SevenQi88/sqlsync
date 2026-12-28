using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Data.Repositories;

public class MismatchAlertConfigRepository : IMismatchAlertConfigRepository
{
    private readonly DbConnectionFactory _factory;

    public MismatchAlertConfigRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<IEnumerable<MismatchAlertConfig>> GetAllAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<MismatchAlertConfig>(
            "SELECT * FROM MismatchAlertConfig ORDER BY ConfigId");
    }

    public async Task<IEnumerable<MismatchAlertConfig>> GetEnabledAsync()
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryAsync<MismatchAlertConfig>(
            "SELECT * FROM MismatchAlertConfig WHERE IsEnabled = 1 ORDER BY ConfigId");
    }

    public async Task<MismatchAlertConfig?> GetByIdAsync(int configId)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.QueryFirstOrDefaultAsync<MismatchAlertConfig>(
            "SELECT * FROM MismatchAlertConfig WHERE ConfigId = @ConfigId",
            new { ConfigId = configId });
    }

    public async Task<int> InsertAsync(MismatchAlertConfig config)
    {
        using var conn = _factory.CreateCentralConnection();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO MismatchAlertConfig
            (IsEnabled, ToAddresses, CcAddresses, MailProfileName, EmailSubjectPrefix, Description, CreatedAt, UpdatedAt)
            VALUES (@IsEnabled, @ToAddresses, @CcAddresses, @MailProfileName, @EmailSubjectPrefix, @Description, GETUTCDATE(), GETUTCDATE());
            SELECT CAST(SCOPE_IDENTITY() AS INT);", config);
    }

    public async Task UpdateAsync(MismatchAlertConfig config)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync(@"
            UPDATE MismatchAlertConfig SET
                IsEnabled          = @IsEnabled,
                ToAddresses        = @ToAddresses,
                CcAddresses        = @CcAddresses,
                MailProfileName    = @MailProfileName,
                EmailSubjectPrefix = @EmailSubjectPrefix,
                Description        = @Description,
                UpdatedAt          = GETUTCDATE()
            WHERE ConfigId = @ConfigId", config);
    }

    public async Task DeleteAsync(int configId)
    {
        using var conn = _factory.CreateCentralConnection();
        await conn.ExecuteAsync("DELETE FROM MismatchAlertConfig WHERE ConfigId = @ConfigId",
            new { ConfigId = configId });
    }
}
