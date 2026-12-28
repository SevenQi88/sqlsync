namespace SqlSync.Core.Models;

public class SqlInstance
{
    public int InstanceId { get; set; }
    public string InstanceName { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string ConnectionString { get; set; } = string.Empty;
    public string Role { get; set; } = "Secondary"; // "Primary" | "Secondary"
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int? CreatedByUserId { get; set; }
}
