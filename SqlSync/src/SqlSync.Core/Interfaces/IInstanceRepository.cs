using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface IInstanceRepository
{
    Task<IEnumerable<SqlInstance>> GetAllAsync();
    Task<IEnumerable<SqlInstance>> GetActiveAsync();
    Task<SqlInstance?> GetByIdAsync(int instanceId);
    Task<int> CreateAsync(SqlInstance instance);
    Task UpdateAsync(SqlInstance instance);
    Task DeleteAsync(int instanceId);
    Task HardDeleteAsync(int instanceId);
    Task UpdateRoleAsync(int instanceId, string role);
    Task<IEnumerable<int>> GetIdsCreatedByAsync(int[] userIds);
}
