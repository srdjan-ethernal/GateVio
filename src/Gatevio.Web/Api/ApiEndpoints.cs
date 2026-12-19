using Gatevio.Web.Data;
using Gatevio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Api;

/// <summary>
/// The Gatevio delivery API. For most customers this — not the dashboard — is
/// the product: counts flow straight into their own planning tools, ATSPM
/// feeds, open-data portals or programmatic ad stacks.
///
/// Auth is a per-customer X-Api-Key. Every response is scoped to the sites that
/// key's customer owns, so one key can never read another customer's estate.
/// </summary>
public static class ApiEndpoints
{
    public static void MapGatevioApi(this WebApplication app)
    {
        var v1 = app.MapGroup("/v1").WithTags("Gatevio v1");

        v1.MapGet("/sites", async (HttpContext ctx, IDbContextFactory<GatevioDb> f) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();

            await using var db = await f.CreateDbContextAsync();
            var sites = await db.Sites
                .Where(s => s.CustomerId == customer.Id && s.IsActive)
                .Select(s => new
                {
                    s.Id, s.Name, kind = s.Kind.ToString(), s.City,
                    s.Latitude, s.Longitude, s.Capacity,
                    speedLimitKph = s.SpeedLimitKph,
                    sensors = s.Sensors.Count
                })
                .ToListAsync();
            return Results.Ok(sites);
        });

