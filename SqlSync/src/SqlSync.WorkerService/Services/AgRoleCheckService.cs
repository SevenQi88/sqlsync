using Dapper;
using Microsoft.Data.SqlClient;
using SqlSync.Core.DTOs;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;
using System.Text;

namespace SqlSync.WorkerService.Services;

public class AgRoleCheckService : IAgRoleCheckService
{
    private readonly IInstanceRepository _instanceRepo;
    private readonly IAgRoleMismatchRepository _mismatchRepo;
    private readonly IMismatchAlertConfigRepository _alertConfigRepo;
    private readonly DbConnectionFactory _factory;
    private readonly ILogger<AgRoleCheckService> _logger;
    private readonly IConfiguration _config;

    public AgRoleCheckService(
        IInstanceRepository instanceRepo,
        IAgRoleMismatchRepository mismatchRepo,
        IMismatchAlertConfigRepository alertConfigRepo,
        DbConnectionFactory factory,
        ILogger<AgRoleCheckService> logger,
        IConfiguration config)
    {
        _instanceRepo = instanceRepo;
        _mismatchRepo = mismatchRepo;
        _alertConfigRepo = alertConfigRepo;
        _factory = factory;
        _logger = logger;
        _config = config;
    }

    public async Task<string?> GetActualAgRoleAsync(int instanceId)
    {
        var instance = await _instanceRepo.GetByIdAsync(instanceId);
        if (instance == null) return null;

        try
        {
            using var conn = new SqlConnection(instance.ConnectionString);
            var role = await conn.QueryFirstOrDefaultAsync<string>(@"
                SELECT rs.role_desc
                FROM sys.dm_hadr_availability_replica_states rs
                JOIN sys.availability_replicas ar ON rs.replica_id = ar.replica_id
                WHERE rs.is_local = 1");
            return role; // null = no AG (standalone)
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot query AG role for instance {Instance}", instance.InstanceName);
            return null;
        }
    }

    public async Task<List<AgRoleStatus>> CheckAllInstanceRolesAsync()
    {
        var instances = await _instanceRepo.GetActiveAsync();
        var statuses = new List<AgRoleStatus>();

        foreach (var instance in instances)
        {
            var actualRole = await GetActualAgRoleAsync(instance.InstanceId);
            var status = new AgRoleStatus
            {
                InstanceId = instance.InstanceId,
                InstanceName = instance.InstanceName,
                ConfiguredRole = instance.Role,
                ActualAgRole = actualRole
            };
            statuses.Add(status);

            // Update mismatch log
            var activeMismatch = await _mismatchRepo.GetActiveForInstanceAsync(instance.InstanceId);
            if (status.IsMismatch)
            {
                if (activeMismatch == null)
                {
                    await _mismatchRepo.InsertAsync(new AgRoleMismatch
                    {
                        InstanceId = instance.InstanceId,
                        ConfiguredRole = instance.Role,
                        ActualAgRole = actualRole!
                    });
                    _logger.LogWarning("Role mismatch detected: {Instance} configured={Config} actual={Actual}",
                        instance.InstanceName, instance.Role, actualRole);
                }
            }
            else if (activeMismatch != null)
            {
                await _mismatchRepo.MarkResolvedAsync(instance.InstanceId);
                _logger.LogInformation("Role mismatch resolved for {Instance}", instance.InstanceName);
            }
        }

        return statuses;
    }

    public async Task SendPendingDetectionAlertsAsync()
    {
        var pending = (await _mismatchRepo.GetUnnotifiedDetectionsAsync()).ToList();
        if (pending.Count == 0) return;

        var statuses = pending.Select(m => new AgRoleStatus
        {
            InstanceId = m.InstanceId,
            InstanceName = m.InstanceName ?? $"#{m.InstanceId}",
            ConfiguredRole = m.ConfiguredRole,
            ActualAgRole = m.ActualAgRole
        }).ToList();

        // Per-config subject prefix is used; the default is "[SqlSync]".
        const string subjectCore = "⚠️ AG Role Mismatch Detected — Action Required";
        var html = BuildMismatchHtml(statuses);

        if (await SendToAlertConfigRecipientsAsync(subjectCore, html))
        {
            foreach (var m in pending)
                await _mismatchRepo.MarkDetectionEmailSentAsync(m.MismatchId);
        }
    }

    public async Task SendPendingResolutionAlertsAsync()
    {
        var pending = (await _mismatchRepo.GetUnnotifiedResolutionsAsync()).ToList();
        if (pending.Count == 0) return;

        const string subjectCore = "✅ AG Role Mismatch Resolved";
        var html = BuildResolutionHtml(pending);

        if (await SendToAlertConfigRecipientsAsync(subjectCore, html))
        {
            foreach (var m in pending)
                await _mismatchRepo.MarkResolutionEmailSentAsync(m.MismatchId);
        }
    }

    // Returns true if at least one email succeeded (so we can mark rows as notified).
    // If every recipient failed, leave the rows pending so we retry next tick.
    // If no enabled MismatchAlertConfig rows exist, mark as sent to avoid an infinite retry loop
    // (and log a warning so the operator can see they're not receiving alerts).
    private async Task<bool> SendToAlertConfigRecipientsAsync(string subjectCore, string html)
    {
        var configs = (await _alertConfigRepo.GetEnabledAsync()).ToList();
        if (configs.Count == 0)
        {
            _logger.LogWarning(
                "AG mismatch alert had no enabled MismatchAlertConfig rows; marking as sent to avoid retry loop. " +
                "Configure recipients at /MismatchAlerts in the management console.");
            return true;
        }

        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        var anySuccess = false;
        foreach (var alertConfig in configs)
        {
            var subject = $"{alertConfig.EmailSubjectPrefix} {subjectCore} — {stamp}";
            try
            {
                using var conn = _factory.CreateCentralConnection();
                await conn.ExecuteAsync(@"
                    EXEC msdb.dbo.sp_send_dbmail
                        @profile_name    = @ProfileName,
                        @recipients      = @Recipients,
                        @copy_recipients = @CcRecipients,
                        @subject         = @Subject,
                        @body            = @Body,
                        @body_format     = N'HTML'",
                    new
                    {
                        ProfileName  = alertConfig.MailProfileName,
                        Recipients   = alertConfig.ToAddresses,
                        CcRecipients = alertConfig.CcAddresses ?? "",
                        Subject      = subject,
                        Body         = html
                    });
                _logger.LogInformation("AG alert email sent to {Recipients}", alertConfig.ToAddresses);
                anySuccess = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send AG alert email to {Recipients}", alertConfig.ToAddresses);
            }
        }
        return anySuccess;
    }

    public async Task MarkResolvedAsync(int instanceId)
        => await _mismatchRepo.MarkResolvedAsync(instanceId);

    private string BuildResolutionHtml(IEnumerable<AgRoleMismatch> resolved)
    {
        var webUrl = _config["EmailReport:WebAppBaseUrl"] ?? "http://localhost:5000";
        var sb = new StringBuilder();
        sb.Append(@"<!DOCTYPE html><html><head><meta charset='utf-8'>
<style>
  body { font-family: Segoe UI, Arial, sans-serif; font-size: 14px; color: #333; }
  .ok-header { background:#27ae60; color:#fff; padding:16px; }
  .ok-header h2 { margin:0; }
  table { border-collapse:collapse; width:100%; margin-top:16px; }
  th { background:#2c3e50; color:#fff; padding:8px 12px; text-align:left; }
  td { padding:8px 12px; border-bottom:1px solid #ddd; }
  tr:nth-child(even) td { background:#f9f9f9; }
</style></head><body>");
        sb.Append($@"<div class='ok-header'>
  <h2>✅ Always On Role Mismatch Resolved</h2>
  <p>Generated: {DateTime.Now:yyyy-MM-dd HH:mm}</p>
</div>");
        sb.Append("<table><tr><th>Instance</th><th>Configured Role</th><th>Actual AG Role</th><th>Detected</th><th>Resolved</th></tr>");
        foreach (var m in resolved)
        {
            sb.Append($"<tr><td><strong>{m.InstanceName}</strong></td><td>{m.ConfiguredRole}</td><td>{m.ActualAgRole}</td>"
                    + $"<td>{m.DetectedAt:yyyy-MM-dd HH:mm}</td><td>{m.ResolvedAt:yyyy-MM-dd HH:mm}</td></tr>");
        }
        sb.Append("</table>");
        sb.Append($"<p style='margin-top:16px;font-size:12px;color:#888;'><a href='{webUrl}/instances/mismatches'>View Mismatch Log</a> &nbsp;|&nbsp; <a href='{webUrl}'>Open Management Console</a></p>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private string BuildMismatchHtml(List<AgRoleStatus> mismatches)
    {
        var webUrl = _config["EmailReport:WebAppBaseUrl"] ?? "http://localhost:5000";
        var sb = new StringBuilder();
        sb.Append(@"<!DOCTYPE html><html><head><meta charset='utf-8'>
<style>
  body { font-family: Segoe UI, Arial, sans-serif; font-size: 14px; color: #333; }
  .alert-header { background:#c0392b; color:#fff; padding:16px; }
  .alert-header h2 { margin:0; }
  table { border-collapse:collapse; width:100%; margin-top:16px; }
  th { background:#2c3e50; color:#fff; padding:8px 12px; text-align:left; }
  td { padding:8px 12px; border-bottom:1px solid #ddd; }
  tr:nth-child(even) td { background:#f9f9f9; }
  .action-box { background:#fff3cd; border:1px solid #ffc107; padding:12px; margin-top:16px; border-radius:4px; }
</style></head><body>");

        sb.Append($@"<div class='alert-header'>
  <h2>⚠️ Always On Role Mismatch Alert</h2>
  <p>Generated: {DateTime.Now:yyyy-MM-dd HH:mm} — Action Required</p>
</div>");

        sb.Append("<table><tr><th>Instance</th><th>Configured Role</th><th>Actual AG Role</th></tr>");
        foreach (var m in mismatches)
        {
            sb.Append($"<tr><td><strong>{m.InstanceName}</strong></td><td>{m.ConfiguredRole}</td><td style='color:red;'><strong>{m.ActualAgRole ?? "Unknown"}</strong></td></tr>");
        }
        sb.Append("</table>");

        sb.Append(@"<div class='action-box'>
  <strong>⛔ Sync has been SUSPENDED for affected groups until resolved.</strong><br><br>
  <strong>Action Required:</strong><ol>
  <li>Verify the failover was intentional</li>
  <li>Open the Management Console and update instance Roles</li>
  <li>Update the Sync Group Primary Instance if needed</li>
  <li>Sync will resume automatically on the next scheduled run</li>
  </ol></div>");

        sb.Append($"<p style='margin-top:16px;font-size:12px;color:#888;'><a href='{webUrl}/instances/mismatches'>View Mismatch Log</a> &nbsp;|&nbsp; <a href='{webUrl}'>Open Management Console</a></p>");
        sb.Append("</body></html>");
        return sb.ToString();
    }
}
