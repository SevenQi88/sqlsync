using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface ISyncGroupRepository
{
    Task<IEnumerable<SyncGroup>> GetAllAsync();
    Task<IEnumerable<SyncGroup>> GetActiveAsync();
    Task<SyncGroup?> GetByIdAsync(int groupId);
    Task<int> CreateAsync(SyncGroup group);
    Task UpdateAsync(SyncGroup group);
    Task DeleteAsync(int groupId);
    Task HardDeleteAsync(int groupId);

    Task<IEnumerable<SyncGroupMember>> GetMembersAsync(int groupId);
    Task AddMemberAsync(SyncGroupMember member);
    Task RemoveMemberAsync(int memberId);
    Task RemoveAllMembersAsync(int groupId);

    Task<SyncConfiguration?> GetConfigurationAsync(int groupId);
    Task SaveConfigurationAsync(SyncConfiguration config);

    Task<bool> IsInstanceInSyncGroupAsync(int instanceId);
    Task<IEnumerable<SyncGroup>> GetAllForUserAsync(int[] userIds);
    Task<IEnumerable<SyncGroup>> GetActiveForUserAsync(int[] userIds);
}
