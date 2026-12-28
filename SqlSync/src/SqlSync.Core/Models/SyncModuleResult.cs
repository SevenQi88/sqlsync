namespace SqlSync.Core.Models;

public class SyncModuleResult
{
    public string ModuleName { get; set; } = string.Empty;
    public bool Success { get; set; }
    public int ObjectsCreated { get; set; }
    public int ObjectsUpdated { get; set; }
    public int ObjectsSkipped { get; set; }
    // Objects that already matched the primary and were left untouched on the secondary.
    public int ObjectsUnchanged { get; set; }
    public int ObjectsFailed { get; set; }
    public List<string> Messages { get; set; } = new();
    public string? ErrorMessage { get; set; }

    public static SyncModuleResult Skipped(string moduleName, string reason) => new()
    {
        ModuleName = moduleName,
        Success = true,
        ObjectsSkipped = 0,
        Messages = new List<string> { $"Skipped: {reason}" }
    };
}
