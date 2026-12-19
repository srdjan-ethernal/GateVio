using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Data;

/// <summary>
/// Builds the demo estate and backfills measurement history.
///
/// Reference data goes through EF; the measurement tables are written with
/// prepared ADO statements inside a single transaction, because the backfill is
/// a few hundred thousand rows and EF change-tracking would make it crawl.
/// </summary>
public static class DataSeeder
{
    public const int HistoryDays = 42;       // six full weeks

    /// <summary>
    /// One site carries more than a year, so the annual-average path is exercised
    /// rather than merely written.
    ///
    /// Everything else gets six weeks, which is enough for the studies, the change
    /// watch and the safety intervals, and keeps the seed quick. But AADT is the
    /// one figure here that a customer submits to an agency, and a branch that
    /// produces a submittable number has to be run before it ships — a page that
    /// could only ever say "not yet" would leave the publishing path untested.
    ///
    /// An MPO is the right site for it: a permanent count station is exactly what
    /// a metropolitan planning organisation runs, and AADT is exactly what it is
    /// asked for.
    /// </summary>
    public const string LongHistorySite = "Pike St & 4th Ave";
    public const int LongHistoryDays = 400;
    public const int TurningDays = 14;       // turning counts are costlier, keep a shorter window
    public const int ParkingSessionDays = 14;

