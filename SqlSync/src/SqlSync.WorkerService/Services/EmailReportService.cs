using Dapper;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;
using System.Text;

namespace SqlSync.WorkerService.Services;

public class EmailReportService : IEmailReportService
{
    private readonly IEmailReportRepository _emailRepo;
    private readonly ISyncHistoryRepository _historyRepo;
    private readonly ISyncGroupRepository _groupRepo;
    private readonly DbConnectionFactory _factory;
    private readonly ILogger<EmailReportService> _logger;
    private readonly IConfiguration _config;

    public EmailReportService(
        IEmailReportRepository emailRepo,
        ISyncHistoryRepository historyRepo,
        ISyncGroupRepository groupRepo,
        DbConnectionFactory factory,
        ILogger<EmailReportService> logger,
        IConfiguration config)
    {
        _emailRepo = emailRepo;
        _historyRepo = historyRepo;
        _groupRepo = groupRepo;
        _factory = factory;
        _logger = logger;
        _config = config;
    }

    public async Task SendPostSyncReportAsync(int groupId, int historyId)
    {
        var emailConfig = await _emailRepo.GetConfigByGroupAsync(groupId);
        if (emailConfig == null || !emailConfig.IsEnabled || !emailConfig.SendAfterEachSync) return;

        var history = await _historyRepo.GetByIdAsync(historyId);
        if (history == null) return;

        if (emailConfig.SendOnFailureOnly && history.Status == "Success") return;

        var html = await GenerateHtmlReportAsync(groupId, historyId);
        var subject = $"{emailConfig.EmailSubjectPrefix} Sync Report — {history.GroupName} — {DateTime.Now:yyyy-MM-dd HH:mm} [{history.Status}]";
        await SendEmailAsync(emailConfig, subject, html, historyId, "AfterSync");
    }

    public async Task SendDailySummaryAsync(int groupId)
    {
        var emailConfig = await _emailRepo.GetConfigByGroupAsync(groupId);
        if (emailConfig == null || !emailConfig.IsEnabled || !emailConfig.SendDailySummary) return;

        var html = await GenerateHtmlReportAsync(groupId);
        var group = await _groupRepo.GetByIdAsync(groupId);
        var subject = $"{emailConfig.EmailSubjectPrefix} Daily Sync Summary — {group?.GroupName} — {DateTime.Now:yyyy-MM-dd}";
        await SendEmailAsync(emailConfig, subject, html, null, "DailySummary");
    }

    public async Task SendOnDemandReportAsync(int groupId)
    {
        var emailConfig = await _emailRepo.GetConfigByGroupAsync(groupId);
        if (emailConfig == null || !emailConfig.IsEnabled) return;

        var html = await GenerateHtmlReportAsync(groupId);
        var group = await _groupRepo.GetByIdAsync(groupId);
        var subject = $"{emailConfig.EmailSubjectPrefix} On-Demand Report — {group?.GroupName} — {DateTime.Now:yyyy-MM-dd HH:mm}";
        await SendEmailAsync(emailConfig, subject, html, null, "OnDemand");
    }

