namespace SqlSync.Core.Models;

public class AgRoleMismatch
{
    public int MismatchId { get; set; }
    public int InstanceId { get; set; }
    public string ConfiguredRole { get; set; } = string.Empty;
    public string ActualAgRole { get; set; } = string.Empty;
    public DateTime DetectedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public bool IsResolved { get; set; }
    public DateTime? AlertEmailSentDate { get; set; }
    public DateTime? ResolutionEmailSentAt { get; set; }

    // Navigation
    public string? InstanceName { get; set; }
}
