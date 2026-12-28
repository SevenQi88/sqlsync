namespace SqlSync.Core.Models;

public class MismatchAlertConfig
{
    public int ConfigId { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string ToAddresses { get; set; } = string.Empty;
    public string? CcAddresses { get; set; }
    public string MailProfileName { get; set; } = "Default";
    public string EmailSubjectPrefix { get; set; } = "[SqlSync]";
    public string? Description { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
