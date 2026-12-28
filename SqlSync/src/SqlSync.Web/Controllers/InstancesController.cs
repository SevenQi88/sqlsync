using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Core.Services;

namespace SqlSync.Web.Controllers;

[Authorize]
public class InstancesController : Controller
{
    private readonly InstanceService _service;
    private readonly IAgRoleCheckService _roleCheck;
    private readonly IAgRoleMismatchRepository _mismatchRepo;
    private readonly ISyncGroupRepository _syncGroupRepo;
    private readonly IUserRepository _userRepo;

    public InstancesController(InstanceService service, IAgRoleCheckService roleCheck, IAgRoleMismatchRepository mismatchRepo, ISyncGroupRepository syncGroupRepo, IUserRepository userRepo)
    {
        _service = service;
        _roleCheck = roleCheck;
        _mismatchRepo = mismatchRepo;
        _syncGroupRepo = syncGroupRepo;
        _userRepo = userRepo;
    }

    public async Task<IActionResult> Index()
    {
        var instances = await _service.GetAllAsync();
        var roleStatuses = await _roleCheck.CheckAllInstanceRolesAsync();

        var instanceList = instances.ToList();

        // Filter instances to only those in the user's assigned groups
        if (!User.IsInRole("SysAdmin"))
        {
            var accessibleInstanceIds = await GetAccessibleInstanceIdsAsync();
            instanceList = instanceList.Where(i => accessibleInstanceIds.Contains(i.InstanceId)).ToList();
            roleStatuses = roleStatuses.Where(r => accessibleInstanceIds.Contains(r.InstanceId)).ToList();
        }

        ViewBag.RoleStatuses = roleStatuses.ToDictionary(r => r.InstanceId);

        var inSyncGroup = new HashSet<int>();
        foreach (var inst in instanceList)
        {
            if (await _syncGroupRepo.IsInstanceInSyncGroupAsync(inst.InstanceId))
                inSyncGroup.Add(inst.InstanceId);
        }
        ViewBag.InSyncGroup = inSyncGroup;

        return View(instanceList);
    }

    public IActionResult Create() => View(new SqlInstance
    {
        ConnectionString = "Server=;Database=master;User Id=;TrustServerCertificate=True;"
    });

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(SqlInstance model, string? newPassword)
    {
        if (!ModelState.IsValid) return View(model);
        model.ConnectionString = InjectPassword(model.ConnectionString, newPassword ?? string.Empty);
        model.UpdatedAt = model.CreatedAt = DateTime.Now;
        model.CreatedByUserId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        await _service.CreateAsync(model);
        TempData["Success"] = "Instance created successfully.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessInstanceAsync(id))
            return Forbid();

        var instance = await _service.GetByIdAsync(id);
        if (instance == null) return NotFound();
        instance.ConnectionString = StripPassword(instance.ConnectionString);
        ViewBag.InSyncGroup = await _syncGroupRepo.IsInstanceInSyncGroupAsync(id);
        return View(instance);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(SqlInstance model, string? newPassword)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessInstanceAsync(model.InstanceId))
            return Forbid();

        if (!ModelState.IsValid) return View(model);
        if (!model.IsActive && await _syncGroupRepo.IsInstanceInSyncGroupAsync(model.InstanceId))
        {
            ModelState.AddModelError("IsActive", "Cannot deactivate an instance that belongs to a Sync Group. Remove it from all Sync Groups first.");
            ViewBag.InSyncGroup = true;
            return View(model);
        }
        var original = await _service.GetByIdAsync(model.InstanceId);
        var existingPassword = ExtractPassword(original!.ConnectionString);
        var passwordToUse = !string.IsNullOrWhiteSpace(newPassword) ? newPassword : existingPassword;
        model.ConnectionString = InjectPassword(model.ConnectionString, passwordToUse);
        model.UpdatedAt = DateTime.Now;
        await _service.UpdateAsync(model);
        TempData["Success"] = "Instance updated successfully.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessInstanceAsync(id))
            return Forbid();

        if (await _syncGroupRepo.IsInstanceInSyncGroupAsync(id))
        {
            TempData["Error"] = "Cannot deactivate an instance that belongs to a Sync Group. Remove it from all Sync Groups first.";
            return RedirectToAction(nameof(Index));
        }
        await _service.DeleteAsync(id);
        TempData["Success"] = "Instance deactivated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> HardDelete(int id)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessInstanceAsync(id))
            return Forbid();

