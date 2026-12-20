using System.Security.Claims;
using System.Text;
using Gatevio.Web.Data;
using Gatevio.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Api;

/// <summary>
/// Files that leave the product.
///
/// These are plain HTTP endpoints rather than Blazor downloads because a file
/// has to arrive on a real HTTP response: streaming bytes back through a SignalR
/// circuit means holding the whole document in server memory and in the browser's
/// before anything reaches disk, for no benefit.
///
/// They authenticate on the session cookie, and the customer is read from the
/// signed-in principal's claim — never from the route. A study id belonging to
/// another customer is therefore not a 403 but a 404: refusing it loudly would
/// confirm that the study exists.
/// </summary>
public static class DownloadEndpoints
{
    public static void MapDownloadEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/download").RequireAuthorization();

        group.MapGet("/studies/{id:int}/evidence.html", async (
            int id, HttpContext ctx, EvidencePack packs,
            IDbContextFactory<GatevioDb> factory,
            ILoggerFactory logs) =>
        {
            var pack = await packs.BuildAsync(id, CustomerId(ctx.User));
            if (pack is null) return Results.NotFound();

            await RecordAsync(factory, pack, logs);

            // Served inline rather than as an attachment: the first thing a
            // customer does with this is read it and print it to PDF, and a file
            // that lands in the downloads folder unopened does neither. The
            // filename is still supplied, so saving it keeps a sensible name.
            ctx.Response.Headers.ContentDisposition =
                $"inline; filename=\"{FileName(pack, "html")}\"";

            return Results.Bytes(
                Encoding.UTF8.GetBytes(packs.Html(pack)),
                "text/html; charset=utf-8");
        });

        group.MapGet("/studies/{id:int}/series.csv", async (
            int id, HttpContext ctx, EvidencePack packs) =>
        {
            var pack = await packs.BuildAsync(id, CustomerId(ctx.User));
            if (pack is null) return Results.NotFound();

            return Results.File(
                Encoding.UTF8.GetBytes(await packs.SeriesCsvAsync(pack)),
                "text/csv; charset=utf-8",
                FileName(pack, "csv"));
        });

        // The recurring deliverable: what this site measured over a period. The
        // dates are query parameters rather than a saved report, because a city
        // asks for the month its council meets about, not the month we chose.
        group.MapGet("/sites/{id:int}/counts.html", async (
            int id, DateTime? from, DateTime? to, HttpContext ctx, CountReport reports) =>
        {
            var (f, t) = Period(from, to);
            var d = await reports.BuildAsync(id, f, t, CustomerId(ctx.User));
            if (d is null) return Results.NotFound();

            ctx.Response.Headers.ContentDisposition =
                $"inline; filename=\"{CountFileName(d, "html")}\"";

            return Results.Bytes(
                Encoding.UTF8.GetBytes(reports.Html(d)), "text/html; charset=utf-8");
        });

        group.MapGet("/sites/{id:int}/counts.csv", async (
            int id, DateTime? from, DateTime? to, HttpContext ctx, CountReport reports) =>
        {
            var (f, t) = Period(from, to);
            var d = await reports.BuildAsync(id, f, t, CustomerId(ctx.User));
            if (d is null) return Results.NotFound();

            return Results.File(
                Encoding.UTF8.GetBytes(reports.Csv(d)),
                "text/csv; charset=utf-8",
                CountFileName(d, "csv"));
        });
    }

    /// <summary>
    /// The reporting period, defaulting to the last complete 30 local days.
    ///
    /// Aligned to local midnight and ending at the start of today, so the period
    /// never includes the day in progress — a partial final day would land in the
    /// daily table looking like a collapse in traffic.
    /// </summary>
    static (DateTime From, DateTime To) Period(DateTime? from, DateTime? to)
    {
        var end = to is DateTime t
            ? SiteClock.ToUtc(SiteClock.ToLocal(t).Date)
            : SiteClock.ToUtc(SiteClock.TodayLocal);

        var start = from is DateTime f
            ? SiteClock.ToUtc(SiteClock.ToLocal(f).Date)
            : end.AddDays(-30);

        return start >= end ? (end.AddDays(-30), end) : (start, end);
    }

    static string CountFileName(CountReportData d, string ext)
    {
        var slug = new string(d.Site.Name
            .Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-')
            .ToArray());

        while (slug.Contains("--")) slug = slug.Replace("--", "-");

        return $"gatevio-counts-{slug.Trim('-')}-"
             + $"{SiteClock.ToLocal(d.FromUtc):yyyyMMdd}-"
             + $"{SiteClock.ToLocal(d.ToUtc).AddDays(-1):yyyyMMdd}.{ext}";
    }

    /// <summary>
    /// The tenant, from the claim and nowhere else — the same rule the pages
    /// follow. Null means Operator, which is the only unscoped principal; an
    /// unparseable claim on anyone else resolves to an id no row can match.
    /// </summary>
    static int? CustomerId(ClaimsPrincipal user)
    {
        if (user.IsInRole(nameof(UserRole.Operator))) return null;
        return int.TryParse(user.FindFirst(Tenant.CustomerIdClaim)?.Value, out var id) ? id : -1;
    }

    /// <summary>
    /// A public body keeps a record of what it published and when. So does this:
    /// a pack that later turns out to have been built on thin evidence can be
    /// traced to the day it was handed out.
    /// </summary>
    static async Task RecordAsync(
        IDbContextFactory<GatevioDb> factory, EvidencePack.Pack pack, ILoggerFactory logs)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            var site = await db.Sites.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == pack.Result.Study.SiteId);
            if (site is null) return;

            db.ReportRuns.Add(new ReportRun
            {
                CustomerId = site.CustomerId,
                SiteId = site.Id,
                Kind = ReportKind.BeforeAfter,
                FromUtc = pack.Result.Windows.BeforeFrom,
                ToUtc = pack.Result.Windows.AfterTo,
                GeneratedUtc = pack.GeneratedUtc,
                Summary = $"Evidence pack · {pack.Result.Study.Title} · "
                        + $"{pack.Warnings.Count} warning(s)"
            });
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // The audit row is worth having, but not worth failing a download
            // the customer asked for.
            logs.CreateLogger("Gatevio.Download")
                .LogWarning(ex, "Could not record evidence pack for study {Id}.",
                    pack.Result.Study.Id);
        }
    }

    static string FileName(EvidencePack.Pack pack, string ext)
    {
        var stem = new string(pack.Result.Study.Title
            .Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
        while (stem.Contains("--")) stem = stem.Replace("--", "-");
        stem = stem.Trim('-');
        if (stem.Length > 60) stem = stem[..60].TrimEnd('-');
        if (stem.Length == 0) stem = "study";

        return $"{stem}-{pack.GeneratedUtc:yyyy-MM-dd}.{ext}";
    }
}
