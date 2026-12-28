using SqlSync.Core.Models;

namespace SqlSync.Core.Interfaces;

public interface ISyncModule
{
    string ModuleName { get; }
    Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config);
}
