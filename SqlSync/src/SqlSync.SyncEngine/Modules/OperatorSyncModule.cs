using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.DTOs;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.SyncEngine.Modules;

public class OperatorSyncModule : ISyncModule
{
    private readonly ILogger<OperatorSyncModule> _logger;
    public string ModuleName => "Operators";

    public OperatorSyncModule(ILogger<OperatorSyncModule> logger) => _logger = logger;

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            const string sql = @"
                SELECT name AS Name, email_address AS EmailAddress,
                       pager_address AS PagerAddress, enabled AS Enabled,
                       weekday_pager_start_time AS WeekdayPagerStartTime,
                       weekday_pager_end_time AS WeekdayPagerEndTime,
                       pager_days AS PagerDays
                FROM msdb.dbo.sysoperators";

            var primaryOps = (await primConn.QueryAsync<OperatorInfo>(sql)).ToList();
            var secondaryOps = (await secConn.QueryAsync<OperatorInfo>(sql))
                .GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var op in primaryOps)
            {
                try
                {
                    if (secondaryOps.TryGetValue(op.Name, out var secOp) && SameOperator(op, secOp))
                    {
                        // Identical — leave the secondary's operator untouched.
                        result.ObjectsUnchanged++;
                        continue;
                    }

                    if (secOp == null)
                    {
                        await secConn.ExecuteAsync(@"
                            EXEC msdb.dbo.sp_add_operator
                                @name = @Name,
                                @enabled = @Enabled,
                                @email_address = @EmailAddress,
                                @pager_address = @PagerAddress,
                                @weekday_pager_start_time = @WeekdayPagerStartTime,
                                @weekday_pager_end_time = @WeekdayPagerEndTime,
                                @pager_days = @PagerDays", op);
                        result.ObjectsCreated++;
                        result.Log("Created", op.Name, $"Created operator: {op.Name}");
                    }
                    else
                    {
                        await secConn.ExecuteAsync(@"
                            EXEC msdb.dbo.sp_update_operator
                                @name = @Name,
                                @enabled = @Enabled,
                                @email_address = @EmailAddress,
                                @pager_address = @PagerAddress,
                                @weekday_pager_start_time = @WeekdayPagerStartTime,
                                @weekday_pager_end_time = @WeekdayPagerEndTime,
                                @pager_days = @PagerDays", op);
                        result.ObjectsUpdated++;
                        result.Log("Updated", op.Name, $"Updated operator: {op.Name}");
                    }
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Log("Failed", op.Name, $"Failed operator [{op.Name}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to sync operator {Op}", op.Name);
                }
            }
            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _logger.LogError(ex, "OperatorSyncModule failed");
        }
        return result;
    }

    // Null and empty addresses are treated as equal.
    private static bool SameOperator(OperatorInfo p, OperatorInfo s) =>
        p.Enabled == s.Enabled
        && string.Equals(p.EmailAddress ?? "", s.EmailAddress ?? "", StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.PagerAddress ?? "", s.PagerAddress ?? "", StringComparison.OrdinalIgnoreCase)
        && p.WeekdayPagerStartTime == s.WeekdayPagerStartTime
        && p.WeekdayPagerEndTime == s.WeekdayPagerEndTime
        && p.PagerDays == s.PagerDays;
}
