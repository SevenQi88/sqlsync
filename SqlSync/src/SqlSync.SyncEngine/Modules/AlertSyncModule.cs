using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.DTOs;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.SyncEngine.Modules;

public class AlertSyncModule : ISyncModule
{
    private readonly ILogger<AlertSyncModule> _logger;
    public string ModuleName => "Alerts";

    public AlertSyncModule(ILogger<AlertSyncModule> logger) => _logger = logger;

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            var primaryAlerts = await GetAlertsAsync(primConn);
            var secondaryAlerts = (await GetAlertsAsync(secConn))
                .ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
            var secondaryOperators = (await secConn.QueryAsync<string>("SELECT name FROM msdb.dbo.sysoperators"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var secondaryJobs = (await secConn.QueryAsync<string>("SELECT name FROM msdb.dbo.sysjobs"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var secondaryService = await secConn.ExecuteScalarAsync<string>("SELECT @@SERVICENAME") ?? DefaultInstance;

            foreach (var alert in primaryAlerts)
            {
                try
                {
                    AdaptToInstance(alert, secondaryService);

                    // Jobs are synced after alerts, so the job may only be there on the next run.
                    var missingJob = alert.JobName != null && !secondaryJobs.Contains(alert.JobName) ? alert.JobName : null;
                    if (missingJob != null) alert.JobName = null;

                    if (!secondaryAlerts.TryGetValue(alert.Name, out var secAlert))
                    {
                        await secConn.ExecuteAsync(@"
                            EXEC msdb.dbo.sp_add_alert
                                @name = @Name,
                                @message_id = @MessageId,
                                @severity = @Severity,
                                @enabled = @Enabled,
                                @delay_between_responses = @DelayBetweenResponses,
                                @notification_message = @NotificationMessage,
                                @include_event_description_in = @IncludeEventDescription,
                                @database_name = @DatabaseName,
                                @event_description_keyword = @EventKeyword,
                                @performance_condition = @PerformanceCondition,
                                @wmi_namespace = @WmiNamespace,
                                @wmi_query = @WmiQuery,
                                @job_name = @JobName",
                            new { alert.Name, alert.MessageId, alert.Severity, alert.Enabled, alert.DelayBetweenResponses,
                                  alert.NotificationMessage, alert.IncludeEventDescription, alert.DatabaseName,
                                  alert.EventKeyword, alert.PerformanceCondition, alert.WmiNamespace, alert.WmiQuery, alert.JobName });

                        var added = await AddMissingNotificationsAsync(secConn, alert, new List<string>(), secondaryOperators);
                        result.ObjectsCreated++;
                        result.Log("Created", alert.Name, $"Created alert: {alert.Name}" + (added.Count > 0 ? $" (notifies {string.Join(", ", added)})" : "")
                            + (missingJob != null ? $". It does not start job [{missingJob}] yet, because the job is not on the secondary. Sync again after the job is copied." : ""));
                        continue;
                    }

                    var changes = new List<string>();

                    var settingsDiffer = DescribeDifferences(alert, secAlert);
                    if (settingsDiffer.Count > 0)
                    {
                        await secConn.ExecuteAsync(@"
                            EXEC msdb.dbo.sp_update_alert
                                @name = @Name,
                                @message_id = @MessageId,
                                @severity = @Severity,
                                @enabled = @Enabled,
                                @delay_between_responses = @DelayBetweenResponses,
                                @notification_message = @NotificationMessage,
                                @include_event_description_in = @IncludeEventDescription,
                                @database_name = @DatabaseName,
                                @event_description_keyword = @EventKeyword,
                                @performance_condition = @PerformanceCondition,
                                @wmi_namespace = @WmiNamespace,
                                @wmi_query = @WmiQuery,
                                @job_name = @JobName",
                            new { alert.Name, alert.MessageId, alert.Severity, alert.Enabled, alert.DelayBetweenResponses,
                                  alert.NotificationMessage, alert.IncludeEventDescription, alert.DatabaseName,
                                  alert.EventKeyword, alert.PerformanceCondition, alert.WmiNamespace, alert.WmiQuery, alert.JobName });
                        changes.AddRange(settingsDiffer);
                    }

                    // Add e-mail notifications that exist on the primary but not on the secondary (never removes any).
                    // Operators that already have any notification on the secondary are left alone, because
                    // sp_add_notification fails for an existing alert/operator pair.
                    var addedOps = await AddMissingNotificationsAsync(secConn, alert, secAlert.NotifiedOperators, secondaryOperators);
                    if (addedOps.Count > 0) changes.Add($"added notification for {string.Join(", ", addedOps)}");

                    if (changes.Count == 0)
                    {
                        // Identical — leave the secondary's alert untouched.
                        result.ObjectsUnchanged++;
                    }
                    else
                    {
                        result.ObjectsUpdated++;
                        result.Log("Updated", alert.Name, $"Updated alert: {alert.Name} ({string.Join("; ", changes)})");
                    }
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Log("Failed", alert.Name, $"Failed alert [{alert.Name}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to sync alert {Alert}", alert.Name);
                }
            }
            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _logger.LogError(ex, "AlertSyncModule failed");
        }
        return result;
    }

    // One row per alert, with its e-mail operators collected into a list.
    private static async Task<List<AlertInfo>> GetAlertsAsync(SqlConnection conn)
    {
        const string alertSql = @"
            SELECT a.name AS Name, a.message_id AS MessageId, a.severity AS Severity,
                   a.enabled AS Enabled, a.delay_between_responses AS DelayBetweenResponses,
                   a.notification_message AS NotificationMessage,
                   a.include_event_description AS IncludeEventDescription, a.event_description_keyword AS EventKeyword,
                   -- A WMI alert (event_id 8) keeps its namespace and query in the columns of the other alert types.
                   CASE WHEN a.event_id = 8 THEN NULL ELSE a.database_name END AS DatabaseName,
                   CASE WHEN a.event_id = 8 THEN NULL ELSE a.performance_condition END AS PerformanceCondition,
                   CASE WHEN a.event_id = 8 THEN a.database_name END AS WmiNamespace,
                   CASE WHEN a.event_id = 8 THEN a.performance_condition END AS WmiQuery,
                   j.name AS JobName
            FROM msdb.dbo.sysalerts a
            LEFT JOIN msdb.dbo.sysjobs j ON j.job_id = a.job_id
            ORDER BY a.name";

        // notification_method is a bitmask: 1 = e-mail, 2 = pager, 4 = net send.
        const string notifySql = @"
            SELECT a.name AS AlertName, o.name AS OperatorName, n.notification_method AS Method
            FROM msdb.dbo.sysnotifications n
            JOIN msdb.dbo.sysalerts a ON n.alert_id = a.id
            JOIN msdb.dbo.sysoperators o ON n.operator_id = o.id";

        var alerts = (await conn.QueryAsync<AlertInfo>(alertSql)).ToList();
        var notifications = (await conn.QueryAsync<(string AlertName, string OperatorName, int Method)>(notifySql))
            .GroupBy(n => n.AlertName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var a in alerts)
        {
            if (!notifications.TryGetValue(a.Name, out var rows)) continue;
            a.NotifiedOperators = rows.Select(r => r.OperatorName).ToList();
            a.EmailOperators = rows.Where(r => (r.Method & 1) == 1).Select(r => r.OperatorName).ToList();
        }

        return alerts;
    }

    private static List<string> DescribeDifferences(AlertInfo p, AlertInfo s)
    {
        var diffs = new List<string>();
        if (p.Enabled != s.Enabled) diffs.Add("enabled state");
        if (p.MessageId != s.MessageId) diffs.Add("message id");
        if (p.Severity != s.Severity) diffs.Add("severity");
        if (p.DelayBetweenResponses != s.DelayBetweenResponses) diffs.Add("delay between responses");
        if (p.IncludeEventDescription != s.IncludeEventDescription) diffs.Add("include event description");
        // sp_update_alert treats NULL as "leave unchanged", so a NULL on the primary can't be pushed;
        // only compare these when the primary has a value, to avoid updating on every run.
        if (!string.IsNullOrEmpty(p.NotificationMessage) && !string.Equals(p.NotificationMessage, s.NotificationMessage, StringComparison.Ordinal))
            diffs.Add("notification message");
        if (!string.IsNullOrEmpty(p.DatabaseName) && !string.Equals(p.DatabaseName, s.DatabaseName, StringComparison.OrdinalIgnoreCase))
            diffs.Add("database");
        if (!string.IsNullOrEmpty(p.EventKeyword) && !string.Equals(p.EventKeyword, s.EventKeyword, StringComparison.Ordinal))
            diffs.Add("event text filter");
        if (p.PerformanceCondition != null && !string.Equals(p.PerformanceCondition, s.PerformanceCondition, StringComparison.OrdinalIgnoreCase))
            diffs.Add("performance condition");
        if (p.WmiQuery != null && (!string.Equals(p.WmiNamespace, s.WmiNamespace, StringComparison.OrdinalIgnoreCase) || p.WmiQuery != s.WmiQuery))
            diffs.Add("WMI query");
        if (p.JobName != null && !string.Equals(p.JobName, s.JobName, StringComparison.OrdinalIgnoreCase))
            diffs.Add("job to start");
        return diffs;
    }

    private const string DefaultInstance = "MSSQLSERVER";

    // Performance counters and the WMI namespace contain the instance name, so they are changed to the secondary's.
    private static void AdaptToInstance(AlertInfo alert, string serviceName)
    {
        if (alert.PerformanceCondition != null)
        {
            var prefix = serviceName.Equals(DefaultInstance, StringComparison.OrdinalIgnoreCase) ? "SQLServer:" : $"MSSQL${serviceName}:";
            alert.PerformanceCondition = Regex.Replace(alert.PerformanceCondition, @"^(SQLServer|MSSQL\$[^:|]+):", _ => prefix, RegexOptions.IgnoreCase);
        }
        if (alert.WmiNamespace != null)
            alert.WmiNamespace = Regex.Replace(alert.WmiNamespace, @"(\\ServerEvents\\)[^\\]+$", m => m.Groups[1].Value + serviceName, RegexOptions.IgnoreCase);
    }

    private static async Task<List<string>> AddMissingNotificationsAsync(
        SqlConnection secConn, AlertInfo alert, List<string> existingOnSecondary, HashSet<string> secondaryOperators)
    {
        var added = new List<string>();
        var existing = existingOnSecondary.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var op in alert.EmailOperators)
        {
            if (existing.Contains(op) || !secondaryOperators.Contains(op)) continue;
            await secConn.ExecuteAsync(@"
                EXEC msdb.dbo.sp_add_notification
                    @alert_name = @AlertName,
                    @operator_name = @OperatorName,
                    @notification_method = 1",
                new { AlertName = alert.Name, OperatorName = op });
            added.Add(op);
        }
        return added;
    }
}