        v1.MapGet("/sites/{id:int}/counts", async (
            int id, DateTime? from, DateTime? to, string? granularity,
            HttpContext ctx, IDbContextFactory<GatevioDb> f, AnalyticsService analytics,
            Provenance provenance) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            var (fromUtc, toUtc) = Window(from, to, 30);
            var prov = await provenance.ForAsync(id, fromUtc, toUtc);

            if (string.Equals(granularity, "bucket", StringComparison.OrdinalIgnoreCase))
            {
                await using var db = await f.CreateDbContextAsync();
                var buckets = await db.CountBuckets
                    .Where(c => c.SiteId == id && c.BucketStartUtc >= fromUtc && c.BucketStartUtc < toUtc)
                    .OrderBy(c => c.BucketStartUtc)
                    .Select(c => new
                    {
                        bucketStartUtc = c.BucketStartUtc,
                        @class = c.Class.ToString(),
                        approach = c.Approach.ToString(),
                        count = c.Count,
                        avgSpeedKph = c.AvgSpeedKph
                    })
                    .Take(20_000)
                    .ToListAsync();
                return Results.Ok(new
                {
                    siteId = id, granularity = "15min", from = fromUtc, to = toUtc,
                    provenance = prov, buckets
                });
            }

            var daily = await analytics.GetDailyVolumeAsync(id, fromUtc, toUtc);
            return Results.Ok(new
            {
                siteId = id, granularity = "day", from = fromUtc, to = toUtc,
                provenance = prov,
                days = daily.Select(d => new { day = d.Day.ToString("yyyy-MM-dd"), total = d.Total })
            });
        });

        v1.MapGet("/sites/{id:int}/classes", async (
            int id, DateTime? from, DateTime? to,
            HttpContext ctx, IDbContextFactory<GatevioDb> f, AnalyticsService analytics,
            Provenance provenance) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            var (fromUtc, toUtc) = Window(from, to, 30);
            var mix = await analytics.GetClassMixAsync(id, fromUtc, toUtc);
            long total = mix.Sum(m => m.Count);
            return Results.Ok(new
            {
                siteId = id, from = fromUtc, to = toUtc, total,
                provenance = await provenance.ForAsync(id, fromUtc, toUtc),
                classes = mix.Select(m => new
                {
                    @class = m.Cls.ToString(),
                    count = m.Count,
                    share = total > 0 ? Math.Round((double)m.Count / total, 4) : 0
                })
            });
        });

        // AADT, or a refusal with a date on it. An integration that expects a
        // number here gets `aadt: null` and a standing it can branch on, rather
        // than a short-count mean that would be published as an annual figure.
        v1.MapGet("/sites/{id:int}/aadt", async (
            int id, HttpContext ctx, IDbContextFactory<GatevioDb> f, AnnualAverage annual) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            await using var db = await f.CreateDbContextAsync();
            var site = await db.Sites.AsNoTracking().FirstAsync(s => s.Id == id);
            var a = await annual.ForSiteAsync(site);

            return Results.Ok(new
            {
                siteId = id,
                aadt = a.Aadt,
                standing = a.Standing.ToString(),
                publishable = a.Standing == AadtStanding.Publishable,
                measurementBandPct = a.MeasurementBandPct,
                daysOfRecord = a.DaysOfRecord,
                daysUsable = a.DaysUsable,
                firstDay = a.FirstDay?.ToString("yyyy-MM-dd"),
                lastDay = a.LastDay?.ToString("yyyy-MM-dd"),
                monthsValid = a.MonthsValid,
                monthsAssessable = a.MonthsAssessable,
                minValidDaysPerMonth = AnnualAverage.MinValidDaysPerMonth,
                annualWindowFrom = a.AnnualFrom?.ToString("yyyy-MM-dd"),
                annualWindowTo = a.AnnualTo?.ToString("yyyy-MM-dd"),
                annualWindowDays = a.AnnualDays,
                earliestPublishable = a.EarliestPublishable?.ToString("yyyy-MM-dd"),
                monthsSinceCommissioned = a.MonthsSinceCommissioned,
                recordContradictsCommissioning = a.RecordContradictsCommissioning,
                interimDailyMean = a.InterimMean,
                method = a.Standing == AadtStanding.Publishable
                    ? "Mean of measured daily totals over the most recent 365 days of the "
                    + "record (annualWindowFrom..annualWindowTo). A census of that year rather "
                    + "than a sample of it, so no sampling error is quoted; measurementBandPct "
                    + "is the detector's validated 95% band, volume-weighted across classes. "
                    + "Days beyond 365 are excluded so no month is counted twice."
                    : "No AADT is published. Factoring a short count needs day-of-week and "
                    + "monthly factors from a continuous station with a year of its own, and "
                    + "no site here has one yet. interimDailyMean is the mean of the days "
                    + "measured so far and is NOT an annual average."
            });
        });

        // The full accuracy record, for a customer who wants the per-class detail
        // and the runs behind it. The summary rides on every measurement response
        // as `provenance` — that is where it does its work, because a caveat in a
        // second call nobody makes is a caveat that does not exist.
        v1.MapGet("/sites/{id:int}/accuracy", async (
            int id, HttpContext ctx, IDbContextFactory<GatevioDb> f, AccuracyService accuracy) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            var acc = await accuracy.GetSiteAccuracyAsync(id);
            var runs = await accuracy.GetRunsAsync(customer.Id, id);

            return Results.Ok(new
            {
                siteId = id,
                validated = acc.IsValidated,
                validationRuns = acc.Runs,
                lastValidatedUtc = acc.LastValidatedUtc,
                minRunsForInterval = AccuracyService.MinRunsForInterval,
                method = "Independent count over the same window, compared class by class. "
                       + "The band is 1.96 standard deviations of the per-run relative error. "
                       + "A class with fewer runs than minRunsForInterval reports a null band "
                       + "rather than an estimated one.",
                classes = acc.Classes.Select(c => new
                {
                    @class = c.Cls.ToString(),
                    runs = c.Runs,
                    groundTruthTotal = c.GroundTruthTotal,
                    bias = Math.Round(c.Bias, 4),
                    meanAbsoluteError = Math.Round(c.Mape, 4),
                    band95 = c.Ci95 is double b ? Math.Round(b, 4) : (double?)null
                }),
                runs = runs.Select(r => new
                {
                    from = r.FromUtc, to = r.ToUtc,
                    method = r.Method.ToString(),
                    observer = r.Observer,
                    classesScored = r.Classes,
                    groundTruthTotal = r.GroundTruthTotal
                })
            });
        });

        v1.MapGet("/sites/{id:int}/safety", async (
            int id, DateTime? from, DateTime? to,
            HttpContext ctx, IDbContextFactory<GatevioDb> f, AnalyticsService analytics,
            Provenance provenance) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            var (fromUtc, toUtc) = Window(from, to, 30);
            var events = await analytics.GetSafetyEventsAsync(id, fromUtc, toUtc, 1000);
            return Results.Ok(new
            {
                siteId = id, from = fromUtc, to = toUtc, count = events.Count,
                note = "Surrogate safety observations. No road user is identified and no enforcement action derives from this data.",
                definition = new
                {
                    conflictPetSeconds = SafetyMethod.ConflictPetSeconds,
                    severityBands = SafetyMethod.SeverityBands
                        .Select(b => new { grade = b.Grade, maxPetSeconds = b.MaxPet, label = b.Label }),
                    minEventsToRank = SafetyMethod.MinEventsToRank,
                    caution = "A conflict is not a crash. The relationship has not been "
                            + "calibrated for this road, so treat these as a leading indicator "
                            + "and never as a casualty forecast. A count below "
                            + $"{SafetyMethod.MinEventsToRank} carries an interval too wide to "
                            + "rank against anything."
                },
                provenance = await provenance.ForAsync(id, fromUtc, toUtc),
                events = events.Select(e => new
                {
                    occurredUtc = e.OccurredUtc,
                    kind = e.Kind.ToString(),
                    parties = new[] { e.PartyA.ToString(), e.PartyB.ToString() },
                    petSeconds = e.Pet, ttcSeconds = e.Ttc,
                    severity = e.Severity, atNight = e.AtNight, wetSurface = e.Wet
                })
            });
        });

        v1.MapGet("/sites/{id:int}/occupancy", async (
            int id, DateTime? from, DateTime? to,
            HttpContext ctx, IDbContextFactory<GatevioDb> f, AnalyticsService analytics) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            var (fromUtc, toUtc) = Window(from, to, 7);
            var points = await analytics.GetOccupancyAsync(id, fromUtc, toUtc);
            var stats = await analytics.GetParkingStatsAsync(id, fromUtc, toUtc);
            return Results.Ok(new
            {
                siteId = id, from = fromUtc, to = toUtc,
                stats = new
                {
                    sessions = stats.Sessions, avgDwellHours = stats.AvgDwellHours,
                    tenantShare = stats.TenantShare, turnoverPerStallPerDay = stats.TurnoverPerStall,
                    peakOccupied = stats.PeakOccupied, capacity = stats.Capacity
                },
                samples = points.Select(p => new { localTime = p.LocalTime, p.Occupied, p.Capacity })
            });
        });

        v1.MapGet("/sites/{id:int}/audience", async (
            int id, DateTime? from, DateTime? to,
            HttpContext ctx, IDbContextFactory<GatevioDb> f, AnalyticsService analytics) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            var (fromUtc, toUtc) = Window(from, to, 30);
            var days = await analytics.GetImpressionDaysAsync(id, fromUtc, toUtc);
            return Results.Ok(new
            {
                siteId = id, from = fromUtc, to = toUtc,
                methodology = "Measured passages x occupancy factor (1.9 car, 7.0 bus, 1.0 pedestrian). Counted, not modelled.",
                totalImpressions = days.Sum(d => d.Impressions),
                days = days.Select(d => new { day = d.Day.ToString("yyyy-MM-dd"), d.Impressions, d.Passages })
            });
        });

        v1.MapGet("/sites/{id:int}/turning-movements", async (
            int id, DateTime? from, DateTime? to,
            HttpContext ctx, IDbContextFactory<GatevioDb> f, AnalyticsService analytics) =>
        {
            var customer = await Authenticate(ctx, f);
            if (customer is null) return Unauthorised();
            if (!await OwnsSite(f, customer.Id, id)) return Results.NotFound(new { error = "site_not_found" });

            var (fromUtc, toUtc) = Window(from, to, 14);
            var rows = await analytics.GetTurningMovementsAsync(id, fromUtc, toUtc);
            var peakHour = await analytics.GetPeakHourAsync(id, fromUtc, toUtc);
            return Results.Ok(new
            {
                siteId = id, from = fromUtc, to = toUtc, peakHourLocal = $"{peakHour:00}:00",
                movements = rows.Select(r => new
                {
                    approach = r.Approach.ToString(), movement = r.Movement.ToString(), count = r.Count
                })
            });
        });

        v1.MapGet("/health", () => Results.Ok(new
        {
            service = "gatevio",
            status = "ok",
            utc = DateTime.UtcNow
        }));

        app.MapGet("/v1", () => Results.Ok(new
        {
            service = "Gatevio delivery API",
            version = "1.0",
            auth = "Send your key as the X-Api-Key header.",
            privacy = "Gatevio stores no licence plates and no personal data. Counts are anonymous and classified at the edge.",
            endpoints = new[]
            {
                "GET /v1/sites",
                "GET /v1/sites/{id}/counts?from=&to=&granularity=day|bucket",
                "GET /v1/sites/{id}/classes?from=&to=",
                "GET /v1/sites/{id}/accuracy",
                "GET /v1/sites/{id}/safety?from=&to=",
                "GET /v1/sites/{id}/turning-movements?from=&to=",
                "GET /v1/sites/{id}/occupancy?from=&to=",
                "GET /v1/sites/{id}/audience?from=&to=",
                "GET /v1/health"
            }
        }));
    }

    // --- helpers ------------------------------------------------------------

    static IResult Unauthorised() => Results.Json(
        new { error = "unauthorised", message = "Provide a valid X-Api-Key header." }, statusCode: 401);

    /// <summary>
    /// Resolves a caller's from/to into a UTC window.
    ///
    /// Everything in this platform buckets in SITE local time, so a caller's date
    /// means a local calendar day — not UTC midnight, and emphatically not the
    /// server's own timezone, which would silently clip a few hours off each end
    /// of the window and return partial days at both edges.
    ///
    /// A value carrying an explicit UTC offset is honoured as given. A bare date
    /// is taken as a local day, and `to` then covers that whole day.
    /// </summary>
    static (DateTime From, DateTime To) Window(DateTime? from, DateTime? to, int defaultDays)
    {
        var toUtc = to is DateTime t ? Resolve(t, endOfLocalDay: true) : DateTime.UtcNow;
        var fromUtc = from is DateTime ff ? Resolve(ff, endOfLocalDay: false) : toUtc.AddDays(-defaultDays);

        if (fromUtc > toUtc) (fromUtc, toUtc) = (toUtc, fromUtc);
        // Keep a single request from pulling an unbounded window.
        if ((toUtc - fromUtc).TotalDays > 400) fromUtc = toUtc.AddDays(-400);
        return (fromUtc, toUtc);

        static DateTime Resolve(DateTime v, bool endOfLocalDay)
        {
            if (v.Kind == DateTimeKind.Utc) return v;
            // No time component -> a calendar date in site local time.
            if (v.TimeOfDay == TimeSpan.Zero)
                return SiteClock.ToUtc(endOfLocalDay ? v.Date.AddDays(1) : v.Date);
            return SiteClock.ToUtc(v);
        }
    }

    static async Task<Customer?> Authenticate(HttpContext ctx, IDbContextFactory<GatevioDb> f)
    {
        if (!ctx.Request.Headers.TryGetValue("X-Api-Key", out var provided)) return null;
        var key = provided.ToString();
        if (string.IsNullOrWhiteSpace(key)) return null;

        await using var db = await f.CreateDbContextAsync();
        var apiKey = await db.ApiKeys.Include(k => k.Customer)
            .FirstOrDefaultAsync(k => k.Key == key && k.IsActive);
        if (apiKey is null) return null;

        apiKey.LastUsedUtc = DateTime.UtcNow;
        apiKey.CallCount++;
        await db.SaveChangesAsync();

        return apiKey.Customer;
    }

    static async Task<bool> OwnsSite(IDbContextFactory<GatevioDb> f, int customerId, int siteId)
    {
        await using var db = await f.CreateDbContextAsync();
        return await db.Sites.AnyAsync(s => s.Id == siteId && s.CustomerId == customerId);
    }
}
