namespace SqlSync.Core.DTOs;

public class AgRoleStatus
{
    public int InstanceId { get; set; }
    public string InstanceName { get; set; } = string.Empty;
    public string ConfiguredRole { get; set; } = string.Empty;
    public string? ActualAgRole { get; set; } // null = not in AG (standalone)
    public string? CheckError { get; set; } // set when the live role could not be read
    public bool IsMismatch => ActualAgRole != null &&
        !string.Equals(ConfiguredRole, ActualAgRole, StringComparison.OrdinalIgnoreCase);
    public bool IsStandalone => ActualAgRole == null && CheckError == null;
    public string BadgeClass => CheckError != null ? "warning text-dark" : IsMismatch ? "danger" : IsStandalone ? "secondary" : "success";
    public string BadgeText => CheckError != null ? "Unavailable" : IsMismatch ? "MISMATCH" : IsStandalone ? "Standalone" : "In Sync";
}
