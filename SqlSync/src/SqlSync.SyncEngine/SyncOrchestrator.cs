using Microsoft.Extensions.Logging;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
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

    public SyncOrchestrator(
        ISyncGroupRepository groupRepo,
        IInstanceRepository instanceRepo,
        ISyncHistoryRepository historyRepo,
        IEmailReportService emailService,
        ILogger<SyncOrchestrator> logger)
    {
        _groupRepo = groupRepo;
        _instanceRepo = instanceRepo;
        _historyRepo = historyRepo;
        _emailService = emailService;
        _logger = logger;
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

        // === PRE-SYNC GUARD: Check Primary role ===
        var primaryInstance = await _instanceRepo.GetByIdAsync(group.PrimaryInstanceId);
        if (primaryInstance == null || primaryInstance.Role != "Primary")
        {
            overallResult.Skipped = true;
            overallResult.SkipReason = $"Source instance '{primaryInstance?.InstanceName}' Role is '{primaryInstance?.Role}'. Sync skipped — possible failover. Update Role in management console.";
            _logger.LogWarning("Sync skipped for group {Group}: source instance role is {Role}", group.GroupName, primaryInstance?.Role);
            return overallResult;
        }

        var config = group.Configuration ?? new SyncConfiguration { GroupId = groupId };
        var members = await _groupRepo.GetMembersAsync(groupId);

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

        try
        {
            // Build modules in execution order
            var modules = BuildModules(config);

            foreach (var member in members.OrderBy(m => m.SyncOrder))
            {
                var secondary = await _instanceRepo.GetByIdAsync(member.SecondaryInstanceId);
                if (secondary == null || !secondary.IsActive) continue;

                _logger.LogInformation("Syncing group {Group} → {Secondary}", group.GroupName, secondary.InstanceName);

                foreach (var module in modules)
                {
                    var moduleResult = await module.ExecuteAsync(primaryInstance, secondary, config);
                    overallResult.ModuleResults.Add(moduleResult);

                    // Log each item to SyncHistoryDetail
                    foreach (var msg in moduleResult.Messages)
                    {
                        await _historyRepo.InsertDetailAsync(new SyncHistoryDetail
                        {
                            HistoryId = historyId,
                            TargetInstanceId = secondary.InstanceId,
                            ObjectType = moduleResult.ModuleName,
                            ObjectName = msg,
                            Action = moduleResult.Success ? "Synced" : "Failed",
                            Message = msg
                        });
                    }
                }
            }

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

    private List<ISyncModule> BuildModules(SyncConfiguration config)
    {
        var modules = new List<ISyncModule>();
        if (config.SyncLogins) modules.Add(new LoginSyncModule(Microsoft.Extensions.Logging.Abstractions.NullLogger<LoginSyncModule>.Instance));
        if (config.SyncServerRoles) modules.Add(new ServerRoleSyncModule(Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerRoleSyncModule>.Instance));
        if (config.SyncOperators) modules.Add(new OperatorSyncModule(Microsoft.Extensions.Logging.Abstractions.NullLogger<OperatorSyncModule>.Instance));
        if (config.SyncAlerts) modules.Add(new AlertSyncModule(Microsoft.Extensions.Logging.Abstractions.NullLogger<AlertSyncModule>.Instance));
        if (config.SyncJobs) modules.Add(new JobSyncModule(Microsoft.Extensions.Logging.Abstractions.NullLogger<JobSyncModule>.Instance));
        if (config.SyncLinkedServers) modules.Add(new LinkedServerSyncModule(Microsoft.Extensions.Logging.Abstractions.NullLogger<LinkedServerSyncModule>.Instance));
        return modules;
    }
}
