using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Services;
using SqlSync.Web.Models;

namespace SqlSync.Web.Controllers;

[Authorize]
public class HomeController : Controller
{
    private readonly ISyncGroupRepository _groupRepo;
    private readonly ISyncHistoryRepository _historyRepo;
    private readonly IAgRoleCheckService _roleCheck;

    public HomeController(ISyncGroupRepository groupRepo, ISyncHistoryRepository historyRepo, IAgRoleCheckService roleCheck)
    {
        _groupRepo = groupRepo;
        _historyRepo = historyRepo;
        _roleCheck = roleCheck;
    }

    public async Task<IActionResult> Index()
    {
        var userId = int.Parse(User.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        var isSysAdmin = User.IsInRole("SysAdmin");

        var groups = isSysAdmin
            ? await _groupRepo.GetActiveAsync()
            : await _groupRepo.GetActiveForUserAsync(userId);

        var recentHistory = isSysAdmin
            ? await _historyRepo.GetRecentAsync(20)
            : await _historyRepo.GetRecentForUserAsync(userId, 20);

        var roleStatuses = await _roleCheck.CheckAllInstanceRolesAsync();

        // Filter AG role statuses to only instances in the user's assigned groups
        if (!isSysAdmin)
        {
            var userGroupIds = groups.Select(g => g.GroupId).ToHashSet();
            var userInstanceIds = new HashSet<int>();
            foreach (var g in groups)
            {
                userInstanceIds.Add(g.PrimaryInstanceId);
                var members = await _groupRepo.GetMembersAsync(g.GroupId);
                foreach (var m in members)
                    userInstanceIds.Add(m.SecondaryInstanceId);
            }
            roleStatuses = roleStatuses.Where(r => userInstanceIds.Contains(r.InstanceId)).ToList();
        }

        ViewBag.Groups = groups;
        ViewBag.RecentHistory = recentHistory;
        ViewBag.RoleStatuses = roleStatuses;
        ViewBag.MismatchCount = roleStatuses.Count(r => r.IsMismatch);

        return View();
    }

    // Must always pass a model: Error.cshtml dereferences Model, and a null model makes the
    // exception handler itself throw, which leaves the browser with a blank 500
    // ("This page isn't working") instead of this page.
    [AllowAnonymous]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public IActionResult Error()
    {
        var feature = HttpContext.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
        return View(new ErrorViewModel
        {
            RequestId = System.Diagnostics.Activity.Current?.Id ?? HttpContext.TraceIdentifier,
            // Only SysAdmins see the underlying message, to help diagnose without exposing details to everyone.
            ErrorMessage = User.IsInRole("SysAdmin") ? feature?.Error?.Message : null,
            Path = feature?.Path
        });
    }
}
