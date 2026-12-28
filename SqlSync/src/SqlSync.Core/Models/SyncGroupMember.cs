namespace SqlSync.Core.Models;

public class SyncGroupMember
{
    public int MemberId { get; set; }
    public int GroupId { get; set; }
    public int SecondaryInstanceId { get; set; }
    public int SyncOrder { get; set; } = 1;

    // Navigation
    public SqlInstance? SecondaryInstance { get; set; }
}
