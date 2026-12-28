namespace SqlSync.Core.DTOs;

public class OperatorInfo
{
    public string Name { get; set; } = string.Empty;
    public string? EmailAddress { get; set; }
    public string? PagerAddress { get; set; }
    public bool Enabled { get; set; } = true;
    public int WeekdayPagerStartTime { get; set; }
    public int WeekdayPagerEndTime { get; set; }
    public int PagerDays { get; set; }
}
