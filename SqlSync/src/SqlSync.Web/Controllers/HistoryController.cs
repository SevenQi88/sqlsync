using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;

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
        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var isSysAdmin = User.IsInRole("SysAdmin");

        var history = isSysAdmin
            ? await _historyRepo.GetRecentAsync(100)
            : await _historyRepo.GetRecentForUserAsync(userId, 100);

        return View(history);
    }

    public async Task<IActionResult> Detail(int id)
    {
        var history = await _historyRepo.GetByIdAsync(id);
        if (history == null) return NotFound();

        // Access check for non-admin users
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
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
