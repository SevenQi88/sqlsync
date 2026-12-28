using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface IMismatchAlertConfigRepository
{
    Task<IEnumerable<MismatchAlertConfig>> GetAllAsync();
    Task<IEnumerable<MismatchAlertConfig>> GetEnabledAsync();
    Task<MismatchAlertConfig?> GetByIdAsync(int configId);
    Task<int> InsertAsync(MismatchAlertConfig config);
    Task UpdateAsync(MismatchAlertConfig config);
    Task DeleteAsync(int configId);
}