    public static async Task SeedAsync(GatevioDb db, ILogger logger)
    {
        await MigrateAsync(db, logger);
        if (await db.Customers.AnyAsync())
        {
            logger.LogInformation("Gatevio: database already seeded.");
            return;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        logger.LogInformation("Gatevio: seeding demo estate…");

        var (sites, sensors) = await SeedReferenceDataAsync(db);
        var rows = await BackfillMeasurementsAsync(db, sites, sensors, logger);
        var runs = await SeedValidationAsync(db, sites, logger);
        var studies = await SeedStudiesAsync(db, sites, DateTime.UtcNow, logger);
        var cameras = await SeedCamerasAsync(db, sites, DateTime.UtcNow, logger);
        var pilots = await SeedPilotsAsync(db, sites, DateTime.UtcNow, logger);
        var models = await SeedModelsAsync(db, sites, DateTime.UtcNow, logger);
        var outages = await SeedOutagesAsync(db, sites, DateTime.UtcNow, logger);

        sw.Stop();
        logger.LogInformation(
            "Gatevio: seeded {Sites} sites, {Rows:N0} measurement rows, {Runs} validation runs, "
          + "{Studies} studies, {Cameras} camera sources, {Pilots} pilots, {Models} model "
          + "versions, {Outages} outages in {Sec:N1}s.",
            sites.Count, rows, runs, studies, cameras, pilots, models, outages,
            sw.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// An intervention the simulator applies to a street, together with the study
    /// that evaluates it.
    ///
    /// One definition serves both, so the effect written into the measurements and
    /// the study that goes looking for it cannot drift apart. The modifiers are the
    /// simulator's private truth; the study has to recover them from the data like
    /// any other analysis, and the control site is what makes that recovery honest.
    /// </summary>
    record InterventionSpec(
        string SiteName, string Title, string Intervention, int DaysAgo,
        string? ControlSiteName, string ControlRationale,
        double CarMod, double BikeMod, double PedMod, double SpeedMod, double ConflictMod);

    static readonly InterventionSpec[] Interventions =
    [
        new("Main St & 3rd Ave",
            "Protected bike lane and leading pedestrian interval",
            "A kerb-protected bike lane in both directions, and a 7-second head start "
          + "for people walking before the parallel green.",
            DaysAgo: 18,
            ControlSiteName: "Chestnut St & 2nd Ave",
            ControlRationale: "Same city, same junction type and the same 48 km/h limit, two "
          + "blocks away and untreated. It lived through the same weather, the same school "
          + "term and the same city-wide demand, so what it did over these weeks is the best "
          + "available estimate of what Main St would have done without the work.",
            CarMod: 0.88, BikeMod: 1.72, PedMod: 1.21, SpeedMod: 0.91, ConflictMod: 0.63),

        new("Oak St Corridor",
            "Four-to-three lane road diet",
            "Four general traffic lanes reduced to one each way plus a centre turn lane.",
            DaysAgo: 21,
            // Deliberately uncontrolled: Riverton has no untreated corridor, and
            // borrowing an intersection — or another customer's site — would be worse
            // than admitting the gap. The study reports this rather than hiding it.
            ControlSiteName: null,
            ControlRationale: "",
            CarMod: 0.93, BikeMod: 1.35, PedMod: 1.10, SpeedMod: 0.84, ConflictMod: 0.71)
    ];

    static readonly Dictionary<string, InterventionSpec> InterventionBySite =
        Interventions.ToDictionary(x => x.SiteName);

    /// <summary>
    /// A gap in the record, expressed in hours before "now" so it stays put
    /// relative to the studies and the change watch.
    ///
    /// A demo with perfect uptime is the one claim this product cannot afford,
    /// for the same reason a demo where every camera works would be: the whole
    /// argument is that it tells you when it does not know, and a seed with
    /// nothing to find lets that go untested.
    /// </summary>
    record OutageSpec(string SiteName, double FromHoursAgo, double? ToHoursAgo,
                      OutageCause Cause, string Note);

    static readonly OutageSpec[] Outages =
    [
        // Three whole days gone from inside the after-window of Main St's study.
        // This is the case that matters: without it the study compares fourteen
        // days to eleven and says fourteen, and the missing volume reads as
        // traffic that went away.
        new("Main St & 3rd Ave", 11 * 24, 8 * 24, OutageCause.CameraFault,
            "Sensor unresponsive after a firmware rollback; replaced on site."),

        // Main St's study uses Chestnut as its untreated control, and the control
        // lost time inside its own before-window. A difference-in-differences is
        // only as sound as the weaker of the two series.
        new("Chestnut St & 2nd Ave", 30 * 24 + 6, 30 * 24, OutageCause.PowerLoss,
            "Feeder outage affecting the cabinet; six hours."),

        // Still down. The fleet view should say so rather than quietly reporting
        // a smaller number for this week.
        new("Riverside Greenway Trail", 2 * 24 + 7, null, OutageCause.NetworkLoss,
            "Backhaul link down; carrier ticket open."),

        // Forty minutes. Deliberately below the threshold, so the day stays in
        // the series — a check that flags every blink is one nobody can act on.
        new("Pike St & 4th Ave", 31, 30.33, OutageCause.Obstruction,
            "Lens fouled by irrigation spray; cleared by the grounds team.")
    ];

    /// <summary>
    /// The intervention modifiers in force at a site for live buckets.
    ///
    /// Every seeded intervention is dated in the past, so anything the live feed
    /// writes is by definition after it — there is no date to test. A site with
    /// no intervention gets ones, which change nothing.
    /// </summary>
    public static (double Car, double Bike, double Ped, double Speed) LiveInterventionMods(string siteName) =>
        InterventionBySite.TryGetValue(siteName, out var s)
            ? (s.CarMod, s.BikeMod, s.PedMod, s.SpeedMod)
            : (1.0, 1.0, 1.0, 1.0);

    /// <summary>
    /// Registers the cameras the customers already own.
    ///
    /// The spread is the point. A real municipal estate is not a fleet of
    /// instruments, it is twenty years of procurement: a few recent fixed
    /// cameras that are genuinely good, a layer of 1080p domes bought to watch
    /// rather than to count, PTZ units an operator swings around all day, and
    /// analogue survivors behind an encoder. A demo in which every camera works
    /// would be the one claim this product cannot afford to make.
    /// </summary>
    static async Task<int> SeedCamerasAsync(GatevioDb db, List<Site> sites, DateTime now, ILogger logger)
    {
        var byName = sites.ToDictionary(s => s.Name);
        int? SiteId(string name) => byName.TryGetValue(name, out var s) ? s.Id : null;

        var customers = await db.Customers.ToDictionaryAsync(c => c.Name);
        int Cust(string name) => customers[name].Id;

        var riverton = Cust("City of Riverton");
        var marion = Cust("Marion County Public Works");
        var puget = Cust("Puget Metro MPO");

        var cams = new List<CameraSource>
        {
            // --- Riverton: the good ones, already feeding sites ---------------
            new() { CustomerId = riverton, SiteId = SiteId("Main St & 3rd Ave"),
                    Label = "RVT-TC-004", Location = "Main St & 3rd Ave, mast arm NE",
                    Operator = "Riverton Traffic Operations",
                    WidthPx = 3840, HeightPx = 2160, Fps = 25, Codec = "H.265",
                    SceneWidthM = 32, View = CameraView.Overhead, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Processing,
                    Note = "Replaced 2025 under the signals renewal programme.",
                    RegisteredUtc = now.AddMonths(-6) },

            new() { CustomerId = riverton, SiteId = SiteId("Oak St Corridor"),
                    Label = "RVT-TC-011", Location = "Oak St at 5th, pole-mounted",
                    Operator = "Riverton Traffic Operations",
                    WidthPx = 1920, HeightPx = 1080, Fps = 25, Codec = "H.264",
                    SceneWidthM = 28, View = CameraView.Oblique, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Processing,
                    Note = "", RegisteredUtc = now.AddMonths(-6) },

            new() { CustomerId = riverton, SiteId = SiteId("Chestnut St & 2nd Ave"),
                    Label = "RVT-TC-012", Location = "Chestnut St & 2nd Ave, mast arm W",
                    Operator = "Riverton Traffic Operations",
                    WidthPx = 1920, HeightPx = 1080, Fps = 25, Codec = "H.264",
                    SceneWidthM = 30, View = CameraView.Oblique, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Processing,
                    Note = "Control site for the Main St study.", RegisteredUtc = now.AddMonths(-6) },

            // --- Riverton: usable, with real limits ---------------------------
            new() { CustomerId = riverton,
                    Label = "RVT-CCTV-221", Location = "Riverside Dr corridor overview",
                    Operator = "Riverton Public Safety",
                    WidthPx = 1920, HeightPx = 1080, Fps = 25, Codec = "H.264",
                    SceneWidthM = 110, View = CameraView.Oblique, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Approved,
                    Note = "Wide corridor overview — covers a lot of road with the same pixels.",
                    RegisteredUtc = now.AddMonths(-2) },

            new() { CustomerId = riverton,
                    Label = "RVT-CCTV-104", Location = "Market Square, north side",
                    Operator = "Riverton Public Safety",
                    WidthPx = 1920, HeightPx = 1080, Fps = 30, Codec = "H.264",
                    SceneWidthM = 14, View = CameraView.StreetLevel, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Approved,
                    Note = "Square-level camera. Plenty of pixels, wrong angle.",
                    RegisteredUtc = now.AddMonths(-2) },

            new() { CustomerId = riverton,
                    Label = "RVT-CCTV-087", Location = "Mill Creek bridge approach",
                    Operator = "Riverton Public Safety",
                    WidthPx = 1280, HeightPx = 720, Fps = 15, Codec = "H.264",
                    SceneWidthM = 24, View = CameraView.Oblique, IsPtz = false, NightCapable = false,
                    Status = CameraSourceStatus.Approved,
                    Note = "Unlit approach; nothing usable after dusk.",
                    RegisteredUtc = now.AddMonths(-2) },

            new() { CustomerId = riverton,
                    Label = "RVT-LEG-019", Location = "Depot St, analogue behind encoder",
                    Operator = "Riverton Facilities",
                    WidthPx = 704, HeightPx = 576, Fps = 12, Codec = "MJPEG",
                    SceneWidthM = 26, View = CameraView.Oblique, IsPtz = false, NightCapable = false,
                    Status = CameraSourceStatus.Approved,
                    Note = "2009 analogue camera on a video encoder.",
                    RegisteredUtc = now.AddMonths(-2) },

            // --- Riverton: not usable -----------------------------------------
            new() { CustomerId = riverton,
                    Label = "RVT-PTZ-033", Location = "Civic Centre dome",
                    Operator = "Riverton Public Safety",
                    WidthPx = 1920, HeightPx = 1080, Fps = 25, Codec = "H.264",
                    SceneWidthM = 35, View = CameraView.Oblique, IsPtz = true, NightCapable = true,
                    Status = CameraSourceStatus.Rejected,
                    Note = "Operators move this one throughout the day.",
                    RegisteredUtc = now.AddMonths(-2) },

            new() { CustomerId = riverton,
                    Label = "RVT-PTZ-041", Location = "Station forecourt dome",
                    Operator = "Riverton Public Safety",
                    WidthPx = 2560, HeightPx = 1440, Fps = 25, Codec = "H.265",
                    SceneWidthM = 30, View = CameraView.Oblique, IsPtz = true, NightCapable = true,
                    Status = CameraSourceStatus.Rejected,
                    Note = "Good sensor, wrong mount.", RegisteredUtc = now.AddMonths(-2) },

            new() { CustomerId = riverton,
                    Label = "RVT-WEB-002", Location = "City web camera, river view",
                    Operator = "Riverton Communications",
                    WidthPx = 1280, HeightPx = 720, Fps = 5, Codec = "MJPEG",
                    SceneWidthM = 180, View = CameraView.Oblique, IsPtz = false, NightCapable = false,
                    Status = CameraSourceStatus.Rejected,
                    Note = "Public-facing scenic camera.", RegisteredUtc = now.AddMonths(-2) },

            new() { CustomerId = riverton,
                    Label = "RVT-CCTV-158", Location = "Alder St parade, shopfront height",
                    Operator = "Riverton Public Safety",
                    WidthPx = 1280, HeightPx = 720, Fps = 12, Codec = "H.264",
                    SceneWidthM = 90, View = CameraView.StreetLevel, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Rejected,
                    Note = "", RegisteredUtc = now.AddMonths(-2) },

            // --- Marion County -------------------------------------------------
            new() { CustomerId = marion, SiteId = SiteId("SR-22 @ Cordon Rd"),
                    Label = "MAR-ITS-07", Location = "SR-22 & Cordon Rd, high mast",
                    Operator = "Marion County Public Works",
                    WidthPx = 3840, HeightPx = 2160, Fps = 30, Codec = "H.265",
                    SceneWidthM = 46, View = CameraView.Overhead, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Processing,
                    Note = "", RegisteredUtc = now.AddMonths(-5) },

            new() { CustomerId = marion,
                    Label = "MAR-ITS-12", Location = "I-5 frontage, work zone temporary mast",
                    Operator = "Marion County Public Works",
                    WidthPx = 1920, HeightPx = 1080, Fps = 20, Codec = "H.264",
                    SceneWidthM = 55, View = CameraView.Oblique, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Approved,
                    Note = "Temporary mast; moves when the work zone moves.",
                    RegisteredUtc = now.AddMonths(-1) },

            new() { CustomerId = marion,
                    Label = "MAR-PTZ-03", Location = "Cordon Rd maintenance yard",
                    Operator = "Marion County Public Works",
                    WidthPx = 1920, HeightPx = 1080, Fps = 25, Codec = "H.264",
                    SceneWidthM = 40, View = CameraView.Oblique, IsPtz = true, NightCapable = true,
                    Status = CameraSourceStatus.Rejected,
                    Note = "", RegisteredUtc = now.AddMonths(-1) },

            // --- Puget Sound MPO -----------------------------------------------
            new() { CustomerId = puget, SiteId = SiteId("Pike St & 4th Ave"),
                    Label = "PSR-DT-118", Location = "Pike St & 4th Ave, building mount",
                    Operator = "Seattle DOT",
                    WidthPx = 2560, HeightPx = 1440, Fps = 25, Codec = "H.265",
                    SceneWidthM = 26, View = CameraView.Overhead, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Processing,
                    Note = "Shared under a data-sharing agreement with Seattle DOT.",
                    RegisteredUtc = now.AddMonths(-4) },

            // --- Harborview Properties: a security estate, offered for a pilot ---
            // Every one of these was bought so a guard could look at it. None of
            // them can count anything, which is the point.
            new() { CustomerId = Cust("Harborview Properties"), SiteId = SiteId("Dockside Surface Lot"),
                    Label = "HVP-DOME-01", Location = "Dockside lot, corner dome",
                    Operator = "Harborview Security",
                    WidthPx = 1920, HeightPx = 1080, Fps = 12, Codec = "H.264",
                    SceneWidthM = 45, View = CameraView.Oblique, IsPtz = true, NightCapable = true,
                    Status = CameraSourceStatus.Proposed,
                    Note = "Guards pan this across the lot through the shift.",
                    RegisteredUtc = now.AddDays(-23) },

            new() { CustomerId = Cust("Harborview Properties"), SiteId = SiteId("Harborview Center Garage"),
                    Label = "HVP-DOME-04", Location = "Garage entrance dome",
                    Operator = "Harborview Security",
                    WidthPx = 1280, HeightPx = 720, Fps = 12, Codec = "H.264",
                    SceneWidthM = 30, View = CameraView.Oblique, IsPtz = true, NightCapable = true,
                    Status = CameraSourceStatus.Proposed,
                    Note = "", RegisteredUtc = now.AddDays(-23) },

            new() { CustomerId = Cust("Harborview Properties"),
                    Label = "HVP-FOY-02", Location = "Forecourt and approach, foyer glass, eye level",
                    Operator = "Harborview Security",
                    WidthPx = 704, HeightPx = 480, Fps = 10, Codec = "MPEG-4",
                    SceneWidthM = 95, View = CameraView.StreetLevel, IsPtz = false, NightCapable = false,
                    Status = CameraSourceStatus.Proposed,
                    Note = "Analogue-era encoder, shooting out through glass at head height "
                         + "across the forecourt and the approach road.",
                    RegisteredUtc = now.AddDays(-23) },

            // --- Crestline Outdoor Media: one camera, sold against before it was assessed ---
            new() { CustomerId = Cust("Crestline Outdoor Media"), SiteId = SiteId("Airport Way Spectacular"),
                    Label = "CRE-AW-01", Location = "Airport Way gantry, facing the approach",
                    Operator = "Crestline Outdoor Media",
                    WidthPx = 1920, HeightPx = 1080, Fps = 15, Codec = "H.264",
                    SceneWidthM = 62, View = CameraView.Oblique, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Processing,
                    Note = "Mounted for the hoarding, not for the road.",
                    RegisteredUtc = now.AddDays(-54) },

            new() { CustomerId = puget,
                    Label = "PSR-DT-142", Location = "3rd Ave transit spine",
                    Operator = "Seattle DOT",
                    WidthPx = 1920, HeightPx = 1080, Fps = 10, Codec = "H.264",
                    SceneWidthM = 34, View = CameraView.Oblique, IsPtz = false, NightCapable = true,
                    Status = CameraSourceStatus.Approved,
                    Note = "Bandwidth-capped feed; the frame rate is a network limit, not the camera's.",
                    RegisteredUtc = now.AddMonths(-1) }
        };

        db.CameraSources.AddRange(cams);
        await db.SaveChangesAsync();

        logger.LogInformation("Gatevio: seeded {Count} camera sources.", cams.Count);
        return cams.Count;
    }

    /// <summary>
    /// Writes the outage record the backfill has already honoured by withholding
    /// rows. The two are driven from the same specification on purpose: a gap in
    /// the record that the data does not have would make every coverage check
    /// pass against nothing.
    /// </summary>
    static async Task<int> SeedOutagesAsync(
        GatevioDb db, List<Site> sites, DateTime now, ILogger logger)
    {
        if (await db.DataOutages.AnyAsync()) return await db.DataOutages.CountAsync();

        var byName = sites.ToDictionary(s => s.Name);
        var rows = new List<DataOutage>();

        foreach (var o in Outages)
        {
            if (!byName.TryGetValue(o.SiteName, out var site)) continue;
            rows.Add(new DataOutage
            {
                SiteId = site.Id,
                FromUtc = now.AddHours(-o.FromHoursAgo),
                ToUtc = o.ToHoursAgo is double h ? now.AddHours(-h) : null,
                Cause = o.Cause,
                Note = o.Note
            });
        }

        db.DataOutages.AddRange(rows);
        await db.SaveChangesAsync();
        logger.LogInformation("Gatevio: seeded {N} data outages.", rows.Count);
        return rows.Count;
    }

    /// <summary>
    /// The model history, and which version ran where.
    ///
    /// The deployment dates are not decoration. One site is deliberately left
    /// mid-study across a version change, because that is the error this
    /// register exists to catch and a demo that never shows it is useless.
    /// </summary>
    static async Task<int> SeedModelsAsync(GatevioDb db, List<Site> sites, DateTime now, ILogger logger)
    {
        var v2 = new ModelVersion
        {
            Name = "gatevio-det-2.3",
            Purpose = "Detection and tracking of road users",
            ReleasedUtc = now.AddMonths(-14),
            RetiredUtc = now.AddMonths(-5),
            WeightsOrigin = "Ultralytics YOLOv8m, used as released with a fine-tuned head.",
            TrainingData = "COCO, plus 41 h of overhead junction footage hand-labelled in-house.",
            Licence = "AGPL-3.0",
            Standing = LicenceStanding.Blocked,
            LicenceNote = "AGPL-3.0 reaches across the network: serving results from these "
                        + "weights obliges us to offer the whole service's source to the user. "
                        + "A commercial licence from the vendor would lift it. Retired instead, "
                        + "and the reason is recorded rather than quietly dropped.",
            Changes = "First production detector."
        };

        var v3 = new ModelVersion
        {
            Name = "gatevio-det-3.0",
            Purpose = "Detection and tracking of road users",
            ReleasedUtc = now.AddMonths(-5),
            RetiredUtc = null,
            WeightsOrigin = "Trained from scratch on a RT-DETR architecture. No AGPL weights "
                          + "in the lineage, deliberately.",
            TrainingData = "128 h of overhead and oblique junction footage, hand-labelled "
                         + "in-house, plus the public BDD100K set (BSD-3-Clause).",
            Licence = "Proprietary — Gatevio owns the weights",
            Standing = LicenceStanding.Cleared,
            LicenceNote = "Clean-room retrain specifically so the service can be sold to a "
                        + "public authority without a copyleft obligation attached to it.",
            Changes = "Replaces the AGPL lineage. Better in rain and at dusk; cyclist recall "
                    + "up at the cost of slightly more false positives on parked vehicles."
        };

        var vc = new ModelVersion
        {
            Name = "gatevio-cls-1.4",
            Purpose = "Vehicle class assignment",
            ReleasedUtc = now.AddMonths(-9),
            WeightsOrigin = "Fine-tuned from a torchvision ResNet-50 (BSD-3-Clause).",
            TrainingData = "92,000 hand-labelled vehicle crops from customer sites, used "
                         + "under the processing terms in each contract.",
            Licence = "BSD-3-Clause derivative",
            Standing = LicenceStanding.Conditional,
            LicenceNote = "Weights are ours, but the training crops came from customer "
                        + "footage. Contracts permit it; a customer may still ask that their "
                        + "footage be excluded, and that has to be answerable.",
            Changes = "Separates light goods vehicles from vans, which the previous version "
                    + "merged."
        };

        db.ModelVersions.AddRange(v2, v3, vc);
        await db.SaveChangesAsync();

        var byName = sites.ToDictionary(s => s.Name);
        var deployments = new List<ModelDeployment>();

        foreach (var s in sites)
        {
            // Everything ran 2.3 from the start and moved to 3.0 on the rollout.
            // Two sites moved late, and each demonstrates a different failure:
            //   Oak St      — moved mid-study, so its before/after is confounded.
            //   Chestnut St — moved after its validation campaign, so its three
            //                 runs measured a detector that is no longer there
            //                 and it has no current accuracy figure despite them.
            var movedOn = s.Name switch
            {
                "Oak St Corridor" => now.AddDays(-24),
                "Chestnut St & 2nd Ave" => now.AddDays(-3),
                _ => now.AddMonths(-5)
            };

            deployments.Add(new ModelDeployment
            {
                ModelVersionId = v2.Id, SiteId = s.Id,
                FromUtc = now.AddMonths(-14), ToUtc = movedOn,
                Note = "Initial deployment."
            });
            deployments.Add(new ModelDeployment
            {
                ModelVersionId = v3.Id, SiteId = s.Id,
                FromUtc = movedOn, ToUtc = null,
                Note = movedOn > now.AddMonths(-5)
                    ? "Held back by a site outage, then rolled out late."
                    : "Fleet rollout."
            });
        }

        db.ModelDeployments.AddRange(deployments);
        await db.SaveChangesAsync();

        // Attach every validation run to whichever version was running when it
        // was done, so an accuracy figure is attributable to an instrument.
        var runs = await db.ValidationRuns.ToListAsync();
        foreach (var r in runs)
        {
            var d = deployments.FirstOrDefault(x => x.SiteId == r.SiteId
                                                 && x.FromUtc <= r.FromUtc
                                                 && (x.ToUtc is null || x.ToUtc > r.FromUtc));
            r.ModelVersionId = d?.ModelVersionId;
        }
        await db.SaveChangesAsync();

        logger.LogInformation(
            "Gatevio: seeded 3 model versions, {Deployments} deployments.", deployments.Count);
        return 3;
    }

    /// <summary>
    /// Paid evaluations in progress.
    ///
    /// One of these deliberately cannot be delivered. A demo in which every
    /// prospect converts would hide the single most expensive mistake available
    /// to this business — taking a fee for measurement the customer's cameras
    /// cannot produce — and hiding it is the opposite of what the product is for.
    /// </summary>
    static async Task<int> SeedPilotsAsync(GatevioDb db, List<Site> sites, DateTime now, ILogger logger)
    {
        var byName = sites.ToDictionary(s => s.Name);
        int? SiteId(string n) => byName.TryGetValue(n, out var s) ? s.Id : null;

        var customers = await db.Customers.ToDictionaryAsync(c => c.Name);
        var camerasByLabel = await db.CameraSources.ToDictionaryAsync(c => c.Label, c => c.Id);
        int? CameraId(string label) => camerasByLabel.TryGetValue(label, out var id) ? id : null;

        var pilots = new List<Pilot>
        {
            // Healthy: the estate carries what was asked for.
            new()
            {
                CustomerId = customers["Marion County Public Works"].Id,
                Title = "SR-22 corridor baseline before the junction scheme",
                Contact = "Luis Arreola",
                StartedUtc = now.AddDays(-31),
                DecisionDueUtc = now.AddDays(17),
                Stage = PilotStage.Validation,
                Outcome = PilotOutcome.Open,
                FeeEur = 3_500m,
                Note = "Four weeks of their own ITS feed. They want the before window "
                     + "in place before the works start in the spring.",
                Goals =
                [
                    new() { Output = CameraOutput.VolumeCounts, SiteId = SiteId("SR-22 @ Cordon Rd"),
                            Description = "Daily volume both approaches, by day of week" },
                    new() { Output = CameraOutput.ClassSplit, SiteId = SiteId("SR-22 @ Cordon Rd"),
                            Description = "HGV share — the case for the scheme rests on it" },
                    new() { Output = CameraOutput.TurningMovements, SiteId = SiteId("SR-22 @ Cordon Rd"),
                            Description = "Turning counts for the signal model" }
                ]
            },

            // Mixed: most of it works, one goal does not. This is the common case
            // and the one that needs a conversation rather than a refusal.
            new()
            {
                CustomerId = customers["Puget Metro MPO"].Id,
                Title = "Downtown active travel baseline",
                Contact = "Ingrid Sato",
                StartedUtc = now.AddDays(-12),
                DecisionDueUtc = now.AddDays(44),
                Stage = PilotStage.EstateReview,
                Outcome = PilotOutcome.Open,
                FeeEur = 4_200m,
                Note = "Shared under their data-sharing agreement with Seattle DOT. "
                     + "They have asked for conflict analysis on the transit spine, "
                     + "which the bandwidth-capped feed cannot carry.",
                Goals =
                [
                    new() { Output = CameraOutput.VolumeCounts, SiteId = SiteId("Pike St & 4th Ave"),
                            Description = "All-mode volume at the Pike St crossing" },
                    new() { Output = CameraOutput.ActiveModes, SiteId = SiteId("Pike St & 4th Ave"),
                            Description = "Walking and cycling split, separated" },
                    new() { Output = CameraOutput.ConflictAnalysis,
                            CameraSourceId = CameraId("PSR-DT-142"),
                            Description = "Conflicts on the 3rd Ave transit spine" }
                ]
            },

            // Refused. The whole estate offered is pan-tilt-zoom and a scenic
            // webcam; nothing asked for can be produced from it.
            new()
            {
                CustomerId = customers["Harborview Properties"].Id,
                Title = "Forecourt and approach counts from existing security CCTV",
                Contact = "Priya Raman",
                StartedUtc = now.AddDays(-23),
                DecisionDueUtc = now.AddDays(-2),
                Stage = PilotStage.Decided,
                Outcome = PilotOutcome.NotFeasible,
                FeeEur = 2_000m,
                Note = "Refused before invoicing. Two of the three are security domes an "
                     + "operator moves through the shift; the third is an analogue encoder "
                     + "covering 95 m of forecourt at head height. Told them which fixed "
                     + "mounting would change the answer; they are costing it.",
                Goals =
                [
                    new() { Output = CameraOutput.VolumeCounts,
                            Description = "Vehicles entering the forecourt by hour" },
                    new() { Output = CameraOutput.ClassSplit,
                            Description = "Delivery vehicles against visitors" }
                ]
            },

            // Sold, and part of it cannot be delivered. Closed before the camera
            // assessment existed, which is exactly how this happens in practice:
            // the scope was agreed in a meeting and never checked against a feed.
            // Surfacing it late is bad; never surfacing it is how a reference
            // turns negative.
            new()
            {
                CustomerId = customers["Crestline Outdoor Media"].Id,
                Title = "Airport Way audience and approach measurement",
                Contact = "Marcus Bell",
                StartedUtc = now.AddDays(-54),
                DecisionDueUtc = now.AddDays(-9),
                Stage = PilotStage.Decided,
                Outcome = PilotOutcome.Converted,
                FeeEur = 2_800m,
                Note = "Agreed before we assessed the gantry camera. Conflict analysis "
                     + "went into the scope on the call and nobody checked the frame rate.",
                Goals =
                [
                    new() { Output = CameraOutput.VolumeCounts, SiteId = SiteId("Airport Way Spectacular"),
                            Description = "Vehicles passing the hoarding, by hour" },
                    new() { Output = CameraOutput.ClassSplit, SiteId = SiteId("Airport Way Spectacular"),
                            Description = "Vehicle mix, for the audience model" },
                    new() { Output = CameraOutput.ConflictAnalysis, SiteId = SiteId("Airport Way Spectacular"),
                            Description = "Conflicts at the slip road — added on the call" }
                ]
            }
        };

        db.Pilots.AddRange(pilots);
        await db.SaveChangesAsync();

        logger.LogInformation("Gatevio: seeded {Count} pilots.", pilots.Count);
        return pilots.Count;
    }

    /// <summary>Creates the study records that evaluate the seeded interventions.</summary>
    static async Task<int> SeedStudiesAsync(GatevioDb db, List<Site> sites, DateTime now, ILogger logger)
    {
        var byName = sites.ToDictionary(s => s.Name);
        var created = 0;

        foreach (var spec in Interventions)
        {
            if (!byName.TryGetValue(spec.SiteName, out var site)) continue;

            int? controlId = spec.ControlSiteName is not null
                             && byName.TryGetValue(spec.ControlSiteName, out var ctrl)
                ? ctrl.Id : null;

            db.Studies.Add(new Study
            {
                SiteId = site.Id,
                Title = spec.Title,
                Intervention = spec.Intervention,
                InterventionUtc = now.AddDays(-spec.DaysAgo),
                WashoutDays = 3,
                WindowDays = 14,
                ControlSiteId = controlId,
                ControlRationale = controlId is null ? "" : spec.ControlRationale,
                CreatedUtc = now.AddDays(-spec.DaysAgo + 1)
            });
            created++;
        }

        await db.SaveChangesAsync();
        logger.LogInformation("Gatevio: seeded {Count} before/after studies.", created);
        return created;
    }

    /// <summary>
    /// Creates the validation history: windows at a site for which an independent
    /// human count exists.
    ///
    /// The ground truth is derived FROM the measurements already in the database,
    /// not invented alongside them. If the two were generated independently the
    /// accuracy page would contradict the counts page, and the first customer to
    /// add up a column would find it.
    ///
    /// Coverage is deliberately uneven, because that is what a real estate looks
    /// like and because the product's whole claim is that it reports the gaps:
    /// some sites are well validated, one has too few runs to carry a confidence
    /// interval, and several have none at all.
    /// </summary>
    static async Task<int> SeedValidationAsync(GatevioDb db, List<Site> sites, ILogger logger)
    {
        var rng = new Random(20261218);

        // Signed bias and spread of the relative error, per class. Cars are easy;
        // pedestrians, cyclists and scooters are where every vision system in this
        // market actually loses accuracy, so the demo must not pretend otherwise.
        var profile = new Dictionary<RoadUserClass, (double Bias, double Sd)>
        {
            [RoadUserClass.Car]        = (-0.004, 0.018),
            [RoadUserClass.Truck]      = (-0.013, 0.041),
            [RoadUserClass.Bus]        = ( 0.006, 0.034),
            [RoadUserClass.Motorcycle] = (-0.024, 0.070),
            [RoadUserClass.Bicycle]    = (-0.032, 0.094),
            [RoadUserClass.Pedestrian] = ( 0.019, 0.083),
            [RoadUserClass.Scooter]    = (-0.047, 0.155)
        };

        // How many runs each site gets, by position in the seeded list. A control
        // site is validated too — a comparison is only as good as both of its halves.
        int[] runsPerSite = [5, 4, 3, 3, 2, 0, 3, 0, 1, 2, 0];

        var observers = new[]
        {
            ("M. Ilić", GroundTruthMethod.ManualVideoReview),
            ("Transport Survey Associates", GroundTruthMethod.FieldObserver),
            ("J. Novak", GroundTruthMethod.ManualVideoReview),
            ("Cordon Counts Ltd", GroundTruthMethod.ParallelInstrument),
            ("A. Petrović", GroundTruthMethod.ManualVideoReview)
        };

        var created = 0;

        for (var s = 0; s < sites.Count; s++)
        {
            var site = sites[s];
            var want = s < runsPerSite.Length ? runsPerSite[s] : 0;

            for (var k = 0; k < want; k++)
            {
                // A weekday morning peak, four hours, one run a week going back. The
                // per-site offset keeps every site from being validated on the same
                // days, and the spacing keeps the oldest run inside HistoryDays —
                // a run outside the measurement window has nothing to compare against.
                var dayLocal = SiteClock.TodayLocal.AddDays(-(7 + s % 5) - k * 7);
                while (dayLocal.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                    dayLocal = dayLocal.AddDays(-1);

                var fromUtc = SiteClock.ToUtc(dayLocal.AddHours(7));
                var toUtc   = fromUtc.AddHours(4);

                // What Gatevio actually recorded for that window.
                var measured = await db.CountBuckets.AsNoTracking()
                    .Where(c => c.SiteId == site.Id && c.BucketStartUtc >= fromUtc && c.BucketStartUtc < toUtc)
                    .GroupBy(c => c.Class)
                    .Select(g => new { Cls = g.Key, Total = g.Sum(x => x.Count) })
                    .ToListAsync();

                if (measured.Count == 0) continue;

                var (observer, method) = observers[(s + k) % observers.Length];
                var run = new ValidationRun
                {
                    SiteId = site.Id,
                    FromUtc = fromUtc,
                    ToUtc = toUtc,
                    Method = method,
                    Observer = observer,
                    Note = $"{dayLocal:ddd d MMM} 07:00–11:00 local, {site.Name}.",
                    CreatedUtc = toUtc.AddDays(2)
                };

                foreach (var m in measured.Where(m => m.Total > 0))
                {
                    if (!profile.TryGetValue(m.Cls, out var p)) continue;

                    // Measured = GroundTruth * (1 + error), so invert to get the
                    // observer's number from ours.
                    var err = p.Bias + p.Sd * NextGaussian(rng);
                    var truth = (int)Math.Round(m.Total / (1 + err));
                    if (truth <= 0) continue;

                    run.Counts.Add(new ValidationCount
                    {
                        Class = m.Cls,
                        GroundTruth = truth,
                        Measured = m.Total
                    });
                }

                if (run.Counts.Count == 0) continue;

                db.ValidationRuns.Add(run);
                created++;
            }
        }

        await db.SaveChangesAsync();
        logger.LogInformation("Gatevio: seeded {Runs} validation runs across {Sites} sites.",
            created, sites.Count(x => runsPerSite.ElementAtOrDefault(sites.IndexOf(x)) > 0));
        return created;
    }

    /// <summary>Box–Muller: a standard normal from a uniform generator.</summary>
    static double NextGaussian(Random rng)
    {
        var u1 = 1.0 - rng.NextDouble();
        var u2 = 1.0 - rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
    }

    /// <summary>
    /// Brings the database schema up to date by applying migrations.
    ///
    /// A database left over from before migrations existed (created by
    /// EnsureCreated) has the tables but no migration history, so EF would try
    /// to create them again and fail on the first CREATE TABLE. That is worth
    /// naming explicitly: the error EF raises on its own points at a table, not
    /// at the cause, and the fix is not obvious from it.
    /// </summary>
    static async Task MigrateAsync(GatevioDb db, ILogger logger)
    {
        var hasTables = await TableExistsAsync(db, "Customers");
        var hasHistory = await TableExistsAsync(db, "__EFMigrationsHistory");

        if (hasTables && !hasHistory)
            throw new InvalidOperationException(
                "This database predates migrations: it has the Gatevio tables but no " +
                "__EFMigrationsHistory. Delete gatevio.db (and its -wal/-shm files) and " +
                "start again — the demo estate reseeds in a few seconds. The file holds " +
                "generated demo data only.");

        var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
        if (pending.Count > 0)
            logger.LogInformation("Gatevio: applying {Count} migration(s): {Names}",
                pending.Count, string.Join(", ", pending));

        await db.Database.MigrateAsync();
    }

    static async Task<bool> TableExistsAsync(GatevioDb db, string name)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n LIMIT 1";
        var p = cmd.CreateParameter();
        p.ParameterName = "$n";
        p.Value = name;
        cmd.Parameters.Add(p);
        return await cmd.ExecuteScalarAsync() is not null;
    }

    /// <summary>
    /// Creates one sign-in per customer (using the contact already on the record)
    /// plus one Gatevio operator account.
    ///
    /// The password is supplied by configuration and never hard-coded: with no
    /// password configured this does nothing, so an environment that has not been
    /// given one ends up with no accounts rather than with known-default ones.
    /// Runs on every start and only fills gaps, so it is safe to re-run.
    /// </summary>
    public static async Task SeedUsersAsync(GatevioDb db, string? demoPassword, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(demoPassword))
        {
            if (!await db.Users.AnyAsync())
                logger.LogWarning("Gatevio: no Gatevio:DemoPassword configured — no sign-in accounts were created.");
            return;
        }

        var customers = await db.Customers.OrderBy(c => c.Id).ToListAsync();
        var existing = await db.Users.Select(u => u.Email).ToListAsync();
        var have = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = 0;

        void Add(string email, string name, UserRole role, int? customerId)
        {
            var normalised = email.Trim().ToLowerInvariant();
            if (!have.Add(normalised)) return;

            var (hash, salt) = Services.PasswordHasher.Create(demoPassword!);
            db.Users.Add(new AppUser
            {
                Email = normalised,
                DisplayName = name,
                PasswordHash = hash,
                PasswordSalt = salt,
                Role = role,
                CustomerId = customerId,
                CreatedUtc = DateTime.UtcNow
            });
            added++;
        }

        // Gatevio staff: the only role that sees across customers.
        Add("operator@gatevio.com", "Gatevio Operations", UserRole.Operator, null);

        foreach (var c in customers)
        {
            var email = string.IsNullOrWhiteSpace(c.ContactEmail)
                ? $"user{c.Id}@example.com"
                : c.ContactEmail;
            Add(email, c.ContactName, UserRole.CustomerUser, c.Id);
        }

        if (added > 0)
        {
            await db.SaveChangesAsync();
            logger.LogInformation("Gatevio: created {Count} sign-in account(s).", added);
        }
    }

    // -----------------------------------------------------------------------
    // Reference data
    // -----------------------------------------------------------------------

    static async Task<(List<Site>, List<Sensor>)> SeedReferenceDataAsync(GatevioDb db)
    {
        var now = DateTime.UtcNow;

        var riverton = new Customer
        {
            Name = "City of Riverton", Kind = CustomerKind.City, Region = "Oregon",
            ContactName = "Dana Whitfield", ContactEmail = "dwhitfield@riverton.gov",
            FundingProgramme = "SS4A Planning Grant", CreatedOn = now.AddMonths(-14)
        };
        var marion = new Customer
        {
            Name = "Marion County Public Works", Kind = CustomerKind.County, Region = "Oregon",
            ContactName = "Luis Arreola", ContactEmail = "l.arreola@marioncounty.gov",
            FundingProgramme = "HSIP", CreatedOn = now.AddMonths(-9)
        };
        var pugetMpo = new Customer
        {
            Name = "Puget Metro MPO", Kind = CustomerKind.Mpo, Region = "Washington",
            ContactName = "Ingrid Sato", ContactEmail = "isato@pugetmetro.org",
            FundingProgramme = "Transportation Alternatives", CreatedOn = now.AddMonths(-6)
        };
        var crestline = new Customer
        {
            Name = "Crestline Outdoor Media", Kind = CustomerKind.MediaOwner, Region = "Pacific Northwest",
            ContactName = "Marcus Bell", ContactEmail = "mbell@crestlineooh.com",
            CreatedOn = now.AddMonths(-4)
        };
        var harborview = new Customer
        {
            Name = "Harborview Properties", Kind = CustomerKind.RealEstate, Region = "Washington",
            ContactName = "Priya Raman", ContactEmail = "praman@harborviewre.com",
            CreatedOn = now.AddMonths(-11)
        };

        db.Customers.AddRange(riverton, marion, pugetMpo, crestline, harborview);
        await db.SaveChangesAsync();

        var sites = new List<Site>
        {
            new() { Customer = riverton, Name = "Main St & 3rd Ave", Kind = SiteKind.Intersection,
                    Address = "Main St & 3rd Ave", City = "Riverton", Latitude = 44.9429, Longitude = -123.0351,
                    SpeedLimitKph = 48, CommissionedOn = now.AddMonths(-13) },

            new() { Customer = riverton, Name = "Oak St Corridor", Kind = SiteKind.Corridor,
                    Address = "Oak St between 1st and 9th", City = "Riverton", Latitude = 44.9391, Longitude = -123.0412,
                    SpeedLimitKph = 56, CommissionedOn = now.AddMonths(-12) },

            new() { Customer = riverton, Name = "Riverside Greenway Trail", Kind = SiteKind.Trail,
                    Address = "Riverside Greenway at Mill Creek", City = "Riverton", Latitude = 44.9460, Longitude = -123.0288,
                    CommissionedOn = now.AddMonths(-10) },

            // Untreated, and comparable to Main St by design: same city, same
            // site kind, same speed limit. It exists so the Main St study has a
            // control that belongs to the same customer — a control drawn from
            // another customer's estate would leak that customer's site name.
            new() { Customer = riverton, Name = "Chestnut St & 2nd Ave", Kind = SiteKind.Intersection,
                    Address = "Chestnut St & 2nd Ave", City = "Riverton", Latitude = 44.9405, Longitude = -123.0469,
                    SpeedLimitKph = 48, CommissionedOn = now.AddMonths(-13) },

            new() { Customer = marion, Name = "SR-22 @ Cordon Rd", Kind = SiteKind.Intersection,
                    Address = "SR-22 & Cordon Rd NE", City = "Salem", Latitude = 44.9318, Longitude = -122.9465,
                    SpeedLimitKph = 72, CommissionedOn = now.AddMonths(-8) },

            new() { Customer = marion, Name = "I-5 Frontage Work Zone", Kind = SiteKind.WorkZone,
                    Address = "I-5 Frontage Rd MP 258", City = "Salem", Latitude = 44.9012, Longitude = -123.0012,
                    SpeedLimitKph = 48, CommissionedOn = now.AddMonths(-3) },

            new() { Customer = pugetMpo, Name = "Pike St & 4th Ave", Kind = SiteKind.Intersection,
                    Address = "Pike St & 4th Ave", City = "Seattle", Latitude = 47.6101, Longitude = -122.3355,
                    // Commissioned before its record begins, because it is the one
                    // permanent count station here and its history has to be
                    // longer than a year for the annual average to mean anything.
                    SpeedLimitKph = 40, CommissionedOn = now.AddDays(-LongHistoryDays - 11) },

            new() { Customer = crestline, Name = "US-26 Digital Billboard N", Kind = SiteKind.AdScreen,
                    Address = "US-26 WB MP 71", City = "Beaverton", Latitude = 45.4882, Longitude = -122.8037,
                    ScreenFacing = "Westbound", CommissionedOn = now.AddMonths(-4) },

            new() { Customer = crestline, Name = "Airport Way Spectacular", Kind = SiteKind.AdScreen,
                    Address = "Airport Way & 82nd", City = "Portland", Latitude = 45.5692, Longitude = -122.5931,
                    ScreenFacing = "Eastbound", CommissionedOn = now.AddMonths(-3) },

            new() { Customer = harborview, Name = "Harborview Center Garage", Kind = SiteKind.ParkingLot,
                    Address = "1200 Harborview Center", City = "Tacoma", Latitude = 47.2529, Longitude = -122.4443,
                    Capacity = 640, CommissionedOn = now.AddMonths(-10) },

            new() { Customer = harborview, Name = "Dockside Surface Lot", Kind = SiteKind.ParkingLot,
                    Address = "550 Dock St", City = "Tacoma", Latitude = 47.2601, Longitude = -122.4382,
                    Capacity = 180, CommissionedOn = now.AddMonths(-7) }
        };
        db.Sites.AddRange(sites);
        await db.SaveChangesAsync();

        // One edge unit per approach pair; intersections get two.
        var sensors = new List<Sensor>();
        var rng = new Random(20260101);
        int serialSeq = 4100;
        foreach (var site in sites)
        {
            int unitCount = site.Kind == SiteKind.Intersection ? 2 : 1;
            for (int i = 0; i < unitCount; i++)
            {
                var status = SensorStatus.Online;
                int pending = 0;
                double uptime = 0.985 + rng.NextDouble() * 0.0149;

                // Give the fleet some realistic texture.
                if (site.Name.StartsWith("I-5") && i == 0) { status = SensorStatus.Degraded; uptime = 0.922; }
                if (site.Name.StartsWith("Dockside")) { status = SensorStatus.Offline; pending = 118; uptime = 0.874; }

                sensors.Add(new Sensor
                {
                    Site = site,
                    Serial = $"MCS-{serialSeq++}",
                    Model = site.Kind == SiteKind.AdScreen ? "MCS-EdgeVision 2 LR" : "MCS-EdgeVision 2",
                    Status = status,
                    InstalledOn = site.CommissionedOn,
                    LastSeenUtc = status == SensorStatus.Offline ? now.AddHours(-29) : now.AddSeconds(-rng.Next(5, 90)),
                    FirmwareVersion = rng.NextDouble() < 0.75 ? "4.2.1" : "4.1.7",
                    OfflineBufferHours = 72,
                    PendingSyncBuckets = pending,
                    Uptime30Day = Math.Round(uptime, 4)
                });
            }
        }
        db.Sensors.AddRange(sensors);
        await db.SaveChangesAsync();

        // Subscriptions priced per the Gatevio strategy ($3–8k per sensor-year).
        var subs = new List<Subscription>
        {
            new() { Customer = riverton, Product = Product.A1_ContinuousCounts, Units = 4,
                    AnnualUnitPriceUsd = 5400m, StartsOn = now.AddMonths(-13), TermYears = 5 },
            new() { Customer = riverton, Product = Product.A2_SafetyAnalytics, Units = 3,
                    AnnualUnitPriceUsd = 2900m, StartsOn = now.AddMonths(-7), TermYears = 3 },
            new() { Customer = riverton, Product = Product.A3_ActiveModes, Units = 1,
                    AnnualUnitPriceUsd = 1800m, StartsOn = now.AddMonths(-10), TermYears = 3 },
            new() { Customer = riverton, Product = Product.A4_BeforeAfter, Units = 2,
                    AnnualUnitPriceUsd = 2200m, StartsOn = now.AddMonths(-2), TermYears = 1 },
            new() { Customer = marion, Product = Product.A1_ContinuousCounts, Units = 3,
                    AnnualUnitPriceUsd = 6100m, StartsOn = now.AddMonths(-8), TermYears = 3 },
            new() { Customer = marion, Product = Product.A2_SafetyAnalytics, Units = 2,
                    AnnualUnitPriceUsd = 3100m, StartsOn = now.AddMonths(-4), TermYears = 3 },
            new() { Customer = pugetMpo, Product = Product.A1_ContinuousCounts, Units = 2,
                    AnnualUnitPriceUsd = 5900m, StartsOn = now.AddMonths(-5), TermYears = 3 },
            new() { Customer = pugetMpo, Product = Product.A2_SafetyAnalytics, Units = 2,
                    AnnualUnitPriceUsd = 3400m, StartsOn = now.AddMonths(-5), TermYears = 3 },
            new() { Customer = crestline, Product = Product.B1_AudienceMeasurement, Units = 2,
                    AnnualUnitPriceUsd = 7200m, StartsOn = now.AddMonths(-4), TermYears = 3 },
            new() { Customer = harborview, Product = Product.B2_ParkingAnalytics, Units = 2,
                    AnnualUnitPriceUsd = 4800m, StartsOn = now.AddMonths(-10), TermYears = 3 }
        };
        db.Subscriptions.AddRange(subs);

        db.ApiKeys.AddRange(
            new ApiKey { Customer = riverton, Label = "Riverton open-data portal", Key = "gv_live_rvt_7Q2mK9xPd4Lw",
                         CreatedOn = now.AddMonths(-11), LastUsedUtc = now.AddMinutes(-7), CallCount = 184_522 },
            new ApiKey { Customer = marion, Label = "Marion ATSPM feed", Key = "gv_live_mrn_3Bn8RtYs6Vqz",
                         CreatedOn = now.AddMonths(-7), LastUsedUtc = now.AddMinutes(-41), CallCount = 96_310 },
            // An MPO pulls AADT into its travel-demand model. It is the customer
            // most likely to hit /aadt over the API, and the one with a permanent
            // count station to answer from.
            new ApiKey { Customer = pugetMpo, Label = "Regional travel model intake", Key = "gv_live_pgt_X4vNq8Lb2Hmt",
                         CreatedOn = now.AddMonths(-13), LastUsedUtc = now.AddHours(-19), CallCount = 41_668 },
            new ApiKey { Customer = crestline, Label = "Programmatic SSP delivery", Key = "gv_live_crs_Zk5Hf1NuW8ar",
                         CreatedOn = now.AddMonths(-4), LastUsedUtc = now.AddMinutes(-2), CallCount = 1_204_887 },
            new ApiKey { Customer = harborview, Label = "Asset-management dashboard", Key = "gv_live_hbv_Pm6Td0Cg9Jex",
                         CreatedOn = now.AddMonths(-9), LastUsedUtc = now.AddHours(-3), CallCount = 41_092 }
        );

        await db.SaveChangesAsync();
        return (sites, sensors);
    }

    // -----------------------------------------------------------------------
    // Measurement backfill
    // -----------------------------------------------------------------------

    static async Task<long> BackfillMeasurementsAsync(
        GatevioDb db, List<Site> sites, List<Sensor> sensors, ILogger logger)
    {
        var conn = (SqliteConnection)db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();

        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=OFF;";
        pragma.ExecuteNonQuery();

        var endUtc = SiteClock.FloorToQuarter(DateTime.UtcNow);
        var startUtc = endUtc.AddDays(-HistoryDays);
        long rowCount = 0;

        using var tx = conn.BeginTransaction();

        var counts = Prepare(conn, tx,
            "INSERT INTO CountBuckets (SiteId,SensorId,BucketStartUtc,Class,Approach,\"Count\",AvgSpeedKph) " +
            "VALUES ($s,$n,$t,$c,$a,$v,$sp)", "$s", "$n", "$t", "$c", "$a", "$v", "$sp");

        var turns = Prepare(conn, tx,
            "INSERT INTO TurningCounts (SiteId,BucketStartUtc,Approach,Movement,\"Count\") " +
            "VALUES ($s,$t,$a,$m,$v)", "$s", "$t", "$a", "$m", "$v");

        var occ = Prepare(conn, tx,
            "INSERT INTO OccupancySamples (SiteId,CapturedUtc,Capacity,Occupied) VALUES ($s,$t,$c,$o)",
            "$s", "$t", "$c", "$o");

        var imps = Prepare(conn, tx,
            "INSERT INTO ImpressionBuckets (SiteId,BucketStartUtc,VehiclePassages,BusPassages,PedestrianPassages,Impressions,AvgDwellSeconds) " +
            "VALUES ($s,$t,$v,$b,$p,$i,$d)", "$s", "$t", "$v", "$b", "$p", "$i", "$d");

        var safety = Prepare(conn, tx,
            "INSERT INTO SafetyEvents (SiteId,OccurredUtc,Kind,PartyA,PartyB,PetSeconds,TtcSeconds,Severity,AtNight,WetSurface) " +
            "VALUES ($s,$t,$k,$a,$b,$pet,$ttc,$sev,$n,$w)",
            "$s", "$t", "$k", "$a", "$b", "$pet", "$ttc", "$sev", "$n", "$w");

        var park = Prepare(conn, tx,
            "INSERT INTO ParkingSessions (SiteId,VehicleToken,EnteredUtc,ExitedUtc,IsTenant) VALUES ($s,$k,$e,$x,$t)",
            "$s", "$k", "$e", "$x", "$t");

        foreach (var site in sites)
        {
            var rng = new Random(site.Id * 7919 + 13);
            var approaches = TrafficModel.Approaches(site.Kind);
            var mix = TrafficModel.Mix(site.Kind);
            var peak = TrafficModel.PeakHourVolume(site.Kind);
            var siteSensors = sensors.Where(s => s.Site == site).ToList();

            // Stable directional split for this site.
            var approachWeight = approaches.Select(_ => 0.6 + rng.NextDouble() * 0.8).ToArray();
            var weightSum = approachWeight.Sum();
            for (int i = 0; i < approachWeight.Length; i++) approachWeight[i] /= weightSum;

            var siteStartUtc = site.Name == LongHistorySite
                ? endUtc.AddDays(-LongHistoryDays)
                : startUtc;

            bool officeProfile = site.Name.Contains("Center", StringComparison.OrdinalIgnoreCase);
            var intervention = InterventionBySite.GetValueOrDefault(site.Name);

            // Periods this site was not measuring. The rows must agree with the
            // outage record, or the product would be reporting a gap that the
            // data does not have and every check built on it would be testing
            // nothing.
            var dark = Outages
                .Where(o => o.SiteName == site.Name)
                .Select(o => (From: endUtc.AddHours(-o.FromHoursAgo),
                              To: o.ToHoursAgo is double h ? endUtc.AddHours(-h) : endUtc))
                .ToArray();

            for (var t = siteStartUtc; t < endUtc; t = t.AddMinutes(15))
            {
                // Down means down: no counts, no occupancy, no impressions and no
                // conflicts. A conflict the camera could not have seen is the
                // worst row of all, because it would survive as evidence.
                if (dark.Any(d => t >= d.From && t < d.To)) continue;

                var local = SiteClock.ToLocal(t);
                var day = DateOnly.FromDateTime(local);
                bool wet = TrafficModel.IsWetDay(day);
                bool night = local.Hour >= 21 || local.Hour < 6;

                double hourFactor = TrafficModel.HourFactor(local);
                double noise = 0.86 + rng.NextDouble() * 0.28;
                double demand = hourFactor * noise;

                // Before/after intervention effects, from the same specification the
                // studies are built from.
                double carMod = 1.0, bikeMod = 1.0, pedMod = 1.0, speedMod = 1.0;
                if (intervention is { } spec && t >= endUtc.AddDays(-spec.DaysAgo))
                {
                    carMod = spec.CarMod; bikeMod = spec.BikeMod;
                    pedMod = spec.PedMod; speedMod = spec.SpeedMod;
                }

                // An unannounced diversion: a bridge closure elsewhere pushed
                // traffic onto this county road twelve days ago. Nobody told the
                // data team, no study records it, and it is the case the change
                // watch exists to catch — a site the customer was not looking at,
                // moving on its own. Without one in the seed the page can only
                // demonstrate that it stays quiet.
                if (site.Name == "SR-22 @ Cordon Rd" && t >= endUtc.AddDays(-12))
                {
                    carMod *= 1.22;
                    speedMod *= 0.93;   // more traffic on the same road is slower traffic
                }

                double quarterVolume = peak * demand / 4.0;

                if (site.Kind == SiteKind.ParkingLot)
                {
                    // Parking sites report occupancy rather than through-volume.
                    double share = TrafficModel.ParkingOccupancyCurve(local, officeProfile);
                    share = Math.Clamp(share * (0.94 + rng.NextDouble() * 0.12), 0.02, 0.99);
                    int occupied = (int)Math.Round((site.Capacity ?? 100) * share);
                    occ.Cmd.Parameters["$s"].Value = site.Id;
                    occ.Cmd.Parameters["$t"].Value = t;
                    occ.Cmd.Parameters["$c"].Value = site.Capacity ?? 100;
                    occ.Cmd.Parameters["$o"].Value = occupied;
                    occ.Cmd.ExecuteNonQuery();
                    rowCount++;
                }

                int vehiclePassages = 0, busPassages = 0, pedPassages = 0;

                foreach (var (cls, share) in mix)
                {
                    double mod = cls switch
                    {
                        RoadUserClass.Car or RoadUserClass.Truck => carMod,
                        RoadUserClass.Bicycle or RoadUserClass.Scooter => bikeMod,
                        RoadUserClass.Pedestrian => pedMod,
                        _ => 1.0
                    };
                    double classVolume = quarterVolume * share * mod * TrafficModel.WeatherFactor(cls, wet);
                    if (classVolume < 0.05) continue;

                    for (int a = 0; a < approaches.Length; a++)
                    {
                        double v = classVolume * approachWeight[a] * (0.85 + rng.NextDouble() * 0.3);
                        int count = (int)Math.Round(v);
                        if (count <= 0) continue;

                        double speed = TrafficModel.SpeedAt(site.Kind, demand, cls, rng) * speedMod;
                        int sensorId = siteSensors[a % siteSensors.Count].Id;

                        counts.Cmd.Parameters["$s"].Value = site.Id;
                        counts.Cmd.Parameters["$n"].Value = sensorId;
                        counts.Cmd.Parameters["$t"].Value = t;
                        counts.Cmd.Parameters["$c"].Value = (int)cls;
                        counts.Cmd.Parameters["$a"].Value = (int)approaches[a];
                        counts.Cmd.Parameters["$v"].Value = count;
                        counts.Cmd.Parameters["$sp"].Value = Math.Round(speed, 1);
                        counts.Cmd.ExecuteNonQuery();
                        rowCount++;

                        if (cls == RoadUserClass.Bus) busPassages += count;
                        else if (cls == RoadUserClass.Pedestrian) pedPassages += count;
                        else vehiclePassages += count;

                        // Turning movements for intersections, recent window only.
                        if (site.Kind == SiteKind.Intersection && cls == RoadUserClass.Car
                            && t >= endUtc.AddDays(-TurningDays))
                        {
                            WriteTurns(turns, site.Id, t, approaches[a], count, rng);
                            rowCount += 4;
                        }
                    }
                }

                if (site.Kind == SiteKind.AdScreen && (vehiclePassages + pedPassages) > 0)
                {
                    double impressions =
                        vehiclePassages * TrafficModel.OccupancyFactor(RoadUserClass.Car) +
                        busPassages * TrafficModel.OccupancyFactor(RoadUserClass.Bus) +
                        pedPassages;
                    imps.Cmd.Parameters["$s"].Value = site.Id;
                    imps.Cmd.Parameters["$t"].Value = t;
                    imps.Cmd.Parameters["$v"].Value = vehiclePassages;
                    imps.Cmd.Parameters["$b"].Value = busPassages;
                    imps.Cmd.Parameters["$p"].Value = pedPassages;
                    imps.Cmd.Parameters["$i"].Value = Math.Round(impressions, 1);
                    imps.Cmd.Parameters["$d"].Value = Math.Round(3.4 + rng.NextDouble() * 2.6, 2);
                    imps.Cmd.ExecuteNonQuery();
                    rowCount++;
                }

                // Surrogate safety events: rare, exposure-driven, worse at night and in the wet.
                if (site.Kind is SiteKind.Intersection or SiteKind.Corridor or SiteKind.WorkZone)
                {
                    double rate = 0.0022 * demand * (night ? 1.9 : 1.0) * (wet ? 1.45 : 1.0);
                    if (intervention is { } sp2 && t >= endUtc.AddDays(-sp2.DaysAgo))
                        rate *= sp2.ConflictMod;   // the intervention works
                    if (rng.NextDouble() < rate)
                    {
                        WriteSafetyEvent(safety, site, t, night, wet, rng);
                        rowCount++;
                    }
                }
            }

            if (site.Kind == SiteKind.ParkingLot)
                rowCount += WriteParkingSessions(park, site, endUtc, officeProfile, rng);

            logger.LogInformation("Gatevio: backfilled {Site} ({Rows:N0} rows so far)", site.Name, rowCount);
        }

        tx.Commit();

        counts.Dispose(); turns.Dispose(); occ.Dispose();
        imps.Dispose(); safety.Dispose(); park.Dispose();

        return rowCount;
    }

    static void WriteTurns(Prepared turns, int siteId, DateTime t, Approach a, int approachVolume, Random rng)
    {
        Span<double> split = [0.22, 0.615, 0.152, 0.013];   // left / through / right / u-turn
        for (int m = 0; m < 4; m++)
        {
            int v = (int)Math.Round(approachVolume * split[m] * (0.9 + rng.NextDouble() * 0.2));
            turns.Cmd.Parameters["$s"].Value = siteId;
            turns.Cmd.Parameters["$t"].Value = t;
            turns.Cmd.Parameters["$a"].Value = (int)a;
            turns.Cmd.Parameters["$m"].Value = m;
            turns.Cmd.Parameters["$v"].Value = v;
            turns.Cmd.ExecuteNonQuery();
        }
    }

    static void WriteSafetyEvent(Prepared safety, Site site, DateTime t, bool night, bool wet, Random rng)
    {
        // Conflict type depends on what else uses the site.
        SafetyEventKind kind;
        RoadUserClass partyB;
        double roll = rng.NextDouble();
        if (site.Kind == SiteKind.Intersection && roll < 0.30)
        { kind = SafetyEventKind.VehiclePedestrianConflict; partyB = RoadUserClass.Pedestrian; }
        else if (site.Kind == SiteKind.Intersection && roll < 0.47)
        { kind = SafetyEventKind.VehicleCyclistConflict; partyB = RoadUserClass.Bicycle; }
        else if (roll < 0.57)
        { kind = SafetyEventKind.HardBraking; partyB = RoadUserClass.Car; }
        else if (roll < 0.62)
        { kind = SafetyEventKind.WrongWayMovement; partyB = RoadUserClass.Car; }
        else
        { kind = SafetyEventKind.VehicleVehicleConflict; partyB = RoadUserClass.Car; }

        // PET: lower is more dangerous. Pedestrian/cyclist conflicts skew lower.
        double pet = kind is SafetyEventKind.VehiclePedestrianConflict or SafetyEventKind.VehicleCyclistConflict
            ? 0.4 + rng.NextDouble() * 1.9
            : 0.7 + rng.NextDouble() * 2.6;
        double ttc = Math.Max(0.3, pet * (0.7 + rng.NextDouble() * 0.5));
        int severity = pet switch { < 0.8 => 5, < 1.3 => 4, < 1.9 => 3, < 2.6 => 2, _ => 1 };

        safety.Cmd.Parameters["$s"].Value = site.Id;
        safety.Cmd.Parameters["$t"].Value = t.AddSeconds(rng.Next(0, 900));
        safety.Cmd.Parameters["$k"].Value = (int)kind;
        safety.Cmd.Parameters["$a"].Value = (int)RoadUserClass.Car;
        safety.Cmd.Parameters["$b"].Value = (int)partyB;
        safety.Cmd.Parameters["$pet"].Value = Math.Round(pet, 2);
        safety.Cmd.Parameters["$ttc"].Value = Math.Round(ttc, 2);
        safety.Cmd.Parameters["$sev"].Value = severity;
        safety.Cmd.Parameters["$n"].Value = night ? 1 : 0;
        safety.Cmd.Parameters["$w"].Value = wet ? 1 : 0;
        safety.Cmd.ExecuteNonQuery();
    }

    static long WriteParkingSessions(Prepared park, Site site, DateTime endUtc, bool officeProfile, Random rng)
    {
        long n = 0;
        int capacity = site.Capacity ?? 100;
        var start = endUtc.AddDays(-ParkingSessionDays);

        for (var d = start.Date; d < endUtc.Date; d = d.AddDays(1))
        {
            var localDay = SiteClock.ToLocal(d);
            bool weekend = localDay.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            int arrivals = (int)(capacity * (officeProfile ? (weekend ? 0.22 : 1.35) : (weekend ? 1.9 : 1.25)));

            for (int i = 0; i < arrivals; i++)
            {
                // Sample an arrival hour from the occupancy curve by rejection.
                double hour;
                int guard = 0;
                do { hour = rng.NextDouble() * 24; guard++; }
                while (TrafficModel.ParkingOccupancyCurve(localDay.Date.AddHours(hour), officeProfile) < rng.NextDouble()
                       && guard < 24);

                var enteredLocal = localDay.Date.AddHours(hour).AddMinutes(rng.Next(0, 60));
                bool tenant = rng.NextDouble() < (officeProfile ? 0.58 : 0.21);
                double stayHours = tenant
                    ? 7.5 + rng.NextDouble() * 2.4
                    : Math.Max(0.2, -1.4 * Math.Log(1 - rng.NextDouble()));

                var enteredUtc = SiteClock.ToUtc(enteredLocal);
                var exitedUtc = enteredUtc.AddHours(stayHours);

                // The token only has a job while the stay is open: it is how the
                // edge unit matches a departure to an arrival. Once both times
                // are recorded nothing reads it again, so a closed stay is written
                // without one.
                //
                // Stays older than a week keep theirs, standing in for rows
                // written before that was understood. Clearing them is what the
                // data-protection page's purge is for, and a demo in which the
                // check never fires would not show that it works.
                var closed = exitedUtc <= endUtc;
                var legacy = enteredUtc < endUtc.AddDays(-7);
                var token = closed && !legacy
                    ? ""
                    : $"vt_{Convert.ToHexString(BitConverter.GetBytes(rng.NextInt64()))[..12].ToLowerInvariant()}";

                park.Cmd.Parameters["$s"].Value = site.Id;
                // Salted rotating token. Deliberately not derived from a plate.
                park.Cmd.Parameters["$k"].Value = token;
                park.Cmd.Parameters["$e"].Value = enteredUtc;
                park.Cmd.Parameters["$x"].Value = exitedUtc > endUtc ? DBNull.Value : exitedUtc;
                park.Cmd.Parameters["$t"].Value = tenant ? 1 : 0;
                park.Cmd.ExecuteNonQuery();
                n++;
            }
        }
        return n;
    }

    // -----------------------------------------------------------------------

    sealed class Prepared : IDisposable
    {
        public required SqliteCommand Cmd { get; init; }
        public void Dispose() => Cmd.Dispose();
    }

    static Prepared Prepare(SqliteConnection conn, SqliteTransaction tx, string sql, params string[] names)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var n in names) cmd.Parameters.Add(new SqliteParameter(n, null));
        cmd.Prepare();
        return new Prepared { Cmd = cmd };
    }
}
