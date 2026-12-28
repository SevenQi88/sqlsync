using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;
using System.Text;

namespace SqlSync.Web.Services;

public class WebEmailReportService : IEmailReportService
{
    private readonly IEmailReportRepository _emailRepo;
    private readonly ISyncHistoryRepository _historyRepo;
    private readonly ISyncGroupRepository _groupRepo;
    private readonly DbConnectionFactory _factory;
    private readonly ILogger<WebEmailReportService> _logger;
    private readonly IConfiguration _config;

    public WebEmailReportService(IEmailReportRepository emailRepo, ISyncHistoryRepository historyRepo,
        ISyncGroupRepository groupRepo, DbConnectionFactory factory,
        ILogger<WebEmailReportService> logger, IConfiguration config)
    {
        _emailRepo = emailRepo; _historyRepo = historyRepo; _groupRepo = groupRepo;
        _factory = factory; _logger = logger; _config = config;
    }

    public async Task SendPostSyncReportAsync(int groupId, int historyId)
    {
        var cfg = await _emailRepo.GetConfigByGroupAsync(groupId);
        if (cfg == null || !cfg.IsEnabled || !cfg.SendAfterEachSync) return;
        var history = await _historyRepo.GetByIdAsync(historyId);
        if (history == null) return;
        if (cfg.SendOnFailureOnly && history.Status == "Success") return;
        var html = await GenerateHtmlReportAsync(groupId, historyId);
        var subject = $"{cfg.EmailSubjectPrefix} Sync Report — {history.GroupName} — {DateTime.Now:yyyy-MM-dd HH:mm} [{history.Status}]";
        await SendAsync(cfg, subject, html, historyId, "AfterSync");
    }

    public async Task SendDailySummaryAsync(int groupId)
    {
        var cfg = await _emailRepo.GetConfigByGroupAsync(groupId);
        if (cfg == null || !cfg.IsEnabled || !cfg.SendDailySummary) return;
        var group = await _groupRepo.GetByIdAsync(groupId);
        var html = await GenerateHtmlReportAsync(groupId);
        var subject = $"{cfg.EmailSubjectPrefix} Daily Sync Summary — {group?.GroupName} — {DateTime.Now:yyyy-MM-dd}";
        await SendAsync(cfg, subject, html, null, "DailySummary");
    }

    public async Task SendOnDemandReportAsync(int groupId)
    {
        var cfg = await _emailRepo.GetConfigByGroupAsync(groupId);
        if (cfg == null || !cfg.IsEnabled) return;
        var group = await _groupRepo.GetByIdAsync(groupId);
        var html = await GenerateHtmlReportAsync(groupId);
        var subject = $"{cfg.EmailSubjectPrefix} On-Demand Report — {group?.GroupName} — {DateTime.Now:yyyy-MM-dd HH:mm}";
        await SendAsync(cfg, subject, html, null, "OnDemand");
    }

    public async Task<string> GenerateHtmlReportAsync(int groupId, int? historyId = null)
    {
        var group = await _groupRepo.GetByIdAsync(groupId);
        var recentHistory = (await _historyRepo.GetByGroupAsync(groupId, 10)).ToList();
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset='utf-8'><style>body{font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#333}table{border-collapse:collapse;width:100%}th{background:#2c3e50;color:#fff;padding:8px 12px;text-align:left}td{padding:7px 12px;border-bottom:1px solid #ddd}.success{background:#d4edda!important}.warning{background:#fff3cd!important}.failed{background:#f8d7da!important}</style></head><body>");
        sb.Append($"<div style='background:#2c3e50;color:#fff;padding:16px;margin-bottom:16px'><h2 style='margin:0'>SQL Server Sync Status Report</h2><p style='margin:4px 0 0;opacity:.8'>Group: <strong>{group?.GroupName}</strong> | Primary: <strong>{group?.PrimaryInstance?.InstanceName}</strong> | {DateTime.Now:yyyy-MM-dd HH:mm}</p></div>");
        sb.Append("<h3>Recent Sync Runs</h3><table><tr><th>Started</th><th>Status</th><th>Summary</th></tr>");
        foreach (var h in recentHistory)
        {
            var cls = h.Status == "Success" ? "success" : h.Status == "Failed" ? "failed" : "warning";
            sb.Append($"<tr class='{cls}'><td>{h.StartedAt:yyyy-MM-dd HH:mm}</td><td>{h.Status}</td><td>{h.Summary ?? h.ErrorMessage ?? "-"}</td></tr>");
        }
        sb.Append("</table>");
        if (historyId.HasValue)
        {
            var details = (await _historyRepo.GetDetailsAsync(historyId.Value)).ToList();
            if (details.Any())
            {
                sb.Append("<h3>Detail</h3><table><tr><th>Target</th><th>Type</th><th>Object</th><th>Action</th></tr>");
                foreach (var d in details)
                    sb.Append($"<tr><td>{d.TargetInstanceName}</td><td>{d.ObjectType}</td><td>{d.ObjectName}</td><td>{d.Action}</td></tr>");
                sb.Append("</table>");
            }
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }

    private async Task SendAsync(EmailReportConfiguration cfg, string subject, string html, int? historyId, string type)
    {
        var record = new EmailReportHistory { GroupId = cfg.GroupId, HistoryId = historyId, ReportType = type, ToAddresses = cfg.ToAddresses, Subject = subject };
        try
        {
            using var conn = _factory.CreateCentralConnection();
            await conn.ExecuteAsync("EXEC msdb.dbo.sp_send_dbmail @profile_name=@P,@recipients=@R,@copy_recipients=@C,@subject=@S,@body=@B,@body_format=N'HTML'",
                new { P = cfg.MailProfileName, R = cfg.ToAddresses, C = cfg.CcAddresses ?? "", S = subject, B = html });
            record.Status = "Sent";
        }
        catch (Exception ex) { record.Status = "Failed"; record.ErrorMessage = ex.Message; _logger.LogError(ex, "Email send failed"); }
        finally { await _emailRepo.InsertHistoryAsync(record); }
    }
}
