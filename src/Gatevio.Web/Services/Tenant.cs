using System.Security.Claims;
using Gatevio.Web.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>
/// Who is signed in, and therefore what they are allowed to see.
///
/// <see cref="CustomerId"/> is read from the signed-in principal and nowhere else.
/// Pages pass it into every aggregate query; a null value means "all customers"
/// and is only ever produced for an Operator. Nothing in a route or a form can
/// change it, so editing a URL cannot cross a tenant boundary.
/// </summary>
public class Tenant(AuthenticationStateProvider authState, IDbContextFactory<GatevioDb> dbFactory)
{
    public const string CustomerIdClaim = "gatevio:customer_id";
    public const string CustomerNameClaim = "gatevio:customer_name";

    bool _loaded;

    public bool IsAuthenticated { get; private set; }
    public bool IsOperator { get; private set; }
    public string DisplayName { get; private set; } = "";
    public string? CustomerName { get; private set; }

    /// <summary>Null for an Operator (sees everything), set for a CustomerUser.</summary>
    public int? CustomerId { get; private set; }

    /// <summary>What to show in the UI as the current scope.</summary>
    public string ScopeLabel => IsOperator ? "All customers" : CustomerName ?? "—";

    public async Task EnsureAsync()
    {
        if (_loaded) return;

        var user = (await authState.GetAuthenticationStateAsync()).User;
        IsAuthenticated = user.Identity?.IsAuthenticated == true;
        _loaded = true;
        if (!IsAuthenticated) return;

        DisplayName = user.FindFirst(ClaimTypes.Name)?.Value ?? "";
        IsOperator = user.IsInRole(nameof(UserRole.Operator));
        CustomerName = user.FindFirst(CustomerNameClaim)?.Value;

        // An Operator is the only principal allowed an unscoped view. For anyone
        // else a missing or unparseable claim must fail closed, not open — so it
        // resolves to a customer id that cannot match any row.
        if (IsOperator) { CustomerId = null; return; }
        CustomerId = int.TryParse(user.FindFirst(CustomerIdClaim)?.Value, out var id) ? id : -1;
    }

    /// <summary>True when this principal may read the given site.</summary>
    public async Task<bool> CanSeeSiteAsync(int siteId)
    {
        await EnsureAsync();
        if (IsOperator) return true;

        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Sites.AnyAsync(s => s.Id == siteId && s.CustomerId == CustomerId);
    }

    /// <summary>Applies the tenant filter to any site-rooted query.</summary>
    public IQueryable<Site> ScopeSites(IQueryable<Site> q) =>
        IsOperator ? q : q.Where(s => s.CustomerId == CustomerId);
}
