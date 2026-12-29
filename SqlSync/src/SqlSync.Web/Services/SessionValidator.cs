using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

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
            if (context.Principal?.FindFirst(ClaimTypes.NameIdentifier) != null)
            {
                // For a Windows user every record they came in with must still be active.
                var userIds = context.Principal.GetUserIds();
                var users = (await services.GetRequiredService<IUserRepository>().GetActiveByIdsAsync(userIds)).ToList();
                if (users.Count == userIds.Length && context.Principal.IsInRole(AppUser.HighestRole(users))) return;
            }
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