    public async Task<string> GenerateHtmlReportAsync(int groupId, int? historyId = null)
    {
        var group = await _groupRepo.GetByIdAsync(groupId);
        var recentHistory = (await _historyRepo.GetByGroupAsync(groupId, 10)).ToList();

        var html = new StringBuilder();
        html.Append(@"<!DOCTYPE html><html><head><meta charset='utf-8'>
<style>
  body { font-family: Segoe UI, Arial, sans-serif; font-size: 14px; color: #333; }
  table { border-collapse: collapse; width: 100%; }
  th { background: #2c3e50; color: #fff; padding: 8px 12px; text-align: left; }
  td { padding: 7px 12px; border-bottom: 1px solid #ddd; }
  tr:nth-child(even) td { background: #f9f9f9; }
  .success { background-color: #d4edda !important; color: #155724; }
  .warning { background-color: #fff3cd !important; color: #856404; }
  .failed  { background-color: #f8d7da !important; color: #721c24; }
  .header  { background: #2c3e50; color: #fff; padding: 16px; margin-bottom: 16px; }
  .header h2 { margin: 0; }
  .header p  { margin: 4px 0 0; opacity: 0.8; }
  .section   { margin-bottom: 24px; }
  .badge     { display: inline-block; padding: 3px 9px; border-radius: 4px; font-size: 12px; font-weight: bold; }
</style></head><body>");

        html.Append($@"<div class='header'>
  <h2>SQL Server Instance Sync Status Report</h2>
  <p>Group: <strong>{group?.GroupName}</strong> &nbsp;|&nbsp;
     Primary: <strong>{group?.PrimaryInstance?.InstanceName}</strong> &nbsp;|&nbsp;
     Generated: {DateTime.Now:yyyy-MM-dd HH:mm}</p>
</div>");

        // Recent sync runs table
        html.Append("<div class='section'><h3>Recent Sync Runs</h3><table>");
        html.Append("<tr><th>Started</th><th>Type</th><th>Trigger</th><th>Status</th><th>Summary</th></tr>");
        foreach (var h in recentHistory)
        {
            var cssClass = h.Status == "Success" ? "success" : h.Status == "Failed" ? "failed" : "warning";
            html.Append($"<tr class='{cssClass}'>");
            html.Append($"<td>{h.StartedAt:yyyy-MM-dd HH:mm}</td>");
            html.Append($"<td>{h.SyncType}</td>");
            html.Append($"<td>{h.TriggerType}</td>");
            html.Append($"<td><strong>{h.Status}</strong></td>");
            html.Append($"<td>{h.Summary ?? h.ErrorMessage ?? "-"}</td>");
            html.Append("</tr>");
        }
        html.Append("</table></div>");

        if (historyId.HasValue)
        {
            var details = (await _historyRepo.GetDetailsAsync(historyId.Value)).ToList();
            if (details.Any())
            {
                html.Append("<div class='section'><h3>Sync Detail</h3><table>");
                html.Append("<tr><th>Target</th><th>Type</th><th>Object</th><th>Action</th><th>Message</th></tr>");
                foreach (var d in details)
                {
                    var cssClass = d.Action == "Failed" ? "failed" : "";
                    html.Append($"<tr class='{cssClass}'><td>{d.TargetInstanceName}</td><td>{d.ObjectType}</td><td>{d.ObjectName}</td><td>{d.Action}</td><td>{d.Message}</td></tr>");
                }
                html.Append("</table></div>");
            }
        }

        var webUrl = _config["EmailReport:WebAppBaseUrl"] ?? "http://localhost:5000";
        html.Append($@"<p style='margin-top:24px;font-size:12px;color:#888;'>
  <a href='{webUrl}/history'>View Full History</a> &nbsp;|&nbsp;
  <a href='{webUrl}/groups'>Manage Groups</a>
</p>");

        html.Append("</body></html>");
        return html.ToString();
    }

    private async Task SendEmailAsync(EmailReportConfiguration emailConfig, string subject, string htmlBody, int? historyId, string reportType)
    {
        var emailHistory = new EmailReportHistory
        {
            GroupId = emailConfig.GroupId,
            HistoryId = historyId,
            ReportType = reportType,
            ToAddresses = emailConfig.ToAddresses,
            Subject = subject
        };

        try
        {
            using var conn = _factory.CreateCentralConnection();
            await conn.ExecuteAsync(@"
                EXEC msdb.dbo.sp_send_dbmail
                    @profile_name  = @ProfileName,
                    @recipients    = @Recipients,
                    @copy_recipients = @CcRecipients,
                    @subject       = @Subject,
                    @body          = @Body,
                    @body_format   = N'HTML'",
                new
                {
                    ProfileName = emailConfig.MailProfileName,
                    Recipients = emailConfig.ToAddresses,
                    CcRecipients = emailConfig.CcAddresses ?? "",
                    Subject = subject,
                    Body = htmlBody
                });

            emailHistory.Status = "Sent";
            _logger.LogInformation("Email sent: {Subject}", subject);
        }
        catch (Exception ex)
        {
            emailHistory.Status = "Failed";
            emailHistory.ErrorMessage = ex.Message;
            _logger.LogError(ex, "Failed to send email: {Subject}", subject);
        }
        finally
        {
            await _emailRepo.InsertHistoryAsync(emailHistory);
        }
    }
}
