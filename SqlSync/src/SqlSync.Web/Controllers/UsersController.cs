using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Core.Services;
using SqlSync.Web.Models;

namespace SqlSync.Web.Controllers;

[Authorize(Roles = "SysAdmin")]
public class UsersController : Controller
{
    private readonly IUserRepository _userRepo;
    private readonly ISyncGroupRepository _groupRepo;
    private readonly AuthService _auth;

    public UsersController(IUserRepository userRepo, ISyncGroupRepository groupRepo, AuthService auth)
    {
        _userRepo = userRepo;
        _groupRepo = groupRepo;
        _auth = auth;
    }

    public async Task<IActionResult> Index()
    {
        var users = await _userRepo.GetAllAsync();
        return View(users);
    }

    public IActionResult Create() => View(new CreateUserViewModel());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateUserViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var existing = await _userRepo.GetByUsernameAsync(model.Username);
        if (existing != null)
        {
            ModelState.AddModelError("Username", "Username already exists.");
            return View(model);
        }

        var user = new AppUser
        {
            Username = model.Username,
            DisplayName = model.DisplayName,
            PasswordHash = _auth.HashPassword(model.Password),
            Role = model.Role,
            IsActive = true
        };
        await _userRepo.CreateAsync(user);
        TempData["Success"] = $"User '{model.Username}' created.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Edit(int id)
    {
        var user = await _userRepo.GetByIdAsync(id);
        if (user == null) return NotFound();

        var allGroups = await _groupRepo.GetAllAsync();
        var userAccess = await _userRepo.GetGroupAccessAsync(id);

        ViewBag.AllGroups = allGroups;
        ViewBag.UserAccess = userAccess.Select(a => a.GroupId).ToHashSet();

        var vm = new EditUserViewModel
        {
            UserId = user.UserId,
            Username = user.Username,
            DisplayName = user.DisplayName,
            Role = user.Role,
            IsActive = user.IsActive,
            GroupIds = userAccess.Select(a => a.GroupId).ToArray()
        };
        return View(vm);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(EditUserViewModel model)
    {
        if (!ModelState.IsValid)
        {
            var allGroups = await _groupRepo.GetAllAsync();
            ViewBag.AllGroups = allGroups;
            ViewBag.UserAccess = model.GroupIds?.ToHashSet() ?? new HashSet<int>();
            return View(model);
        }

        var user = await _userRepo.GetByIdAsync(model.UserId);
        if (user == null) return NotFound();

        // Prevent SysAdmin from demoting themselves
        var currentUserId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        if (user.UserId == currentUserId && model.Role != "SysAdmin")
        {
            ModelState.AddModelError("Role", "You cannot remove your own SysAdmin role.");
            ViewBag.AllGroups = await _groupRepo.GetAllAsync();
            ViewBag.UserAccess = model.GroupIds?.ToHashSet() ?? new HashSet<int>();
            return View(model);
        }

        user.DisplayName = model.DisplayName;
        user.Role = model.Role;
        user.IsActive = model.IsActive;
        await _userRepo.UpdateAsync(user);

        // Update group access
        await _userRepo.ReplaceGroupAccessAsync(model.UserId, model.GroupIds ?? Array.Empty<int>());

        // Reset password if provided
        if (!string.IsNullOrWhiteSpace(model.NewPassword))
        {
            await _userRepo.UpdatePasswordAsync(model.UserId, _auth.HashPassword(model.NewPassword));
        }

        TempData["Success"] = $"User '{user.Username}' updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var currentUserId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        if (id == currentUserId)
        {
            TempData["Error"] = "You cannot delete your own account.";
            return RedirectToAction(nameof(Index));
        }

        await _userRepo.DeleteAsync(id);
        TempData["Success"] = "User deactivated.";
        return RedirectToAction(nameof(Index));
    }
}
