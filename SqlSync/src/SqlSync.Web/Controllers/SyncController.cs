using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Data;
using SqlSync.SyncEngine;

namespace SqlSync.Web.Controllers;

[Authorize]
public class SyncController : Controller
{
    private readonly SyncOrchestrator _orchestrator;
    private readonly ValidationService _validation;
    private readonly ISyncGroupRepository _groupRepo;
    private readonly IUserRepository _userRepo;

    public SyncController(SyncOrchestrator orchestrator, ValidationService validation, ISyncGroupRepository groupRepo, IUserRepository userRepo)
    {
        _orchestrator = orchestrator;
        _validation = validation;
        _groupRepo = groupRepo;
        _userRepo = userRepo;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Run(int groupId)
    {
        // Access check for non-admin users
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            if (!accessibleGroupIds.Contains(groupId))
                return Request.Headers["X-Requested-With"] == "XMLHttpRequest"
                    ? Json(new { success = false, message = "Access denied." })
                    : Forbid();
        }

        var group = await _groupRepo.GetByIdAsync(groupId);
        var result = await _orchestrator.RunAsync(groupId, "Manual");

        // AJAX request — return JSON
        if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
        {
            var message = !string.IsNullOrEmpty(result.SkipReason)
                ? $"Sync skipped: {result.SkipReason}"
                : $"Sync completed — Status: {result.StatusText}, Created: {result.TotalCreated}, Updated: {result.TotalUpdated}, Unchanged: {result.TotalUnchanged}, Failed: {result.TotalFailed}";

            return Json(new
            {
                success = result.Success,
                status = result.StatusText,
                groupName = group?.GroupName ?? $"Group #{groupId}",
                message,
                created = result.TotalCreated,
                updated = result.TotalUpdated,
                unchanged = result.TotalUnchanged,
                failed = result.TotalFailed,
                skipped = result.Skipped,
                modules = result.ModuleResults.Select(m => new
                {
                    name = m.ModuleName,
                    success = m.Success,
                    created = m.ObjectsCreated,
                    updated = m.ObjectsUpdated,
                    unchanged = m.ObjectsUnchanged,
                    failed = m.ObjectsFailed,
                    skipped = m.ObjectsSkipped
                })
            });
        }

        // Regular form POST — redirect as before
        TempData["SyncResult"] = !string.IsNullOrEmpty(result.SkipReason)
            ? $"Sync skipped: {result.SkipReason}"
            : $"Sync completed — Status: {result.StatusText}, Created: {result.TotalCreated}, Updated: {result.TotalUpdated}, Unchanged: {result.TotalUnchanged}, Failed: {result.TotalFailed}";
        return RedirectToAction("Index", "History");
    }

    public async Task<IActionResult> Validate(int groupId)
    {
        // Access check for non-admin users
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            if (!accessibleGroupIds.Contains(groupId))
                return Forbid();
        }

        var group = await _groupRepo.GetByIdAsync(groupId);
        if (group == null) return NotFound();
        var results = await _validation.ValidateGroupAsync(groupId);
        ViewBag.Group = group;
        return View(results);
    }
}
