using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;
using SqlSync.Core.Services;
using SqlSync.Web.Models;
using SqlSync.Web.Services;

namespace SqlSync.Web.Controllers;

[Authorize(Roles = "SysAdmin")]
public class UsersController : Controller
{
    private readonly IUserRepository _userRepo;
    private readonly ISyncGroupRepository _groupRepo;
    private readonly AuthService _auth;
    private readonly WindowsSignIn _windows;

    public UsersController(IUserRepository userRepo, ISyncGroupRepository groupRepo, AuthService auth, WindowsSignIn windows)
    {
        _userRepo = userRepo;
        _groupRepo = groupRepo;
        _auth = auth;
        _windows = windows;
    }

    public async Task<IActionResult> Index()
    {
        var users = await _userRepo.GetAllAsync();
        ViewBag.WindowsSignInOff = !_windows.IsEnabled && users.Any(u => u.IsWindows && u.IsActive);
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

    public IActionResult CreateAdAccount() => View(new CreateAdAccountViewModel());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateAdAccount(CreateAdAccountViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        string name, sid;
        bool isGroup;
        try
        {
            (name, sid, isGroup) = WindowsAccountLookup.Find(model.AccountName.Trim());
        }
        catch (InvalidOperationException ex)
        {
            ModelState.AddModelError(nameof(model.AccountName), ex.Message);
            return View(model);
        }

        if (name.Length > 100)
            ModelState.AddModelError(nameof(model.AccountName), $"The name '{name}' is longer than 100 characters.");
        else if ((await _userRepo.GetAllAsync()).Any(u => u.WindowsSid == sid || string.Equals(u.Username, name, StringComparison.OrdinalIgnoreCase)))
            ModelState.AddModelError(nameof(model.AccountName), $"'{name}' is already registered.");
        if (!ModelState.IsValid) return View(model);

        var userId = await _userRepo.CreateAsync(new AppUser
        {
            Username = name, DisplayName = model.DisplayName, Role = model.Role, WindowsSid = sid, IsWindowsGroup = isGroup
        });
        TempData["Success"] = $"AD {(isGroup ? "group" : "user")} '{name}' registered.";
        // A record with the User role sees nothing until sync groups are chosen.
        return model.Role == AppUser.SysAdmin ? RedirectToAction(nameof(Index)) : RedirectToAction(nameof(Edit), new { id = userId });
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
            IsWindows = user.IsWindows,
            IsWindowsGroup = user.IsWindowsGroup,
            GroupIds = userAccess.Select(a => a.GroupId).ToArray()
        };
        return View(vm);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(EditUserViewModel model)
    {
        var user = await _userRepo.GetByIdAsync(model.UserId);
        if (user == null) return NotFound();
        model.IsWindows = user.IsWindows;
        model.IsWindowsGroup = user.IsWindowsGroup;

        if (!ModelState.IsValid)
        {
            var allGroups = await _groupRepo.GetAllAsync();
            ViewBag.AllGroups = allGroups;
            ViewBag.UserAccess = model.GroupIds?.ToHashSet() ?? new HashSet<int>();
            return View(model);
        }

        // Prevent SysAdmin from locking themselves out
        if (User.GetUserIds().Contains(user.UserId))
        {
            if (user.Role == AppUser.SysAdmin && model.Role != AppUser.SysAdmin)
                ModelState.AddModelError("Role", "You cannot remove your own SysAdmin role.");
            if (!model.IsActive)
                ModelState.AddModelError("IsActive", "You cannot deactivate your own account or an AD group you signed in with.");
        }
        if (!ModelState.IsValid)
        {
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
        if (!user.IsWindows && !string.IsNullOrWhiteSpace(model.NewPassword))
        {
            await _userRepo.UpdatePasswordAsync(model.UserId, _auth.HashPassword(model.NewPassword));
        }

        TempData["Success"] = $"User '{user.Username}' updated.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        if (User.GetUserIds().Contains(id))
        {
            TempData["Error"] = "You cannot deactivate your own account or an AD group you signed in with.";
            return RedirectToAction(nameof(Index));
        }

        await _userRepo.DeleteAsync(id);
        TempData["Success"] = "User deactivated.";
        return RedirectToAction(nameof(Index));
    }
}
