namespace SqlSync.Web.Models;

public class ErrorViewModel
{
    public string? RequestId { get; set; }

    public bool ShowRequestId => !string.IsNullOrEmpty(RequestId);

    // Underlying exception message; populated only for SysAdmin users.
    public string? ErrorMessage { get; set; }

    // The path of the request that failed.
    public string? Path { get; set; }
}
