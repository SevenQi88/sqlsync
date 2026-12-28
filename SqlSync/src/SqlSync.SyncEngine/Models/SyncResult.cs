using SqlSync.Core.Models;

namespace SqlSync.SyncEngine.Models;

public class SyncResult
{
    public int GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public bool Skipped { get; set; }
    public string? SkipReason { get; set; }
    public bool Success { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime CompletedAt { get; set; }
    public List<SyncModuleResult> ModuleResults { get; set; } = new();
    public string? ErrorMessage { get; set; }

    public int TotalCreated => ModuleResults.Sum(r => r.ObjectsCreated);
    public int TotalUpdated => ModuleResults.Sum(r => r.ObjectsUpdated);
    public int TotalUnchanged => ModuleResults.Sum(r => r.ObjectsUnchanged);
    public int TotalFailed => ModuleResults.Sum(r => r.ObjectsFailed);

    public string StatusText
    {
        get
        {
            if (Skipped) return "Skipped";
            if (!Success) return "Failed"; // orchestrator-level catastrophic failure only
            bool hasModuleFailures = ModuleResults.Any(r => !r.Success);
            if (TotalFailed > 0 || hasModuleFailures) return "PartialSuccess";
            return "Success";
        }
    }
}
