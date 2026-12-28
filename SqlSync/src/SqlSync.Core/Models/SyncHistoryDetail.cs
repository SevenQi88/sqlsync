namespace SqlSync.Core.Models;

public class SyncHistoryDetail
{
    public int DetailId { get; set; }
    public int HistoryId { get; set; }
    public int TargetInstanceId { get; set; }
    public string? ObjectType { get; set; }
    public string? ObjectName { get; set; }
    public string? Action { get; set; }
    public string? Message { get; set; }

    // Navigation
    public string? TargetInstanceName { get; set; }
}
