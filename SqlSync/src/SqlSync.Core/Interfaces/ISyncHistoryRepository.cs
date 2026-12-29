using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface ISyncHistoryRepository
{
    Task<int> InsertHistoryAsync(SyncHistory history);
    Task UpdateHistoryAsync(SyncHistory history);
    Task InsertDetailAsync(SyncHistoryDetail detail);
    Task<IEnumerable<SyncHistory>> GetRecentAsync(int count = 50);
    Task<IEnumerable<SyncHistory>> GetByGroupAsync(int groupId, int count = 20);
    Task<SyncHistory?> GetByIdAsync(int historyId);
    Task<IEnumerable<SyncHistoryDetail>> GetDetailsAsync(int historyId);
    Task<int> PurgeAsync(int olderThanDays);
    Task<IEnumerable<SyncHistory>> GetRecentForUserAsync(int[] userIds, int count = 50);
}
