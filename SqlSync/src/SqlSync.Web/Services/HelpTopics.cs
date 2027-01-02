namespace SqlSync.Web.Services;

// Links each page to its topic in Views/Help/Index.cshtml. The values are the ids of the sections there.
public static class HelpTopics
{
    public static string For(string? controller, string? action) => (controller, action) switch
    {
        ("Home", "Index") => "dashboard",
        ("Groups", _) => "groups",
        ("Sync", _) => "validate",
        ("History", _) => "history",
        ("Reports", _) => "reports",
        ("Instances", "Mismatches") => "mismatches",
        ("Instances", _) => "instances",
        ("MismatchAlerts", _) => "mismatch-alerts",
        ("Users", _) => "users",
        ("Account", _) => "account",
        _ => "start"
    };
}
