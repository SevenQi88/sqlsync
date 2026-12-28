using System.Text.Json;

namespace SqlSync.Core.Helpers;

// Reads the JSON arrays stored in SyncConfiguration.ExcludeLoginList / ExcludeJobList.
public static class ExcludeList
{
    // SQL Server creates this maintenance job on every instance, so each server keeps its own copy.
    private const string BuiltInPolicyJob = "syspolicy_purge_history";

    public static HashSet<string> Parse(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(JsonSerializer.Deserialize<List<string>>(json) ?? new(), StringComparer.OrdinalIgnoreCase);

    public static HashSet<string> ParseJobs(string? json)
    {
        var excludes = Parse(json);
        excludes.Add(BuiltInPolicyJob);
        return excludes;
    }
}
