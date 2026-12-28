namespace SqlSync.Core.Models;

public class UserSyncGroupAccess
{
    public int AccessId { get; set; }
    public int UserId { get; set; }
    public int GroupId { get; set; }
    public DateTime GrantedAt { get; set; }
    public string? GroupName { get; set; }
}
