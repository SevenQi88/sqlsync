namespace SqlSync.Core.DTOs;

public class AgRoleStatus
{
    public int InstanceId { get; set; }
    public string InstanceName { get; set; } = string.Empty;
    public string ConfiguredRole { get; set; } = string.Empty;
    public string? ActualAgRole { get; set; } // null = not in AG (standalone)
    public bool IsMismatch => ActualAgRole != null &&
        !string.Equals(ConfiguredRole, ActualAgRole, StringComparison.OrdinalIgnoreCase);
    public bool IsStandalone => ActualAgRole == null;
    public string BadgeClass => IsMismatch ? "danger" : IsStandalone ? "secondary" : "success";
    public string BadgeText => IsMismatch ? "MISMATCH" : IsStandalone ? "Standalone" : "In Sync";
}
