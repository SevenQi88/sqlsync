namespace SqlSync.Core.Models;

public class SyncConfiguration
{
    public int ConfigId { get; set; }
    public int GroupId { get; set; }
    public bool SyncLogins { get; set; } = true;
    public bool SyncServerRoles { get; set; } = true;
    public bool SyncOperators { get; set; } = true;
    public bool SyncAlerts { get; set; } = true;
    public bool SyncJobs { get; set; } = true;
    // Also covers custom messages and SQL Agent proxies, which are copied together with Database Mail.
    public bool SyncDatabaseMail { get; set; } = true;
    public bool SyncLinkedServers { get; set; } = true;
    public string ScheduleType { get; set; } = "WindowsService";
    public int IntervalMinutes { get; set; } = 60;
    public string? ExcludeLoginList { get; set; }
    public string? ExcludeJobList { get; set; }
}
