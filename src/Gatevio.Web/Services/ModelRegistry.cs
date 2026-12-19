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
    bool InBeforeWindow,
    bool InAfterWindow,
    bool BetweenWindows);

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
        await using var db = await dbFactory.CreateDbContextAsync();

        var deployments = await db.ModelDeployments.AsNoTracking()
            .Include(d => d.ModelVersion)
            .Where(d => d.SiteId == study.SiteId)
            .OrderBy(d => d.FromUtc)
            .ToListAsync();

        if (deployments.Count < 2) return [];

        var w = StudyService.Windows(study);

        var changes = new List<ModelChangeInWindow>();
        for (int i = 1; i < deployments.Count; i++)
        {
            var at = deployments[i].FromUtc;
            if (at < w.BeforeFrom || at > w.AfterTo) continue;

            var from = deployments[i - 1].ModelVersion;
            var to = deployments[i].ModelVersion;
            if (from is null || to is null) continue;

            changes.Add(new ModelChangeInWindow(
                from, to, at,
                InBeforeWindow: at > w.BeforeFrom && at < w.BeforeTo,
                InAfterWindow: at > w.AfterFrom && at < w.AfterTo,
                BetweenWindows: at >= w.BeforeTo && at <= w.AfterFrom));
        }

        return changes;
    }

    public static string StandingLabel(LicenceStanding s) => s switch
    {
        LicenceStanding.Cleared => "Cleared for sale",
        LicenceStanding.Conditional => "Conditional",
        LicenceStanding.Blocked => "Cannot ship",
        _ => "Not reviewed"
    };
}
