using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface IAgRoleMismatchRepository
{
    Task<int> InsertAsync(AgRoleMismatch mismatch);
    Task MarkResolvedAsync(int instanceId);
    Task UpdateAlertSentDateAsync(int mismatchId, DateTime sentDate);
    Task<IEnumerable<AgRoleMismatch>> GetUnresolvedAsync();
    Task<IEnumerable<AgRoleMismatch>> GetAllAsync(int count = 100);
    Task<AgRoleMismatch?> GetActiveForInstanceAsync(int instanceId);

    // Per-row alert state (one detection email + one resolution email per mismatch row).
    Task<IEnumerable<AgRoleMismatch>> GetUnnotifiedDetectionsAsync();
    Task<IEnumerable<AgRoleMismatch>> GetUnnotifiedResolutionsAsync();
    Task MarkDetectionEmailSentAsync(int mismatchId);
    Task MarkResolutionEmailSentAsync(int mismatchId);

    // Deletes resolved mismatches resolved more than olderThanDays ago. Active rows are never deleted.
    // Returns the number of rows removed.
    Task<int> PurgeResolvedAsync(int olderThanDays);
}