        var instance = await _service.GetByIdAsync(id);
        if (instance == null) return NotFound();
        if (instance.IsActive)
        {
            TempData["Error"] = "Cannot delete an active instance. Deactivate it first.";
            return RedirectToAction(nameof(Index));
        }
        if (await _syncGroupRepo.IsInstanceInSyncGroupAsync(id))
        {
            TempData["Error"] = "Cannot delete an instance that still belongs to a Sync Group. Remove it from all Sync Groups first.";
            return RedirectToAction(nameof(Index));
        }
        await _service.HardDeleteAsync(id);
        TempData["Success"] = "Instance permanently deleted.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> TestConnection([FromBody] TestConnectionRequest request)
    {
        var cs = InjectPassword(request.ConnectionString, request.Password ?? string.Empty);
        var (ok, error) = await _service.TestConnectionAsync(cs);
        return Json(new { success = ok, message = ok ? "Connection successful!" : error });
    }

    private static string StripPassword(string connectionString)
    {
        return System.Text.RegularExpressions.Regex.Replace(
            connectionString, @";?\s*(Password|pwd)\s*=[^;]*", "",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim(';');
    }

    private static string InjectPassword(string connectionString, string password)
    {
        var cs = StripPassword(connectionString).TrimEnd(';');
        return string.IsNullOrWhiteSpace(password) ? cs : cs + ";Password=" + password;
    }

    private static string ExtractPassword(string connectionString)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            connectionString, @"(?:Password|pwd)\s*=([^;]*)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> FixRole(int id)
    {
        if (!User.IsInRole("SysAdmin") && !await CanAccessInstanceAsync(id))
            return Forbid();

        var status = (await _roleCheck.CheckAllInstanceRolesAsync()).FirstOrDefault(r => r.InstanceId == id);
        if (status?.ActualAgRole == null)
        {
            TempData["Error"] = "Cannot determine actual AG role for this instance.";
            return RedirectToAction(nameof(Index));
        }
        var newRole = status.ActualAgRole.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase) ? "Primary" : "Secondary";
        await _service.UpdateRoleAsync(id, newRole);
        await _roleCheck.MarkResolvedAsync(id);
        TempData["Success"] = $"Role updated to '{newRole}' and mismatch marked as resolved.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    public async Task<IActionResult> CheckRoles()
    {
        await _roleCheck.CheckAllInstanceRolesAsync();
        TempData["Success"] = "Role check completed. Dashboard updated.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Mismatches()
    {
        try
        {
            var mismatches = await _mismatchRepo.GetAllAsync(200);

            if (!User.IsInRole("SysAdmin"))
            {
                var accessibleInstanceIds = await GetAccessibleInstanceIdsAsync();
                mismatches = mismatches.Where(m => accessibleInstanceIds.Contains(m.InstanceId)).ToList();
            }

            return View(mismatches);
        }
        catch (Exception ex)
        {
            // Surface schema/migration errors directly so the user sees the real cause
            // instead of a browser "This page isn't working" / generic 500.
            ViewBag.ErrorMessage = ex.Message;
            ViewBag.IsLikelyMigrationIssue =
                ex.Message.Contains("Invalid column name", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase);
            return View(Enumerable.Empty<AgRoleMismatch>());
        }
    }

    // POST: /Instances/PurgeMismatches — delete resolved mismatch rows older than N days (SysAdmin only).
    [HttpPost, ValidateAntiForgeryToken, Authorize(Roles = "SysAdmin")]
    public async Task<IActionResult> PurgeMismatches(int days)
    {
        if (days < 1) days = 1;
        try
        {
            var deleted = await _mismatchRepo.PurgeResolvedAsync(days);
            TempData["Success"] = $"Purged {deleted} resolved mismatch record(s) resolved more than {days} day(s) ago. Active mismatches were kept.";
        }
        catch (Exception ex)
        {
            TempData["Error"] = $"Purge failed: {ex.Message}";
        }
        return RedirectToAction(nameof(Mismatches));
    }

    private async Task<HashSet<int>> GetAccessibleInstanceIdsAsync()
    {
        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var instanceIds = new HashSet<int>(await _service.GetIdsCreatedByAsync(userId));

        var groupIds = await _userRepo.GetAccessibleGroupIdsAsync(userId);
        foreach (var groupId in groupIds)
        {
            var group = await _syncGroupRepo.GetByIdAsync(groupId);
            if (group == null) continue;
            instanceIds.Add(group.PrimaryInstanceId);
            var members = await _syncGroupRepo.GetMembersAsync(groupId);
            foreach (var m in members)
                instanceIds.Add(m.SecondaryInstanceId);
        }
        return instanceIds;
    }

    private async Task<bool> CanAccessInstanceAsync(int instanceId)
    {
        var accessibleInstanceIds = await GetAccessibleInstanceIdsAsync();
        return accessibleInstanceIds.Contains(instanceId);
    }
}

public class TestConnectionRequest
{
    public string ConnectionString { get; set; } = string.Empty;
    public string? Password { get; set; }
}
