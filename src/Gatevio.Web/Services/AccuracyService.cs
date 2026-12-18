using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>Accuracy of one road-user class at one site, derived from validation runs.</summary>
public record ClassAccuracy(
    RoadUserClass Cls,
    int Runs,
    long GroundTruthTotal,
    double Bias,        // signed mean relative error; + means we count too many
    double Mape,        // mean absolute relative error
    double StdDev,
    double? Ci95,       // half-width as a fraction; null when there is too little evidence
    bool Sufficient);

public record SiteAccuracy(
    int SiteId,
    string SiteName,
    int Runs,
    DateTime? LastValidatedUtc,
    List<ClassAccuracy> Classes)
{
    public bool IsValidated => Runs > 0;
    public ClassAccuracy? For(RoadUserClass c) => Classes.FirstOrDefault(x => x.Cls == c);
}

public record ValidationRunRow(
    int Id, int SiteId, string SiteName, DateTime FromUtc, DateTime ToUtc,
    GroundTruthMethod Method, string Observer, string Note,
    int Classes, long GroundTruthTotal, double? WorstError);

/// <summary>
/// Turns validation runs into the accuracy figures the product publishes.
///
/// The rule this service exists to enforce: a number is only reported when there
/// is enough evidence behind it. Every competitor's accuracy claim in this market
/// is self-reported with no stated method and no error bars; the product's
/// position is to show the method, the sample size and the band, and to say
/// "not validated" when that is the truth.
/// </summary>
public class AccuracyService(IDbContextFactory<GatevioDb> dbFactory)
{
    /// <summary>
    /// Below this many runs a confidence interval is not reported. Three is already
    /// generous for a standard deviation; it is the floor at which a band stops
    /// being a single observation dressed up as a range.
    /// </summary>
    public const int MinRunsForInterval = 3;

    /// <summary>Classes whose counts carry a published band in the UI.</summary>
    public static readonly RoadUserClass[] Reported =
    [
        RoadUserClass.Car, RoadUserClass.Truck, RoadUserClass.Bus,
        RoadUserClass.Motorcycle, RoadUserClass.Bicycle,
        RoadUserClass.Pedestrian, RoadUserClass.Scooter
    ];

    public async Task<SiteAccuracy> GetSiteAccuracyAsync(int siteId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var site = await db.Sites.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siteId);
        var runs = await db.ValidationRuns.AsNoTracking()
            .Include(r => r.Counts)
            .Where(r => r.SiteId == siteId)
            .ToListAsync();

