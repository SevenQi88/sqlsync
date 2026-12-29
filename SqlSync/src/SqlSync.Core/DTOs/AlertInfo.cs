namespace SqlSync.Core.DTOs;

public class AlertInfo
{
    public string Name { get; set; } = string.Empty;
    public int MessageId { get; set; }
    public int Severity { get; set; }
    public bool Enabled { get; set; } = true;
    public int DelayBetweenResponses { get; set; }
    public string? NotificationMessage { get; set; }
    public string? DatabaseName { get; set; }
    public int IncludeEventDescription { get; set; }
    // Set for performance condition alerts: object|counter|instance|comparator|value
    public string? PerformanceCondition { get; set; }
    // Set for WMI event alerts.
    public string? WmiNamespace { get; set; }
    public string? WmiQuery { get; set; }
    public string? EventKeyword { get; set; }
    // The job the alert starts, if any.
    public string? JobName { get; set; }
    // Operators notified by e-mail (sysnotifications, notification_method includes e-mail).
    public List<string> EmailOperators { get; set; } = new();
    // Operators with any notification for this alert (e-mail, pager or net send).
    public List<string> NotifiedOperators { get; set; } = new();
}
