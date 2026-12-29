using Microsoft.Extensions.Logging;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;
using SqlSync.SyncEngine.Models;
using SqlSync.SyncEngine.Modules;

namespace SqlSync.SyncEngine;

public class SyncOrchestrator
{
    private readonly ISyncGroupRepository _groupRepo;
    private readonly IInstanceRepository _instanceRepo;
    private readonly ISyncHistoryRepository _historyRepo;
    private readonly IEmailReportService _emailService;
    private readonly ILogger<SyncOrchestrator> _logger;
    private readonly ILoggerFactory _loggerFactory;

    // Reads an instance's live server name and AG role. Replaceable so tests can simulate a failover.
    private Func<string, string, Task<AgRoleProbe>> _probe = AgRoleProbe.QueryAsync;

    public SyncOrchestrator(
        ISyncGroupRepository groupRepo,
        IInstanceRepository instanceRepo,
        ISyncHistoryRepository historyRepo,
        IEmailReportService emailService,
        ILoggerFactory loggerFactory)
    {
        _groupRepo = groupRepo;
        _instanceRepo = instanceRepo;
        _historyRepo = historyRepo;
        _emailService = emailService;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<SyncOrchestrator>();
    }

    public async Task<SyncResult> RunAsync(int groupId, string triggerType = "Scheduled")
    {
        var overallResult = new SyncResult { GroupId = groupId, StartedAt = DateTime.Now };

        var group = await _groupRepo.GetByIdAsync(groupId);
        if (group == null)
        {
            overallResult.Skipped = true;
            overallResult.SkipReason = $"Group {groupId} not found";
            return overallResult;
        }

        overallResult.GroupName = group.GroupName;

        var primaryInstance = await _instanceRepo.GetByIdAsync(group.PrimaryInstanceId);
        var source = primaryInstance is { Role: "Primary" }
            ? await _probe(primaryInstance.ConnectionString, "Primary")
            : null;

        // Servers outside an availability group are only synced by hand. This is their normal state, so it is
        // logged but not added to the history on every interval.
        var scheduled = triggerType == "Scheduled";
        if (scheduled && source is { Error: null, Role: null })
        {
            overallResult.Skipped = true;
            overallResult.SkipReason = $"Source instance '{primaryInstance!.InstanceName}' is not in an availability group. Use Sync Now.";
            overallResult.CompletedAt = DateTime.Now;
            _logger.LogInformation("Scheduled sync not run for group {Group}: {Reason}", group.GroupName, overallResult.SkipReason);
            return overallResult;
        }

        // Insert SyncHistory record
        var history = new SyncHistory
        {
            GroupId = groupId,
            SyncType = "All",
            TriggerType = triggerType,
            StartedAt = overallResult.StartedAt,
            Status = "Running"
        };
        var historyId = await _historyRepo.InsertHistoryAsync(history);
        history.HistoryId = historyId;

        // === PRE-SYNC GUARD: the source must be Primary both in SqlSync and on the live server ===
        if (primaryInstance == null || source == null)
            return await SkipAsync(overallResult, history,
                $"Source instance '{primaryInstance?.InstanceName}' Role is '{primaryInstance?.Role}'. Sync skipped — possible failover. Update Role in management console.");

        if (source.Error == null && source.Role != null && !source.Role.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
            return await SkipAsync(overallResult, history,
                $"Source instance '{primaryInstance.InstanceName}' is set as Primary, but its live AG role is {source.Role}. Sync skipped — possible failover. Update the instance roles and the group's primary instance.");

        var config = group.Configuration ?? new SyncConfiguration { GroupId = groupId };
        var members = await _groupRepo.GetMembersAsync(groupId);

        try
        {
            if (source.Error != null)
                throw new InvalidOperationException($"Cannot check the live role of source instance '{primaryInstance.InstanceName}', so nothing was synced. {source.Error}");

            var moduleErrors = new List<string>();

            // Build modules in execution order
            var modules = BuildModules(config);

            foreach (var member in members.OrderBy(m => m.SyncOrder))
            {
                var secondary = await _instanceRepo.GetByIdAsync(member.SecondaryInstanceId);
                if (secondary == null || !secondary.IsActive) continue;

                _logger.LogInformation("Syncing group {Group} → {Secondary}", group.GroupName, secondary.InstanceName);

                // The source must never be its own target: job sync would disable its live jobs. This catches
                // a server registered twice, and an AG listener that points at the current primary.
                var target = await _probe(secondary.ConnectionString, "Secondary");
                var targetProblem = target.Error != null
                    ? $"Cannot connect to '{secondary.InstanceName}', so it was not synced. {target.Error}"
                    : string.Equals(target.ServerName, source.ServerName, StringComparison.OrdinalIgnoreCase)
                        ? $"'{secondary.InstanceName}' is the same server as the source ({source.ServerName}), so it was not synced."
                        : null;
                if (targetProblem != null)
                {
                    _logger.LogError("Group {Group}: {Problem}", group.GroupName, targetProblem);
                    var failed = new SyncModuleResult { ModuleName = "Connection", Success = false, ObjectsFailed = 1, ErrorMessage = targetProblem };
                    overallResult.ModuleResults.Add(failed);
                    moduleErrors.Add(targetProblem);
                    await LogDetailAsync(historyId, secondary.InstanceId, failed.ModuleName, new SyncItem("Failed", secondary.InstanceName, targetProblem));
                    continue;
                }

                if (scheduled && target.Role == null)
                {
                    _logger.LogInformation("Scheduled sync not run for {Secondary}: it is not in an availability group. Use Sync Now.", secondary.InstanceName);
                    continue;
                }

                foreach (var module in modules)
                {
                    var moduleResult = await module.ExecuteAsync(primaryInstance, secondary, config);
                    overallResult.ModuleResults.Add(moduleResult);

                    // Log each item to SyncHistoryDetail
                    foreach (var item in moduleResult.Items)
                        await LogDetailAsync(historyId, secondary.InstanceId, moduleResult.ModuleName, item);

                    // The module stopped before finishing its objects.
                    if (!moduleResult.Success)
                    {
                        moduleErrors.Add($"{secondary.InstanceName} / {moduleResult.ModuleName}: {moduleResult.ErrorMessage}");
                        await LogDetailAsync(historyId, secondary.InstanceId, moduleResult.ModuleName,
                            new SyncItem("Failed", moduleResult.ModuleName, $"{moduleResult.ModuleName} sync stopped: {moduleResult.ErrorMessage}"));
                    }
                }
            }

            if (moduleErrors.Count > 0)
                overallResult.ErrorMessage = history.ErrorMessage = string.Join(Environment.NewLine, moduleErrors);

            // Success = true as long as the orchestrator didn't throw.
            // Individual module failures are captured in ModuleResults and shown as PartialSuccess.
            overallResult.Success = true;
            overallResult.CompletedAt = DateTime.Now;

            history.Status = overallResult.StatusText;
            history.CompletedAt = overallResult.CompletedAt;
            history.Summary = $"Created: {overallResult.TotalCreated}, Updated: {overallResult.TotalUpdated}, Unchanged: {overallResult.TotalUnchanged}, Failed: {overallResult.TotalFailed}";
            await _historyRepo.UpdateHistoryAsync(history);
        }
        catch (Exception ex)
        {
            overallResult.Success = false;
            overallResult.ErrorMessage = ex.Message;
            overallResult.CompletedAt = DateTime.Now;
            history.Status = "Failed";
            history.CompletedAt = overallResult.CompletedAt;
            history.ErrorMessage = ex.Message;
            await _historyRepo.UpdateHistoryAsync(history);
            _logger.LogError(ex, "Sync orchestrator failed for group {Group}", group.GroupName);
        }

        // Send post-sync email
        try { await _emailService.SendPostSyncReportAsync(groupId, historyId); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to send post-sync email for group {Group}", groupId); }

        return overallResult;
    }

    private async Task<SyncResult> SkipAsync(SyncResult result, SyncHistory history, string reason)
    {
        result.Skipped = true;
        result.SkipReason = reason;
        result.CompletedAt = DateTime.Now;
        history.Status = result.StatusText;
        history.CompletedAt = result.CompletedAt;
        history.ErrorMessage = reason;
        await _historyRepo.UpdateHistoryAsync(history);
        _logger.LogWarning("Sync skipped for group {Group}: {Reason}", result.GroupName, reason);
        return result;
    }

    private const int MaxObjectNameLength = 255; // SyncHistoryDetail.ObjectName

    private Task LogDetailAsync(int historyId, int targetInstanceId, string objectType, SyncItem item) =>
        _historyRepo.InsertDetailAsync(new SyncHistoryDetail
        {
            HistoryId = historyId,
            TargetInstanceId = targetInstanceId,
            ObjectType = objectType,
            ObjectName = item.ObjectName.Length <= MaxObjectNameLength ? item.ObjectName : item.ObjectName[..MaxObjectNameLength],
            Action = item.Action,
            Message = item.Message
        });

    private List<ISyncModule> BuildModules(SyncConfiguration config)
    {
        var modules = new List<ISyncModule>();
        if (config.SyncLogins) modules.Add(new LoginSyncModule(_loggerFactory.CreateLogger<LoginSyncModule>()));
        if (config.SyncServerRoles)
        {
            modules.Add(new ServerRoleSyncModule(_loggerFactory.CreateLogger<ServerRoleSyncModule>()));
            modules.Add(new PermissionSyncModule(_loggerFactory.CreateLogger<PermissionSyncModule>()));
        }
        if (config.SyncDatabaseMail) modules.Add(new SupportObjectSyncModule(_loggerFactory.CreateLogger<SupportObjectSyncModule>()));
        if (config.SyncOperators) modules.Add(new OperatorSyncModule(_loggerFactory.CreateLogger<OperatorSyncModule>()));
        if (config.SyncAlerts) modules.Add(new AlertSyncModule(_loggerFactory.CreateLogger<AlertSyncModule>()));
        if (config.SyncJobs) modules.Add(new JobSyncModule(_loggerFactory.CreateLogger<JobSyncModule>()));
        if (config.SyncLinkedServers) modules.Add(new LinkedServerSyncModule(_loggerFactory.CreateLogger<LinkedServerSyncModule>()));
        return modules;
    }
}
