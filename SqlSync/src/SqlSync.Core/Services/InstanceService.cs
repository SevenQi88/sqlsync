using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Core.Services;

public class InstanceService
{
    private readonly IInstanceRepository _repo;

    public InstanceService(IInstanceRepository repo) => _repo = repo;

    public Task<IEnumerable<SqlInstance>> GetAllAsync() => _repo.GetAllAsync();
    public Task<IEnumerable<SqlInstance>> GetActiveAsync() => _repo.GetActiveAsync();
    public Task<SqlInstance?> GetByIdAsync(int id) => _repo.GetByIdAsync(id);
    public Task<int> CreateAsync(SqlInstance instance) => _repo.CreateAsync(instance);
    public Task UpdateAsync(SqlInstance instance) => _repo.UpdateAsync(instance);
    public Task DeleteAsync(int id) => _repo.DeleteAsync(id);
    public Task HardDeleteAsync(int id) => _repo.HardDeleteAsync(id);
    public Task UpdateRoleAsync(int id, string role) => _repo.UpdateRoleAsync(id, role);
    public Task<IEnumerable<int>> GetIdsCreatedByAsync(int[] userIds) => _repo.GetIdsCreatedByAsync(userIds);

    public async Task<(bool Success, string Error)> TestConnectionAsync(string connectionString)
    {
        try
        {
            using var conn = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
            await conn.OpenAsync();
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
