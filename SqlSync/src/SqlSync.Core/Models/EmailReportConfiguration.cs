namespace SqlSync.Core.Models;

public class EmailReportConfiguration
{
    public int ReportConfigId { get; set; }
    public int GroupId { get; set; }
    public bool IsEnabled { get; set; } = true;
    public bool SendOnFailureOnly { get; set; } = false;
    public bool SendAfterEachSync { get; set; } = true;
    public bool SendDailySummary { get; set; } = true;
    public TimeSpan DailySummaryTime { get; set; } = new TimeSpan(8, 0, 0);
    public string ToAddresses { get; set; } = string.Empty;
    public string? CcAddresses { get; set; }
    public string MailProfileName { get; set; } = "Default";
    public string EmailSubjectPrefix { get; set; } = "[SqlSync]";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
