using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Core.Services;

namespace SqlSync.Web.Controllers;

[Authorize]
public class GroupsController : Controller
{
    private readonly SyncGroupService _service;
    private readonly InstanceService _instanceService;
    private readonly IUserRepository _userRepo;

    public GroupsController(SyncGroupService service, InstanceService instanceService, IUserRepository userRepo)
    {
        _service = service;
        _instanceService = instanceService;
        _userRepo = userRepo;
    }

    public async Task<IActionResult> Index()
    {
        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var isSysAdmin = User.IsInRole("SysAdmin");

        var groups = isSysAdmin
            ? await _service.GetAllAsync()
            : await _service.GetAllForUserAsync(userId);

        return View(groups);
    }

    public async Task<IActionResult> Create()
    {
        await LoadInstanceLists();
        return View(new SyncGroup());
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(SyncGroup model, int[] SecondaryInstanceIds)
    {
        await ValidateInstancesAsync(model.PrimaryInstanceId, SecondaryInstanceIds);
        if (!ModelState.IsValid) { await LoadInstanceLists(); return View(model); }
        model.CreatedByUserId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var groupId = await _service.CreateAsync(model);

        // Default config
        await _service.SaveConfigurationAsync(new SyncConfiguration { GroupId = groupId });

        // Members
        for (int i = 0; i < SecondaryInstanceIds.Length; i++)
            await _service.AddMemberAsync(new SyncGroupMember { GroupId = groupId, SecondaryInstanceId = SecondaryInstanceIds[i], SyncOrder = i + 1 });

        // Auto-grant access to the creating user so they can manage this group
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            await _userRepo.GrantGroupAccessAsync(userId, groupId);
        }

        TempData["Success"] = "Sync group created.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        // Access check for non-admin users
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            if (!accessibleGroupIds.Contains(id))
                return Forbid();
        }

        var group = await _service.GetByIdAsync(id);
        if (group == null) return NotFound();
        await LoadInstanceLists();
        ViewBag.SelectedSecondaries = group.Members.Select(m => m.SecondaryInstanceId).ToList();
        ViewBag.Config = group.Configuration ?? new SyncConfiguration { GroupId = id };
        return View(group);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(SyncGroup model, int[] SecondaryInstanceIds, SyncConfiguration Config)
    {
        // Access check for non-admin users
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            if (!accessibleGroupIds.Contains(model.GroupId))
                return Forbid();
        }

        await ValidateInstancesAsync(model.PrimaryInstanceId, SecondaryInstanceIds);
        if (!ModelState.IsValid)
        {
            await LoadInstanceLists();
            ViewBag.SelectedSecondaries = SecondaryInstanceIds.ToList();
            ViewBag.Config = Config;
            return View(model);
        }
        await _service.UpdateAsync(model);

        Config.GroupId = model.GroupId;
        await _service.SaveConfigurationAsync(Config);

        await _service.RemoveAllMembersAsync(model.GroupId);
        for (int i = 0; i < SecondaryInstanceIds.Length; i++)
            await _service.AddMemberAsync(new SyncGroupMember { GroupId = model.GroupId, SecondaryInstanceId = SecondaryInstanceIds[i], SyncOrder = i + 1 });

        TempData["Success"] = "Sync group updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        // Access check for non-admin users
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            if (!accessibleGroupIds.Contains(id))
                return Forbid();
        }

        await _service.DeleteAsync(id);
        TempData["Success"] = "Sync group deactivated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> HardDelete(int id)
    {
        if (!User.IsInRole("SysAdmin"))
        {
            var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
            var accessibleGroupIds = (await _userRepo.GetAccessibleGroupIdsAsync(userId)).ToHashSet();
            if (!accessibleGroupIds.Contains(id))
                return Forbid();
        }

        var group = await _service.GetByIdAsync(id);
        if (group == null) return NotFound();
        if (group.IsActive)
        {
            TempData["Error"] = "Cannot delete an active group. Deactivate it first.";
            return RedirectToAction(nameof(Index));
        }

        await _service.HardDeleteAsync(id);
        TempData["Success"] = "Sync group permanently deleted.";
        return RedirectToAction(nameof(Index));
    }

    // The form only offers instances the user may use, but the posted ids can be anything.
    private async Task ValidateInstancesAsync(int primaryId, int[] secondaryIds)
    {
        if (secondaryIds.Contains(primaryId))
            ModelState.AddModelError("", "The primary instance cannot also be a secondary.");

        if (User.IsInRole("SysAdmin")) return;

        var accessibleIds = await GetAccessibleInstanceIdsAsync();
        if (!accessibleIds.Contains(primaryId) || secondaryIds.Any(id => !accessibleIds.Contains(id)))
            ModelState.AddModelError("", "You do not have access to one or more of the selected instances.");
    }

    private async Task LoadInstanceLists()
    {
        var all = (await _instanceService.GetActiveAsync()).ToList();

        if (!User.IsInRole("SysAdmin"))
        {
            var accessibleIds = await GetAccessibleInstanceIdsAsync();
            all = all.Where(i => accessibleIds.Contains(i.InstanceId)).ToList();
        }

        // Both selectors show every accessible active instance — the configured
        // Role on SqlInstance is metadata for AG monitoring, not a constraint
        // on which instance can serve as Primary or Secondary in a Sync Group.
        ViewBag.PrimaryInstances = all;
        ViewBag.SecondaryInstances = all;
    }

    private async Task<HashSet<int>> GetAccessibleInstanceIdsAsync()
    {
        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var instanceIds = new HashSet<int>(await _instanceService.GetIdsCreatedByAsync(userId));

        var groupIds = await _userRepo.GetAccessibleGroupIdsAsync(userId);
        foreach (var groupId in groupIds)
        {
            var group = await _service.GetByIdAsync(groupId);
            if (group == null) continue;
            instanceIds.Add(group.PrimaryInstanceId);
            var members = await _service.GetMembersAsync(groupId);
            foreach (var m in members)
                instanceIds.Add(m.SecondaryInstanceId);
        }
        return instanceIds;
    }
}
