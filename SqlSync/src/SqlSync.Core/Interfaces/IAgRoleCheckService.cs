using SqlSync.Core.DTOs;
using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface IAgRoleCheckService
{
    Task<string?> GetActualAgRoleAsync(int instanceId);
    Task<List<AgRoleStatus>> CheckAllInstanceRolesAsync();

    // One detection email per mismatch row (state persisted in AgRoleMismatchLog).
    Task SendPendingDetectionAlertsAsync();
    // One resolution email per mismatch row.
    Task SendPendingResolutionAlertsAsync();

    Task MarkResolvedAsync(int instanceId);
}
