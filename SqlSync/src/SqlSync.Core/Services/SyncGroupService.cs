using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Core.Services;

public class SyncGroupService
{
    private readonly ISyncGroupRepository _repo;

    public SyncGroupService(ISyncGroupRepository repo) => _repo = repo;

    public Task<IEnumerable<SyncGroup>> GetAllAsync() => _repo.GetAllAsync();
    public Task<IEnumerable<SyncGroup>> GetActiveAsync() => _repo.GetActiveAsync();
    public Task<IEnumerable<SyncGroup>> GetAllForUserAsync(int userId) => _repo.GetAllForUserAsync(userId);
    public Task<IEnumerable<SyncGroup>> GetActiveForUserAsync(int userId) => _repo.GetActiveForUserAsync(userId);
    public Task<SyncGroup?> GetByIdAsync(int id) => _repo.GetByIdAsync(id);
    public Task<int> CreateAsync(SyncGroup group) => _repo.CreateAsync(group);
    public Task UpdateAsync(SyncGroup group) => _repo.UpdateAsync(group);
    public Task DeleteAsync(int id) => _repo.DeleteAsync(id);
    public Task HardDeleteAsync(int id) => _repo.HardDeleteAsync(id);

    public Task<IEnumerable<SyncGroupMember>> GetMembersAsync(int groupId) => _repo.GetMembersAsync(groupId);
    public Task AddMemberAsync(SyncGroupMember member) => _repo.AddMemberAsync(member);
    public Task RemoveMemberAsync(int memberId) => _repo.RemoveMemberAsync(memberId);
    public Task RemoveAllMembersAsync(int groupId) => _repo.RemoveAllMembersAsync(groupId);

    public Task<SyncConfiguration?> GetConfigurationAsync(int groupId) => _repo.GetConfigurationAsync(groupId);
    public Task SaveConfigurationAsync(SyncConfiguration config) => _repo.SaveConfigurationAsync(config);
}
