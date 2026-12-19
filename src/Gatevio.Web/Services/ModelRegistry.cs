using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>One site, the version running there now, and whether that version has been validated there.</summary>
public record SiteModel(
    Site Site,
    ModelVersion? Current,
    DateTime? Since,
    int ValidationRunsOnCurrent,
    DateTime? LastValidatedOnCurrent)
{
    /// <summary>
    /// A site whose running version has never been validated here has no accuracy
    /// figure, however many runs were done on earlier versions. Saying otherwise
    /// is quoting an instrument that is no longer in the room.
    /// </summary>
    public bool AccuracyStale => Current is not null && ValidationRunsOnCurrent == 0;
}

/// <summary>A model change that falls inside a study's measurement windows.</summary>
public record ModelChangeInWindow(
    ModelVersion From,
    ModelVersion To,
    DateTime AtUtc,
    bool InBeforeWindow = false,
    bool InAfterWindow = false,
    bool BetweenWindows = false);

public record ModelRegistryView(
    List<ModelVersion> Versions,
    List<SiteModel> Sites)
{
    public int Live => Versions.Count(v => !v.IsRetired);
    public int NotCleared => Versions.Count(v => v.Standing is LicenceStanding.Blocked
                                                               or LicenceStanding.Unreviewed);
    public int Conditional => Versions.Count(v => v.Standing is LicenceStanding.Conditional);
    public int StaleAccuracy => Sites.Count(s => s.AccuracyStale);
}

/// <summary>
/// Which model produced the numbers, and what it may legally be used for.
///
/// The safety and accuracy pages both make a claim that only holds if this
/// exists: that a rate published with its threshold can be compared with its own
/// a year later. It cannot, if the detector silently changed in between. A
/// measurement is only as stable as the instrument that took it, and a vision
/// model is an instrument that gets replaced every few months.
///
/// The licence half is procurement rather than method, and just as load-bearing.
/// The common off-the-shelf detectors ship under AGPL-3.0, whose network-use
/// clause reaches a hosted service, so what the weights descend from decides
/// whether this can be sold at all.
/// </summary>
public class ModelRegistry(IDbContextFactory<GatevioDb> dbFactory)
{
    public async Task<ModelRegistryView> GetAsync(int? customerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var versions = await db.ModelVersions.AsNoTracking()
            .OrderByDescending(v => v.ReleasedUtc)
            .ToListAsync();

        var sites = await db.Sites.AsNoTracking()
            .Where(s => customerId == null || s.CustomerId == customerId)
            .OrderBy(s => s.Name)
            .ToListAsync();

        var siteIds = sites.Select(s => s.Id).ToList();

        var deployments = await db.ModelDeployments.AsNoTracking()
            .Include(d => d.ModelVersion)
            .Where(d => siteIds.Contains(d.SiteId))
            .ToListAsync();

        var runs = await db.ValidationRuns.AsNoTracking()
            .Where(r => siteIds.Contains(r.SiteId) && r.ModelVersionId != null)
            .Select(r => new { r.SiteId, r.ModelVersionId, r.ToUtc })
            .ToListAsync();

        var models = sites.Select(s =>
        {
            var current = deployments
                .Where(d => d.SiteId == s.Id && d.IsCurrent)
                .OrderByDescending(d => d.FromUtc)
                .FirstOrDefault();

            var onCurrent = current is null
                ? []
                : runs.Where(r => r.SiteId == s.Id && r.ModelVersionId == current.ModelVersionId).ToList();

            return new SiteModel(
                s,
                current?.ModelVersion,
                current?.FromUtc,
                onCurrent.Count,
                onCurrent.Count == 0 ? null : onCurrent.Max(r => r.ToUtc));
        }).ToList();

        return new ModelRegistryView(versions, models);
    }

    /// <summary>
    /// Model changes at a site that land inside, or between, a study's two
    /// measurement windows.
    ///
    /// This is the check that matters most. A before/after study compares two
    /// windows of measurement and attributes the difference to what was built on
    /// the street. If the detector was replaced between them, part of the
    /// difference is the new detector, and no amount of statistical care in the
    /// comparison recovers which part. The study is then measuring the model.
    ///
    /// A change strictly inside one window is worse still: that window's own
    /// numbers are a blend of two instruments.
    /// </summary>
    public async Task<List<ModelChangeInWindow>> ChangesAcrossStudyAsync(Study study)
    {
        var w = StudyService.Windows(study);
        var changes = await ChangesInWindowAsync(study.SiteId, w.BeforeFrom, w.AfterTo);

        return changes.Select(c => c with
        {
            InBeforeWindow = c.AtUtc > w.BeforeFrom && c.AtUtc < w.BeforeTo,
            InAfterWindow = c.AtUtc > w.AfterFrom && c.AtUtc < w.AfterTo,
            BetweenWindows = c.AtUtc >= w.BeforeTo && c.AtUtc <= w.AfterFrom
        }).ToList();
    }

    /// <summary>
    /// Model changes at a site between two instants.
    ///
    /// A study is one shape of window; a customer pulling a date range through
    /// the API is another, and the question is identical in both. Any figure
    /// computed across a change here is partly a figure about the change.
    /// </summary>
    public async Task<List<ModelChangeInWindow>> ChangesInWindowAsync(
        int siteId, DateTime fromUtc, DateTime toUtc)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var deployments = await db.ModelDeployments.AsNoTracking()
            .Include(d => d.ModelVersion)
            .Where(d => d.SiteId == siteId)
            .OrderBy(d => d.FromUtc)
            .ToListAsync();

        if (deployments.Count < 2) return [];

        var changes = new List<ModelChangeInWindow>();
        for (int i = 1; i < deployments.Count; i++)
        {
            var at = deployments[i].FromUtc;
            if (at < fromUtc || at > toUtc) continue;

            var from = deployments[i - 1].ModelVersion;
            var to = deployments[i].ModelVersion;
            if (from is null || to is null) continue;

            changes.Add(new ModelChangeInWindow(from, to, at, false, false, false));
        }

        return changes;
    }

    /// <summary>The version running at a site now, and whether it has been validated there.</summary>
    public async Task<SiteModel?> ForSiteAsync(int siteId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId);
        if (site is null) return null;

        var current = await db.ModelDeployments.AsNoTracking()
            .Include(d => d.ModelVersion)
            .Where(d => d.SiteId == siteId && d.ToUtc == null)
            .OrderByDescending(d => d.FromUtc)
            .FirstOrDefaultAsync();

        var onCurrent = current is null
            ? new List<DateTime>()
            : await db.ValidationRuns.AsNoTracking()
                .Where(r => r.SiteId == siteId && r.ModelVersionId == current.ModelVersionId)
                .Select(r => r.ToUtc)
                .ToListAsync();

        return new SiteModel(site, current?.ModelVersion, current?.FromUtc,
            onCurrent.Count, onCurrent.Count == 0 ? null : onCurrent.Max());
    }

    public static string StandingLabel(LicenceStanding s) => s switch
    {
        LicenceStanding.Cleared => "Cleared for sale",
        LicenceStanding.Conditional => "Conditional",
        LicenceStanding.Blocked => "Cannot ship",
        _ => "Not reviewed"
    };
}
