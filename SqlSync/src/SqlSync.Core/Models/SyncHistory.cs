namespace SqlSync.Core.Models;

public class SyncHistory
{
    public int HistoryId { get; set; }
    public int GroupId { get; set; }
    public string SyncType { get; set; } = string.Empty;
    public string TriggerType { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? Summary { get; set; }
    public string? ErrorMessage { get; set; }

    // Navigation
    public string? GroupName { get; set; }
    public List<SyncHistoryDetail> Details { get; set; } = new();
}
