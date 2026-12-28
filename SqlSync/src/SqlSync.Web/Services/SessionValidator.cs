using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using SqlSync.Core.Interfaces;

namespace SqlSync.Web.Services;

// Checks each request's cookie against AppUsers, so deactivating a user or changing their role
// takes effect at once instead of when the cookie expires.
public static class SessionValidator
{
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var services = context.HttpContext.RequestServices;
        try
        {
            var user = int.TryParse(context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
                ? await services.GetRequiredService<IUserRepository>().GetByIdAsync(userId)
                : null;
            if (user is { IsActive: true } && context.Principal!.IsInRole(user.Role)) return;
        }
        catch (Exception ex)
        {
            // Treat this request as signed out but keep the cookie, so the session resumes once the database is back.
            services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SessionValidator))
                .LogError(ex, "Could not check the signed-in user");
            context.RejectPrincipal();
            return;
        }

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
