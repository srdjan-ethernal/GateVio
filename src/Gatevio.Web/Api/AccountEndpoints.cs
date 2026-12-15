using System.Security.Claims;
using Gatevio.Web.Data;
using Gatevio.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Api;

/// <summary>
/// Sign-in and sign-out.
///
/// These are plain form posts rather than Blazor circuit calls because a cookie
/// can only be written on a real HTTP response — a SignalR circuit has no response
/// to attach it to.
/// </summary>
public static class AccountEndpoints
{
    public static void MapAccountEndpoints(this WebApplication app)
    {
        app.MapPost("/account/login", async (
            HttpContext ctx,
            IDbContextFactory<GatevioDb> factory) =>
        {
            // Read the form directly rather than through parameter binding: the
            // field names are then exactly what the sign-in page posts, with no
            // binding convention in between to get wrong.
            var form = await ctx.Request.ReadFormAsync();
            var email = form["email"].ToString();
            var password = form["password"].ToString();
            var safeReturn = LocalOrHome(form["returnUrl"].ToString());

            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
                return Results.Redirect($"/login?error=1&returnUrl={Uri.EscapeDataString(safeReturn)}");

            await using var db = await factory.CreateDbContextAsync();
            var normalised = email.Trim().ToLowerInvariant();
            var user = await db.Users.Include(u => u.Customer)
                .FirstOrDefaultAsync(u => u.Email == normalised);

            // One failure path for "no such user", "wrong password" and "disabled":
            // distinguishing them tells an attacker which addresses are real.
            bool ok = user is { IsActive: true }
                      && PasswordHasher.Verify(password, user.PasswordHash, user.PasswordSalt);
            if (!ok)
                return Results.Redirect($"/login?error=1&returnUrl={Uri.EscapeDataString(safeReturn)}");

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, user!.Id.ToString()),
                new(ClaimTypes.Name, user.DisplayName),
                new(ClaimTypes.Email, user.Email),
                new(ClaimTypes.Role, user.Role.ToString())
            };

            if (user.Role == UserRole.CustomerUser)
            {
                // A CustomerUser with no customer could otherwise be read as
                // unscoped. Refuse the sign-in instead.
                if (user.CustomerId is null)
                    return Results.Redirect("/login?error=1");

                claims.Add(new Claim(Tenant.CustomerIdClaim, user.CustomerId.Value.ToString()));
                claims.Add(new Claim(Tenant.CustomerNameClaim, user.Customer?.Name ?? ""));
            }

            var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(identity),
                new AuthenticationProperties { IsPersistent = true });

            user.LastLoginUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();

            return Results.Redirect(safeReturn);
        });

        app.MapPost("/account/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/login");
        });
    }

    /// <summary>
    /// Only ever redirect inside this site. An absolute or scheme-relative URL
    /// from the query string would otherwise turn sign-in into an open redirect.
    /// </summary>
    static string LocalOrHome(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "/";
        if (!url.StartsWith('/')) return "/";
        if (url.StartsWith("//") || url.StartsWith("/\\")) return "/";
        return url;
    }
}
