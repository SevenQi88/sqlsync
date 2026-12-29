using System.Security.Claims;
using System.Security.Principal;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSync.Core.Models;
using SqlSync.Core.Services;
using SqlSync.Web.Models;
using SqlSync.Web.Services;

namespace SqlSync.Web.Controllers;

public class AccountController : Controller
{
    private readonly AuthService _auth;
    private readonly WindowsSignIn _windows;
    private readonly ILogger<AccountController> _logger;

    public AccountController(AuthService auth, WindowsSignIn windows, ILogger<AccountController> logger)
    {
        _auth = auth;
        _windows = windows;
        _logger = logger;
    }

    // Tries the Windows account first. manual shows the page instead, for example after signing out.
    [AllowAnonymous]
    public IActionResult Login(string? returnUrl = null, bool manual = false)
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToAction("Index", "Home");
        if (!manual && _windows.IsEnabled)
            return RedirectToAction(nameof(WindowsLogin), new { returnUrl });
        return LoginPage(new LoginViewModel(), returnUrl);
    }

    private IActionResult LoginPage(LoginViewModel model, string? returnUrl)
    {
        ViewBag.ReturnUrl = returnUrl;
        ViewBag.WindowsSignIn = _windows.IsEnabled;
        return View(nameof(Login), model);
    }

    [AllowAnonymous]
    public async Task<IActionResult> WindowsLogin(string? returnUrl = null)
    {
        if (!_windows.IsEnabled)
            return RedirectToAction(nameof(Login), new { returnUrl, manual = true });

        var result = await HttpContext.AuthenticateAsync(_windows.Scheme);
        if (result.Principal?.Identity is not WindowsIdentity { IsAuthenticated: true } account)
        {
            // Asks the browser for the Windows account. The page below is seen only if it has none to give.
            await HttpContext.ChallengeAsync(_windows.Scheme);
            return LoginPage(new LoginViewModel(), returnUrl);
        }

        var sids = account.Groups?.Select(g => g.Value).ToHashSet() ?? new HashSet<string>();
        if (account.User != null) sids.Add(account.User.Value);
        IReadOnlyList<AppUser> records;
        try
        {
            records = await _auth.SignInWithWindowsAsync(sids);
        }
        catch (Exception ex)
        {
            // A database problem must not block the sign-in page.
            _logger.LogError(ex, "Could not check Windows account {Account}. Has db/02_CreateAuthTables.sql been run since the last update?", account.Name);
            return PasswordPage($"SqlSync could not check your Windows account {account.Name}. Sign in with a username and password.", returnUrl);
        }
        if (records.Count == 0)
        {
            _logger.LogWarning("Windows account {Account} was refused: neither it nor any of its groups is registered", account.Name);
            return PasswordPage($"Your Windows account {account.Name} is not yet registered in SqlSync, or it is inactive. Sign in with a username and password, or ask an administrator to register your account or one of its AD groups.", returnUrl);
        }

        _logger.LogInformation("Windows account {Account} signed in through {Records}", account.Name, string.Join(", ", records.Select(r => r.Username)));
        // The time limit is fixed, so AD group changes are picked up at the next sign-in, at most 8 hours later.
        return await SignInAsync(records[0].UserId, account.Name, account.Name, AppUser.HighestRole(records), returnUrl,
            new AuthenticationProperties { AllowRefresh = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8) },
            records.Select(r => new Claim(UserClaims.WindowsRecordId, r.UserId.ToString())));
    }

    private IActionResult PasswordPage(string notice, string? returnUrl)
    {
        TempData["SignInNotice"] = notice;
        return RedirectToAction(nameof(Login), new { returnUrl, manual = true });
    }

    [HttpPost, AllowAnonymous, ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(LoginViewModel model, string? returnUrl = null)
    {
        if (!ModelState.IsValid) return LoginPage(model, returnUrl);

        var user = await _auth.ValidateCredentialsAsync(model.Username, model.Password);
        if (user == null)
        {
            ModelState.AddModelError("", "Invalid username or password.");
            return LoginPage(model, returnUrl);
        }

        return await SignInAsync(user.UserId, user.Username, user.DisplayName, user.Role, returnUrl,
            new AuthenticationProperties { IsPersistent = model.RememberMe });
    }

    private async Task<IActionResult> SignInAsync(int userId, string username, string displayName, string role, string? returnUrl,
        AuthenticationProperties properties, IEnumerable<Claim>? extraClaims = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(ClaimTypes.Name, username),
            new(ClaimTypes.Role, role),
            new("DisplayName", displayName)
        };
        claims.AddRange(extraClaims ?? Enumerable.Empty<Claim>());

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, properties);

        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);

        return RedirectToAction("Index", "Home");
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Login), new { manual = true });
    }

    [Authorize]
    public IActionResult ChangePassword() => View();

    [HttpPost, Authorize, ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangePassword(ChangePasswordViewModel model)
    {
        if (!ModelState.IsValid) return View(model);

        var userId = User.GetUserId();
        var (success, error) = await _auth.ChangePasswordAsync(userId, model.CurrentPassword, model.NewPassword);

        if (!success)
        {
            ModelState.AddModelError("", error);
            return View(model);
        }

        TempData["Success"] = "Password changed successfully.";
        return RedirectToAction("Index", "Home");
    }

    [AllowAnonymous]
    public IActionResult AccessDenied() => View();
}
