using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.SyncEngine;

namespace SqlSync.WorkerService;

public class Worker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _config;

    // Tracks the last time each group was synced  (GroupId → UTC timestamp)
    private readonly Dictionary<int, DateTime> _lastSyncTime = new();

    // Tracks daily email state — mismatch alert state is persisted in AgRoleMismatchLog (one
    // detection email + one resolution email per row), not held in memory.
    private readonly Dictionary<int, DateOnly> _lastDailySummaryDate = new();
    private DateTime _lastRoleCheckTime = DateTime.MinValue;

    public Worker(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration config)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _config = config;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SqlSync Worker Service started at {Time}", DateTimeOffset.Now);

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunSyncCycleAsync(stoppingToken); }
            catch (Exception ex) { _logger.LogError(ex, "Error in sync cycle"); }

            // Tick every 1 minute — individual group intervals are enforced inside
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }

    private async Task RunSyncCycleAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var groupRepo        = scope.ServiceProvider.GetRequiredService<ISyncGroupRepository>();
        var emailRepo        = scope.ServiceProvider.GetRequiredService<IEmailReportRepository>();
        var emailService     = scope.ServiceProvider.GetRequiredService<IEmailReportService>();
        var roleCheckService = scope.ServiceProvider.GetRequiredService<IAgRoleCheckService>();
        var orchestrator     = scope.ServiceProvider.GetRequiredService<SyncOrchestrator>();

        var now   = DateTime.Now;

        // ── 1. AG Role Check (every N minutes, configurable) ─────────────────
        var roleCheckInterval = _config.GetValue("AgRoleCheck:IntervalMinutes", 5);
        if ((now - _lastRoleCheckTime).TotalMinutes >= roleCheckInterval)
        {
            _logger.LogInformation("Running AG role check");
            await roleCheckService.CheckAllInstanceRolesAsync();
            _lastRoleCheckTime = now;

            // Each AgRoleMismatchLog row gets exactly one detection email + one resolution email.
            // The check above creates new rows on detection and flips IsResolved=1 on resolution;
            // these two calls send the matching email exactly once per row, persisting the
            // sent-state in the table so a worker restart can't re-send.
            await roleCheckService.SendPendingDetectionAlertsAsync();
            await roleCheckService.SendPendingResolutionAlertsAsync();
        }

        // ── 2. Per-group sync — each group runs on its own IntervalMinutes ───
        var groups = await groupRepo.GetActiveAsync();
        foreach (var group in groups)
        {
            if (ct.IsCancellationRequested) break;

            var config = await groupRepo.GetConfigurationAsync(group.GroupId);
            if (config == null) continue;

            // Enforce each group's own interval
            var intervalMinutes = config.IntervalMinutes > 0 ? config.IntervalMinutes : 60;
            var lastSync = _lastSyncTime.GetValueOrDefault(group.GroupId, DateTime.MinValue);
            var minutesSinceLastSync = (now - lastSync).TotalMinutes;

            if (minutesSinceLastSync < intervalMinutes)
            {
                _logger.LogDebug(
                    "Group '{Group}' not due — next sync in {Remaining:F0} min (interval: {Interval} min)",
                    group.GroupName,
                    intervalMinutes - minutesSinceLastSync,
                    intervalMinutes);
            }
            else
            {
                _logger.LogInformation(
                    "Starting scheduled sync for group '{Group}' (interval: {Interval} min)",
                    group.GroupName, intervalMinutes);

                _lastSyncTime[group.GroupId] = now;
                await orchestrator.RunAsync(group.GroupId, "Scheduled");
            }

            // ── 3. Daily summary email — independent of whether a sync was due ──
            try { await SendDailySummaryIfDueAsync(group, emailRepo, emailService); }
            catch (Exception ex) { _logger.LogError(ex, "Daily summary failed for group '{Group}'", group.GroupName); }
        }
    }

    // Sends once per day, at the first tick at or after DailySummaryTime. A long sync or a restart can
    // delay it but not skip it, and EmailReportHistory stops a restart from sending it twice.
    private async Task SendDailySummaryIfDueAsync(SyncGroup group, IEmailReportRepository emailRepo, IEmailReportService emailService)
    {
        var now   = DateTime.Now;
        var today = DateOnly.FromDateTime(now);
        if (_lastDailySummaryDate.GetValueOrDefault(group.GroupId) == today) return;

        var emailConfig = await emailRepo.GetConfigByGroupAsync(group.GroupId);
        if (emailConfig is not { IsEnabled: true, SendDailySummary: true }) return;
        if (now.TimeOfDay < emailConfig.DailySummaryTime) return;

        if (!await emailRepo.HasDailySummaryAsync(group.GroupId, now))
        {
            _logger.LogInformation("Sending daily summary for group '{Group}'", group.GroupName);
            await emailService.SendDailySummaryAsync(group.GroupId);
        }
        _lastDailySummaryDate[group.GroupId] = today;
    }
}
