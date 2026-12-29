using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Data;
using SqlSync.SyncEngine;
using SqlSync.SyncEngine.Models;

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
            var message = Describe(result);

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
        TempData["SyncResult"] = Describe(result);
        return RedirectToAction("Index", "History");
    }

    private static string Describe(SyncResult result)
    {
        if (result.Skipped) return $"Sync skipped: {result.SkipReason}";
        if (!result.Success) return $"Sync failed: {result.ErrorMessage}";
        return $"Sync completed — Status: {result.StatusText}, Created: {result.TotalCreated}, Updated: {result.TotalUpdated}, Unchanged: {result.TotalUnchanged}, Failed: {result.TotalFailed}"
            + (string.IsNullOrEmpty(result.ErrorMessage) ? "" : $". {result.ErrorMessage}");
    }

    public async Task<IActionResult> Validate(int groupId, bool notSynced = false)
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
        var results = await _validation.ValidateGroupAsync(groupId, notSynced);
        ViewBag.Group = group;
        ViewBag.NotSynced = notSynced;
        return View(results);
    }
}
