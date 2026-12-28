using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface IEmailReportRepository
{
    Task<EmailReportConfiguration?> GetConfigByGroupAsync(int groupId);
    Task<IEnumerable<EmailReportConfiguration>> GetAllConfigsAsync();
    Task SaveConfigAsync(EmailReportConfiguration config);
    Task<int> InsertHistoryAsync(EmailReportHistory history);
    Task<bool> HasDailySummaryAsync(int groupId, DateTime day);
    Task<IEnumerable<EmailReportHistory>> GetHistoryAsync(int count = 100);
    Task<IEnumerable<EmailReportHistory>> GetHistoryByGroupAsync(int groupId, int count = 20);
}
