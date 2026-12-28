namespace SqlSync.Core.Models;

public class SyncGroup
{
    public int GroupId { get; set; }
    public string GroupName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int PrimaryInstanceId { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public int? CreatedByUserId { get; set; }

    // Navigation
    public SqlInstance? PrimaryInstance { get; set; }
    public List<SyncGroupMember> Members { get; set; } = new();
    public SyncConfiguration? Configuration { get; set; }
}
