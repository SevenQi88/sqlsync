using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.Web.Controllers;

[Authorize]
public class ReportsController : Controller
{
    private readonly IEmailReportRepository _repo;
    private readonly IEmailReportService _emailService;
    private readonly ISyncGroupRepository _groupRepo;
    private readonly IUserRepository _userRepo;

    public ReportsController(IEmailReportRepository repo, IEmailReportService emailService, ISyncGroupRepository groupRepo, IUserRepository userRepo)
    {
        _repo = repo;
        _emailService = emailService;
        _groupRepo = groupRepo;
        _userRepo = userRepo;
    }

    public async Task<IActionResult> Index()
    {
        var configs = await _repo.GetAllConfigsAsync();
        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var isSysAdmin = User.IsInRole("SysAdmin");

        var groups = isSysAdmin
            ? await _groupRepo.GetActiveAsync()
            : await _groupRepo.GetActiveForUserAsync(userId);

        // Filter email configs to only the user's accessible groups
        if (!isSysAdmin)
        {
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            configs = configs.Where(c => accessibleGroupIds.Contains(c.GroupId));
        }

        ViewBag.Groups = groups;
        return View(configs);
    }

    public async Task<IActionResult> Edit(int groupId)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessGroupAsync(groupId))
            return Forbid();

        var config = await _repo.GetConfigByGroupAsync(groupId)
            ?? new EmailReportConfiguration { GroupId = groupId };
        var group = await _groupRepo.GetByIdAsync(groupId);
        ViewBag.GroupName = group?.GroupName;
        return View(config);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(EmailReportConfiguration model)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessGroupAsync(model.GroupId))
            return Forbid();

        await _repo.SaveConfigAsync(model);
        TempData["Success"] = "Email report configuration saved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(int groupId)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessGroupAsync(groupId))
            return Forbid();

        await _emailService.SendOnDemandReportAsync(groupId);
        TempData["Success"] = "Report email sent (check Email History for status).";
        return RedirectToAction(nameof(History));
    }

    public async Task<IActionResult> Preview(int groupId)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessGroupAsync(groupId))
            return Forbid();

        var html = await _emailService.GenerateHtmlReportAsync(groupId);
        return Content(html, "text/html");
    }

    public async Task<IActionResult> History()
    {
        var history = await _repo.GetHistoryAsync(100);

        // Filter email history to only the user's accessible groups
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            history = history.Where(h => accessibleGroupIds.Contains(h.GroupId));
        }

        return View(history);
    }

    private async Task<bool> CanAccessGroupAsync(int groupId)
    {
        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
        return accessibleGroupIds.Contains(groupId);
    }

    [HttpPost]
    public async Task<IActionResult> TestMail([FromBody] TestMailRequest req)
    {
        try
        {
            var factory = HttpContext.RequestServices.GetRequiredService<SqlSync.Data.DbConnectionFactory>();
            using var conn = factory.CreateCentralConnection();
            await Dapper.SqlMapper.ExecuteAsync(conn, "EXEC msdb.dbo.sp_send_dbmail @profile_name=@P,@recipients=@R,@subject=@S,@body=@B",
                new { P = req.Profile, R = req.Email, S = "[SqlSync] Test Email", B = "Database Mail test from SqlSync." });
            return Json(new { success = true });
        }
        catch (Exception ex)
        {
            return Json(new { success = false, message = ex.Message });
        }
    }
}

public class TestMailRequest
{
    public string Profile { get; set; } = "Default";
    public string Email { get; set; } = string.Empty;
}