        return Build(siteId, site?.Name ?? "", runs);
    }

    /// <summary>Accuracy across every site the caller may see. Null customerId means all.</summary>
    public async Task<List<SiteAccuracy>> GetFleetAccuracyAsync(int? customerId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var sites = await db.Sites.AsNoTracking()
            .Where(s => customerId == null || s.CustomerId == customerId)
            .Select(s => new { s.Id, s.Name })
            .OrderBy(s => s.Name)
            .ToListAsync();

        var siteIds = sites.Select(s => s.Id).ToList();
        var runs = await db.ValidationRuns.AsNoTracking()
            .Include(r => r.Counts)
            .Where(r => siteIds.Contains(r.SiteId))
            .ToListAsync();

        return sites
            .Select(s => Build(s.Id, s.Name, runs.Where(r => r.SiteId == s.Id).ToList()))
            .ToList();
    }

    /// <summary>
    /// Per-class accuracy pooled across every site the caller may see.
    ///
    /// Pooling is honest here only because the band is reported with its sample
    /// size beside it: a class validated at one site is not presented as a
    /// property of the whole estate without the reader being able to see that.
    /// </summary>
    public async Task<List<ClassAccuracy>> GetFleetClassAccuracyAsync(int? customerId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var runs = await db.ValidationRuns.AsNoTracking()
            .Include(r => r.Counts).Include(r => r.Site)
            .Where(r => customerId == null || r.Site!.CustomerId == customerId)
            .ToListAsync();

        return Build(0, "", runs).Classes;
    }

    public async Task<List<ValidationRunRow>> GetRunsAsync(int? customerId = null, int? siteId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var q = db.ValidationRuns.AsNoTracking().Include(r => r.Counts).Include(r => r.Site).AsQueryable();
        if (siteId is not null) q = q.Where(r => r.SiteId == siteId);
        if (customerId is not null) q = q.Where(r => r.Site!.CustomerId == customerId);

        var runs = await q.OrderByDescending(r => r.FromUtc).ToListAsync();

        return runs.Select(r =>
        {
            var scored = r.Counts.Where(c => c.GroundTruth > 0).ToList();
            double? worst = scored.Count == 0
                ? null
                : scored.Max(c => Math.Abs(c.RelativeError!.Value));
            return new ValidationRunRow(
                r.Id, r.SiteId, r.Site?.Name ?? "", r.FromUtc, r.ToUtc, r.Method,
                r.Observer, r.Note, scored.Count, scored.Sum(c => (long)c.GroundTruth), worst);
        }).ToList();
    }

    static SiteAccuracy Build(int siteId, string siteName, List<ValidationRun> runs)
    {
        var classes = new List<ClassAccuracy>();

        foreach (var cls in Reported)
        {
            // A class the observer never saw says nothing about accuracy. Scoring a
            // 0-vs-0 window as a perfect match would quietly inflate every figure
            // on this page, so those rows are dropped rather than counted.
            var errors = runs
                .SelectMany(r => r.Counts)
                .Where(c => c.Class == cls && c.GroundTruth > 0)
                .ToList();

            if (errors.Count == 0) continue;

            var e = errors.Select(x => x.RelativeError!.Value).ToList();
            var bias = e.Average();
            var mape = e.Average(Math.Abs);

            // Sample standard deviation; with one observation there is no spread to
            // measure, so it is zero and the interval stays null.
            var sd = e.Count > 1
                ? Math.Sqrt(e.Sum(x => (x - bias) * (x - bias)) / (e.Count - 1))
                : 0;

            var sufficient = e.Count >= MinRunsForInterval;
            double? ci = sufficient ? 1.96 * sd : null;

            classes.Add(new ClassAccuracy(
                cls, e.Count, errors.Sum(x => (long)x.GroundTruth),
                bias, mape, sd, ci, sufficient));
        }

        return new SiteAccuracy(
            siteId, siteName, runs.Count,
            runs.Count == 0 ? null : runs.Max(r => r.ToUtc),
            classes);
    }

    /// <summary>
    /// The band to print beside a reported volume, as a fraction of it, or null
    /// when this site and class have not been validated enough to carry one.
    /// Callers must render the null case as "not validated", never as "±0".
    /// </summary>
    public static double? Band(SiteAccuracy acc, RoadUserClass cls) =>
        acc.For(cls)?.Ci95;

    /// <summary>
    /// Share of a total's volume that must sit in classes carrying a band before
    /// the total gets one. Below this the figure would be mostly unvalidated
    /// traffic wearing a band earned by the rest.
    /// </summary>
    public const double MinCoverage = 0.80;

    /// <summary>
    /// The band for a mixed-class total, as a fraction of it: each class's band
    /// weighted by its share of the volume.
    ///
    /// Weighting rather than adding in quadrature is deliberate. Errors at one
    /// site share their conditions — weather, light, occlusion — so treating the
    /// classes as independent would shrink the band on an assumption the data
    /// does not support. The weighted mean makes no such claim.
    ///
    /// Null when the site is unvalidated, or when the classes that do carry a
    /// band cover less than <see cref="MinCoverage"/> of the volume.
    /// </summary>
    public static double? WeightedBand(SiteAccuracy acc, IEnumerable<(RoadUserClass Cls, long Count)> mix)
    {
        var rows = mix.Where(m => m.Count > 0).ToList();
        var total = rows.Sum(m => m.Count);
        if (total == 0) return null;

        double covered = 0, weighted = 0;
        foreach (var (cls, count) in rows)
        {
            if (acc.For(cls)?.Ci95 is not double band) continue;
            covered += count;
            weighted += band * count;
        }

        if (covered / total < MinCoverage) return null;
        return weighted / covered;
    }
}
