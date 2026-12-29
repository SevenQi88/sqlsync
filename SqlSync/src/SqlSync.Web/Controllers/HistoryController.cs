using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Web.Services;

namespace SqlSync.Web.Controllers;

[Authorize]
public class HistoryController : Controller
{
    private readonly ISyncHistoryRepository _historyRepo;
    private readonly ISyncGroupRepository _groupRepo;
    private readonly IUserRepository _userRepo;

    public HistoryController(ISyncHistoryRepository historyRepo, ISyncGroupRepository groupRepo, IUserRepository userRepo)
    {
        _historyRepo = historyRepo;
        _groupRepo = groupRepo;
        _userRepo = userRepo;
    }

    public async Task<IActionResult> Index()
    {
        var userIds = User.GetUserIds();
        var isSysAdmin = User.IsInRole("SysAdmin");

        var history = isSysAdmin
            ? await _historyRepo.GetRecentAsync(100)
            : await _historyRepo.GetRecentForUserAsync(userIds, 100);

        return View(history);
    }

    public async Task<IActionResult> Detail(int id)
    {
        var history = await _historyRepo.GetByIdAsync(id);
        if (history == null) return NotFound();

        // Access check for non-admin users
        if (!User.IsInRole("SysAdmin"))
        {
            var userIds = User.GetUserIds();
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userIds)).ToHashSet();
            if (!accessibleGroupIds.Contains(history.GroupId))
                return Forbid();
        }

        var details = await _historyRepo.GetDetailsAsync(id);
        ViewBag.Details = details;
        return View(history);
    }

    [HttpPost, ValidateAntiForgeryToken, Authorize(Roles = "SysAdmin")]
    public async Task<IActionResult> Purge(int days)
    {
        if (days < 1) days = 1;
        try
        {
            var deleted = await _historyRepo.PurgeAsync(days);
            TempData["Success"] = $"Purged {deleted} sync history record(s) older than {days} day(s), including their detail rows.";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"Purge failed: {ex.Message}";
        }
        return RedirectToAction(nameof(Index));
    }
}
