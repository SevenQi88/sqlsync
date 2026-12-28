using Dapper;
using Microsoft.Data.SqlClient;
using SqlSync.Core.DTOs;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;
using System.Text;

namespace SqlSync.Web.Services;

public class WebAgRoleCheckService : IAgRoleCheckService
{
    private readonly IInstanceRepository _instanceRepo;
    private readonly IAgRoleMismatchRepository _mismatchRepo;
    private readonly IEmailReportRepository _emailRepo;
    private readonly DbConnectionFactory _factory;
    private readonly ILogger<WebAgRoleCheckService> _logger;
    private readonly IConfiguration _config;

    public WebAgRoleCheckService(IInstanceRepository instanceRepo, IAgRoleMismatchRepository mismatchRepo,
        IEmailReportRepository emailRepo, DbConnectionFactory factory,
        ILogger<WebAgRoleCheckService> logger, IConfiguration config)
    {
        _instanceRepo = instanceRepo; _mismatchRepo = mismatchRepo; _emailRepo = emailRepo;
        _factory = factory; _logger = logger; _config = config;
    }

    public async Task<string?> GetActualAgRoleAsync(int instanceId)
    {
        var instance = await _instanceRepo.GetByIdAsync(instanceId);
        if (instance == null) return null;
        try
        {
            using var conn = new SqlConnection(instance.ConnectionString);
            return await conn.QueryFirstOrDefaultAsync<string>(
                "SELECT rs.role_desc FROM sys.dm_hadr_availability_replica_states rs JOIN sys.availability_replicas ar ON rs.replica_id = ar.replica_id WHERE rs.is_local = 1");
        }
        catch { return null; }
    }

    public async Task<List<AgRoleStatus>> CheckAllInstanceRolesAsync()
    {
        var instances = await _instanceRepo.GetActiveAsync();
        var statuses = new List<AgRoleStatus>();
        foreach (var instance in instances)
        {
            var actual = await GetActualAgRoleAsync(instance.InstanceId);
            statuses.Add(new AgRoleStatus
            {
                InstanceId = instance.InstanceId,
                InstanceName = instance.InstanceName,
                ConfiguredRole = instance.Role,
                ActualAgRole = actual
            });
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

        var subject = $"[SqlSync] ⚠️ AG Role Mismatch Detected — {DateTime.Now:yyyy-MM-dd HH:mm}";
        var html = BuildHtml(statuses);

        if (await SendAsync(subject, html))
        {
            foreach (var m in pending)
                await _mismatchRepo.MarkDetectionEmailSentAsync(m.MismatchId);
        }
    }

    public async Task SendPendingResolutionAlertsAsync()
    {
        var pending = (await _mismatchRepo.GetUnnotifiedResolutionsAsync()).ToList();
        if (pending.Count == 0) return;

        var subject = $"[SqlSync] ✅ AG Role Mismatch Resolved — {DateTime.Now:yyyy-MM-dd HH:mm}";
        var html = BuildResolutionHtml(pending);

        if (await SendAsync(subject, html))
        {
            foreach (var m in pending)
                await _mismatchRepo.MarkResolutionEmailSentAsync(m.MismatchId);
        }
    }

    private async Task<bool> SendAsync(string subject, string html)
    {
        var configs = (await _emailRepo.GetAllConfigsAsync()).Where(c => c.IsEnabled).ToList();
        if (configs.Count == 0) return true;

        var anySuccess = false;
        foreach (var cfg in configs)
        {
            try
            {
                using var conn = _factory.CreateCentralConnection();
                await conn.ExecuteAsync("EXEC msdb.dbo.sp_send_dbmail @profile_name=@P,@recipients=@R,@subject=@S,@body=@B,@body_format=N'HTML'",
                    new { P = cfg.MailProfileName, R = cfg.ToAddresses, S = subject, B = html });
                anySuccess = true;
            }
            catch (Exception ex) { _logger.LogError(ex, "AG alert email failed for {Recipients}", cfg.ToAddresses); }
        }
        return anySuccess;
    }

    public async Task MarkResolvedAsync(int instanceId) => await _mismatchRepo.MarkResolvedAsync(instanceId);

    private string BuildResolutionHtml(IEnumerable<AgRoleMismatch> resolved)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><body style='font-family:Segoe UI,Arial,sans-serif'>");
        sb.Append("<div style='background:#27ae60;color:#fff;padding:16px'><h2>✅ Always On Role Mismatch Resolved</h2></div>");
        sb.Append("<table style='border-collapse:collapse;width:100%;margin-top:12px'><tr style='background:#2c3e50;color:#fff'>"
                + "<th style='padding:8px'>Instance</th><th style='padding:8px'>Configured Role</th><th style='padding:8px'>Actual AG Role</th>"
                + "<th style='padding:8px'>Detected</th><th style='padding:8px'>Resolved</th></tr>");
        foreach (var m in resolved)
            sb.Append($"<tr><td style='padding:8px;border-bottom:1px solid #ddd'>{m.InstanceName}</td>"
                    + $"<td style='padding:8px;border-bottom:1px solid #ddd'>{m.ConfiguredRole}</td>"
                    + $"<td style='padding:8px;border-bottom:1px solid #ddd'>{m.ActualAgRole}</td>"
                    + $"<td style='padding:8px;border-bottom:1px solid #ddd'>{m.DetectedAt:yyyy-MM-dd HH:mm}</td>"
                    + $"<td style='padding:8px;border-bottom:1px solid #ddd'>{m.ResolvedAt:yyyy-MM-dd HH:mm}</td></tr>");
        sb.Append("</table></body></html>");
        return sb.ToString();
    }

    private string BuildHtml(List<AgRoleStatus> mismatches)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><body style='font-family:Segoe UI,Arial,sans-serif'>");
        sb.Append("<div style='background:#c0392b;color:#fff;padding:16px'><h2>⚠️ Always On Role Mismatch Alert</h2></div>");
        sb.Append("<table style='border-collapse:collapse;width:100%;margin-top:12px'><tr style='background:#2c3e50;color:#fff'><th style='padding:8px'>Instance</th><th style='padding:8px'>Configured Role</th><th style='padding:8px'>Actual AG Role</th></tr>");
        foreach (var m in mismatches)
            sb.Append($"<tr><td style='padding:8px;border-bottom:1px solid #ddd'>{m.InstanceName}</td><td style='padding:8px;border-bottom:1px solid #ddd'>{m.ConfiguredRole}</td><td style='padding:8px;border-bottom:1px solid #ddd;color:red'><strong>{m.ActualAgRole}</strong></td></tr>");
        sb.Append("</table><div style='background:#fff3cd;border:1px solid #ffc107;padding:12px;margin-top:16px;border-radius:4px'><strong>⛔ Sync suspended for affected groups.</strong><br>Please update instance roles in the management console.</div></body></html>");
        return sb.ToString();
    }
}
