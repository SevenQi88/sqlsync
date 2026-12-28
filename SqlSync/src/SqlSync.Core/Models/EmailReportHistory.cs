namespace SqlSync.Core.Models;

public class EmailReportHistory
{
    public int EmailReportId { get; set; }
    public int GroupId { get; set; }
    public int? HistoryId { get; set; }
    public string ReportType { get; set; } = string.Empty; // AfterSync | DailySummary | OnDemand
    public DateTime SentAt { get; set; }
    public string? ToAddresses { get; set; }
    public string? Subject { get; set; }
    public string Status { get; set; } = string.Empty; // Sent | Failed
    public string? ErrorMessage { get; set; }

    // Navigation
    public string? GroupName { get; set; }
}
