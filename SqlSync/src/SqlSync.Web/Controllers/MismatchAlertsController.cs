using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Data;

namespace SqlSync.Web.Controllers;

[Authorize(Roles = "SysAdmin")]
public class MismatchAlertsController : Controller
{
    private readonly IMismatchAlertConfigRepository _repo;
    private readonly DbConnectionFactory _factory;
    private readonly ILogger<MismatchAlertsController> _logger;

    public MismatchAlertsController(
        IMismatchAlertConfigRepository repo,
        DbConnectionFactory factory,
        ILogger<MismatchAlertsController> logger)
    {
        _repo = repo;
        _factory = factory;
        _logger = logger;
    }

    public async Task<IActionResult> Index()
    {
        var configs = await _repo.GetAllAsync();
        return View(configs);
    }

    public IActionResult Create()
        => View("Edit", new MismatchAlertConfig());

    public async Task<IActionResult> Edit(int id)
    {
        var config = await _repo.GetByIdAsync(id);
        if (config == null) return NotFound();
        return View(config);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(MismatchAlertConfig model)
    {
        if (string.IsNullOrWhiteSpace(model.ToAddresses))
        {
            TempData["Error"] = "To Addresses is required.";
            return RedirectToAction(model.ConfigId == 0 ? nameof(Create) : nameof(Edit), new { id = model.ConfigId });
        }

        if (model.ConfigId == 0)
            await _repo.InsertAsync(model);
        else
            await _repo.UpdateAsync(model);

        TempData["Success"] = "Mismatch alert configuration saved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        await _repo.DeleteAsync(id);
        TempData["Success"] = "Configuration deleted.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> TestMail(int id)
    {
        var config = await _repo.GetByIdAsync(id);
        if (config == null) return NotFound();

        var subject = $"{config.EmailSubjectPrefix} ✉️ Mismatch Alert Test — {DateTime.Now:yyyy-MM-dd HH:mm}";
        var body = @"<html><body style='font-family:Segoe UI,Arial,sans-serif'>
            <h3>SqlSync Mismatch Alert — Test Message</h3>
            <p>This is a test message confirming that AG Role Mismatch alert delivery is working for this recipient list.</p>
            <p>If you received this, SqlSync will be able to alert you when a role mismatch is detected or resolved.</p>
            </body></html>";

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
                    ProfileName  = config.MailProfileName,
                    Recipients   = config.ToAddresses,
                    CcRecipients = config.CcAddresses ?? "",
                    Subject      = subject,
                    Body         = body
                });
            TempData["Success"] = $"Test mail queued via {config.MailProfileName} to {config.ToAddresses}.";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Test mail failed for MismatchAlertConfig {ConfigId}", id);
            TempData["Error"] = $"Test mail failed: {ex.Message}";
        }

        return RedirectToAction(nameof(Index));
    }
}
