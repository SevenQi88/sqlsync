namespace SqlSync.Core.Interfaces;

public interface IEmailReportService
{
    Task SendPostSyncReportAsync(int groupId, int historyId);
    Task SendDailySummaryAsync(int groupId);
    Task SendOnDemandReportAsync(int groupId);
    Task<string> GenerateHtmlReportAsync(int groupId, int? historyId = null);
}
