namespace Gatevio.Web.Data;

// ---------------------------------------------------------------------------
// Gatevio domain model.
//
// DESIGN RULE #1 — Gatevio never stores a license plate.
// The MachineCanSee edge unit reads plates only where the GateGuardX access
// product needs them. Gatevio receives anonymous, classified counts. Parking
// dwell/turnover needs vehicle continuity, so the edge sends a salted,
// rotating token (VehicleToken) that cannot be reversed to a plate.
//
// DESIGN RULE #2 — No enforcement. There is no violation, citation, fine,
// penalty or payment entity anywhere in this model, by design.
// ---------------------------------------------------------------------------

public enum CustomerKind
{
    City, County, StateDot, Mpo, Consultancy, MediaOwner, RealEstate, ParkingOperator
}

public enum SiteKind
{
    Intersection, Corridor, Trail, ParkingLot, AdScreen, WorkZone
}

public enum SensorStatus { Online, Degraded, Offline, Maintenance }

/// <summary>Road user classes the edge model distinguishes.</summary>
public enum RoadUserClass
{
    Car, Truck, Bus, Motorcycle, Bicycle, Pedestrian, Scooter
}

public enum Approach { North, East, South, West }

public enum TurnMovement { Left, Through, Right, UTurn }

/// <summary>Surrogate-safety observations. Observational only — never a violation.</summary>
public enum SafetyEventKind
{
    VehicleVehicleConflict,
    VehiclePedestrianConflict,
    VehicleCyclistConflict,
    WrongWayMovement,
    HardBraking
}

/// <summary>Product lines from the Gatevio strategy (A = public sector, B = commercial).</summary>
public enum Product
{
    A1_ContinuousCounts,
    A2_SafetyAnalytics,
    A3_ActiveModes,
    A4_BeforeAfter,
    B1_AudienceMeasurement,
    B2_ParkingAnalytics
}

public enum ReportKind
{
    CountSummary, TurningMovement, ActiveModes, BeforeAfter, SafetyRanking, Audience, ParkingUtilisation
}

// --- organisations ---------------------------------------------------------

public class Customer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public CustomerKind Kind { get; set; }
    public string ContactName { get; set; } = "";
    public string ContactEmail { get; set; } = "";
    public string Region { get; set; } = "";
    /// <summary>Grant programme the public-sector purchase is funded from, if any.</summary>
    public string? FundingProgramme { get; set; }
    public DateTime CreatedOn { get; set; }
    public bool IsActive { get; set; } = true;

    public List<Site> Sites { get; set; } = new();
    public List<Subscription> Subscriptions { get; set; } = new();
}

// --- physical estate -------------------------------------------------------

public class Site
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }

    public string Name { get; set; } = "";
    public SiteKind Kind { get; set; }
    public string Address { get; set; } = "";
    public string City { get; set; } = "";
    public double Latitude { get; set; }
    public double Longitude { get; set; }

    /// <summary>Parking only: total stalls.</summary>
    public int? Capacity { get; set; }
    /// <summary>Ad screen only: direction traffic faces the screen from.</summary>
    public string? ScreenFacing { get; set; }
    /// <summary>Posted speed limit in km/h, used to flag speeding-prone geometry (analysis only).</summary>
    public int? SpeedLimitKph { get; set; }

    /// <summary>Set when the site is part of a before/after study.</summary>
    // When a change to this street is evaluated, the dates and the comparison
    // live on a Study, not here: a study is defined by its washout and its
    // control as much as by the date, and two records of the same date would
    // eventually disagree.

    public DateTime CommissionedOn { get; set; }
    public bool IsActive { get; set; } = true;

    public List<Sensor> Sensors { get; set; } = new();
}

public class Sensor
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public string Serial { get; set; } = "";
    public string Model { get; set; } = "MCS-EdgeVision 2";
    public SensorStatus Status { get; set; }
    public DateTime InstalledOn { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public string FirmwareVersion { get; set; } = "";

    /// <summary>How long the unit can keep counting with no backhaul (MCS offline buffer).</summary>
    public int OfflineBufferHours { get; set; } = 72;
    /// <summary>Buckets held on device, not yet synced.</summary>
    public int PendingSyncBuckets { get; set; }
    public double Uptime30Day { get; set; } = 1.0;
}

// --- measurements ----------------------------------------------------------

/// <summary>Classified volume for one 15-minute bucket, one class, one approach.</summary>
public class CountBucket
{
    public long Id { get; set; }
    public int SiteId { get; set; }
    public int SensorId { get; set; }
    public DateTime BucketStartUtc { get; set; }
    public RoadUserClass Class { get; set; }
    public Approach Approach { get; set; }
    public int Count { get; set; }
    public double AvgSpeedKph { get; set; }
}

/// <summary>Turning movement counts, the classic traffic-engineering deliverable.</summary>
public class TurningCount
{
    public long Id { get; set; }
    public int SiteId { get; set; }
    public DateTime BucketStartUtc { get; set; }
    public Approach Approach { get; set; }
    public TurnMovement Movement { get; set; }
    public int Count { get; set; }
}

public class OccupancySample
{
    public long Id { get; set; }
    public int SiteId { get; set; }
    public DateTime CapturedUtc { get; set; }
    public int Capacity { get; set; }
    public int Occupied { get; set; }
}

/// <summary>Parking stay. VehicleToken is a salted rotating hash — never a plate.</summary>
public class ParkingSession
{
    public long Id { get; set; }
    public int SiteId { get; set; }
    public string VehicleToken { get; set; } = "";
    public DateTime EnteredUtc { get; set; }
    public DateTime? ExitedUtc { get; set; }
    public bool IsTenant { get; set; }
}

/// <summary>Out-of-home audience: real passages converted to verified impressions.</summary>
public class ImpressionBucket
{
    public long Id { get; set; }
    public int SiteId { get; set; }
    public DateTime BucketStartUtc { get; set; }
    public int VehiclePassages { get; set; }
    public int BusPassages { get; set; }
    public int PedestrianPassages { get; set; }
    /// <summary>Vehicles x occupancy factor (1.9 car / 7.0 bus) + pedestrians.</summary>
    public double Impressions { get; set; }
    public double AvgDwellSeconds { get; set; }
}

/// <summary>Surrogate safety event (near miss). Carries no identity of any road user.</summary>
public class SafetyEvent
{
    public long Id { get; set; }
    public int SiteId { get; set; }
    public DateTime OccurredUtc { get; set; }
    public SafetyEventKind Kind { get; set; }
    public RoadUserClass PartyA { get; set; }
    public RoadUserClass PartyB { get; set; }
    /// <summary>Post-encroachment time, seconds. Lower is more severe.</summary>
    public double PetSeconds { get; set; }
    /// <summary>Time to collision at closest approach, seconds.</summary>
    public double TtcSeconds { get; set; }
    /// <summary>1 = low, 5 = critical.</summary>
    public int Severity { get; set; }
    public bool AtNight { get; set; }
    public bool WetSurface { get; set; }
}

// --- commercial ------------------------------------------------------------

public class Subscription
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }
    public int? SiteId { get; set; }

    public Product Product { get; set; }
    /// <summary>Billable units: sensors, screens or parking lots.</summary>
    public int Units { get; set; } = 1;
    public decimal AnnualUnitPriceUsd { get; set; }
    public DateTime StartsOn { get; set; }
    public int TermYears { get; set; } = 3;
    public bool IsActive { get; set; } = true;

    public decimal AnnualValueUsd => Units * AnnualUnitPriceUsd;
}

public class ApiKey
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }
    public string Label { get; set; } = "";
    public string Key { get; set; } = "";
    public DateTime CreatedOn { get; set; }
    public DateTime? LastUsedUtc { get; set; }
    public long CallCount { get; set; }
    public bool IsActive { get; set; } = true;
}

public class ReportRun
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public int? SiteId { get; set; }
    public ReportKind Kind { get; set; }
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }
    public DateTime GeneratedUtc { get; set; }
    public string Summary { get; set; } = "";
}

// --- camera sources --------------------------------------------------------

/// <summary>
/// The things this product sells off a camera, and therefore the things a
/// customer can ask a pilot to produce. Each is assessed separately, because a
/// camera good enough to count vehicles is routinely not good enough to tell
/// walking from cycling.
///
/// It lives here rather than beside the assessment logic because it is shared
/// vocabulary: the camera assessment states what a source can carry and a pilot
/// goal states what the customer wants, in the same terms. That is what lets
/// feasibility be decided mechanically instead of promised in a meeting.
/// </summary>
public enum CameraOutput
{
    VolumeCounts, ClassSplit, ActiveModes, SpeedProfile, TurningMovements, ConflictAnalysis
}

/// <summary>How the camera sees the scene. Geometry decides what can be measured.</summary>
public enum CameraView
{
    /// <summary>Looking down from a mast or building. Least occlusion.</summary>
    Overhead,
    /// <summary>The usual traffic-camera angle: elevated and looking along the road.</summary>
    Oblique,
    /// <summary>Near eye level. Road users hide behind each other.</summary>
    StreetLevel
}

public enum CameraSourceStatus
{
    /// <summary>Registered, not yet assessed.</summary>
    Proposed,
    /// <summary>Assessed and usable; not yet processing.</summary>
    Approved,
    /// <summary>Producing measurements.</summary>
    Processing,
    /// <summary>Assessed and not usable for anything this product sells.</summary>
    Rejected
}

/// <summary>
/// An existing camera the customer already owns, offered to Gatevio as a source
/// of measurements.
///
/// This is the software-first model: no Gatevio hardware on the street, so no
/// unit to manufacture, certify, ship or stock. What it costs instead is control
/// over the input. A camera chosen years ago to let a person watch a junction is
/// often a poor instrument for counting — it pans, or it cannot resolve a cyclist,
/// or it sees nothing after dark. The product's job is to say which, before anyone
/// signs anything.
/// </summary>
public class CameraSource
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }

    /// <summary>Set once the camera is feeding a measurement site.</summary>
    public int? SiteId { get; set; }
    public Site? Site { get; set; }

    public string Label { get; set; } = "";
    public string Location { get; set; } = "";
    /// <summary>Who operates the camera — often not the buyer of the analytics.</summary>
    public string Operator { get; set; } = "";

    public int WidthPx { get; set; }
    public int HeightPx { get; set; }
    public double Fps { get; set; }
    public string Codec { get; set; } = "";

    /// <summary>
    /// Width of the road scene the camera has to cover, in metres. Together with
    /// the sensor width this gives pixels per metre, which is what actually
    /// decides whether a cyclist can be told from a pedestrian.
    /// </summary>
    public double SceneWidthM { get; set; }

    public CameraView View { get; set; }
    /// <summary>
    /// A camera that pans, tilts or zooms cannot hold a counting line: the moment
    /// an operator moves it, the geometry the counts depend on is gone.
    /// </summary>
    public bool IsPtz { get; set; }
    /// <summary>Whether the scene is lit, or the camera has usable infrared, after dark.</summary>
    public bool NightCapable { get; set; }

    public CameraSourceStatus Status { get; set; }
    public string Note { get; set; } = "";
    public DateTime RegisteredUtc { get; set; }

    /// <summary>Pixels across one metre of scene. The single most useful number here.</summary>
    public double PixelsPerMetre => SceneWidthM > 0 ? WidthPx / SceneWidthM : 0;
}

// --- models ----------------------------------------------------------------

/// <summary>What the weights may legally be used for. A procurement question, not a technical one.</summary>
public enum LicenceStanding
{
    /// <summary>Reviewed, and clear for sale to a customer.</summary>
    Cleared,
    /// <summary>Usable, but with an obligation attached that the buyer must be told about.</summary>
    Conditional,
    /// <summary>Cannot ship to a paying customer as things stand.</summary>
    Blocked,
    /// <summary>Nobody has looked yet. Treated as blocked until someone has.</summary>
    Unreviewed
}

/// <summary>
/// One released version of the vision model, with where its weights came from
/// and what they may be used for.
///
/// Two separate reasons this has to be a first-class record rather than a note
/// in a deployment script:
///
/// First, measurement. Every accuracy figure this product publishes was measured
/// against one specific version. A site running a version that has never been
/// validated has no accuracy figure, whatever the page used to say — and a
/// before/after comparison that spans a model change is measuring the model, not
/// the street.
///
/// Second, procurement. A public authority buying software asks what the model
/// is, where the weights came from and what licence governs them. The common
/// object detectors ship under AGPL-3.0, whose network-use clause is a genuine
/// obstacle to selling a hosted service, and "we'll check" is not an answer that
/// survives a tender.
/// </summary>
public class ModelVersion
{
    public int Id { get; set; }

    /// <summary>Version string as it appears in the inference logs.</summary>
    public string Name { get; set; } = "";
    public string Purpose { get; set; } = "";

    public DateTime ReleasedUtc { get; set; }
    public DateTime? RetiredUtc { get; set; }

    /// <summary>Where the weights came from, honestly: trained, fine-tuned, or taken as-is.</summary>
    public string WeightsOrigin { get; set; } = "";
    public string TrainingData { get; set; } = "";

    public string Licence { get; set; } = "";
    public LicenceStanding Standing { get; set; }
    public string LicenceNote { get; set; } = "";

    /// <summary>What changed against the version before, in terms a customer can read.</summary>
    public string Changes { get; set; } = "";

    public bool IsRetired => RetiredUtc is not null;
}

/// <summary>
/// Which model version was running at a site, and when. The history is kept
/// rather than overwritten, because a number measured last March was measured by
/// whatever was running last March.
/// </summary>
public class ModelDeployment
{
    public int Id { get; set; }

    public int ModelVersionId { get; set; }
    public ModelVersion? ModelVersion { get; set; }

    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public DateTime FromUtc { get; set; }
    /// <summary>Null while it is still the version in service.</summary>
    public DateTime? ToUtc { get; set; }

    public string Note { get; set; } = "";

    public bool IsCurrent => ToUtc is null;
}

// --- pilots ----------------------------------------------------------------

/// <summary>Where a paid evaluation has got to.</summary>
public enum PilotStage
{
    Enquiry, EstateReview, FootageReceived, Processing, Validation, Findings, Decided
}

public enum PilotOutcome
{
    Open,
    Converted,
    Declined,
    /// <summary>
    /// Stopped by us, not by them. A pilot whose cameras cannot carry what the
    /// customer asked to measure is refused before money changes hands — taking
    /// the fee and discovering it afterwards sells a failure and costs the
    /// reference that the fee was really for.
    /// </summary>
    NotFeasible
}

/// <summary>
/// A paid evaluation on a customer's own cameras, before any subscription.
///
/// This is the shape the market actually buys in: a few thousand euros and six
/// to ten weeks to find out whether the existing estate can produce the numbers
/// the authority needs, with the accuracy stated. It is also the only point in
/// the relationship where saying no is cheap, which is why the feasibility check
/// lives here rather than in a post-sale support ticket.
/// </summary>
public class Pilot
{
    public int Id { get; set; }
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }

    public string Title { get; set; } = "";
    public string Contact { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime? DecisionDueUtc { get; set; }

    public PilotStage Stage { get; set; }
    public PilotOutcome Outcome { get; set; }

    /// <summary>Agreed fee in euros. The market range is roughly 2,000–5,000.</summary>
    public decimal FeeEur { get; set; }
    public string Note { get; set; } = "";

    public List<PilotGoal> Goals { get; set; } = new();
}

/// <summary>
/// One thing the customer wants to know, expressed in the same vocabulary the
/// camera assessment uses. That shared vocabulary is what lets feasibility be
/// decided mechanically instead of being promised in a meeting.
/// </summary>
public class PilotGoal
{
    public int Id { get; set; }
    public int PilotId { get; set; }
    public Pilot? Pilot { get; set; }

    public CameraOutput Output { get; set; }
    public string Description { get; set; } = "";

    /// <summary>Where it must be measured, when the customer has named a site.</summary>
    public int? SiteId { get; set; }
    public Site? Site { get; set; }

    /// <summary>
    /// The one camera this goal has to be met from, when the customer named a
    /// place that is not a site yet.
    ///
    /// Most pilot locations are not sites: the whole point of a pilot is that
    /// nothing has been set up there. Without this, a goal pinned to a weak feed
    /// would be assessed against the customer's best camera somewhere else and
    /// come back deliverable — which is exactly the promise a pilot exists to
    /// avoid making.
    /// </summary>
    public int? CameraSourceId { get; set; }
    public CameraSource? CameraSource { get; set; }
}

// --- before/after studies --------------------------------------------------

/// <summary>
/// A before/after evaluation of one change to the street.
///
/// This is a first-class record rather than two dates on a site because a
/// credible study is defined by what it excludes and what it compares against,
/// not just by when the work happened: the settling-in period that must be
/// thrown away, and the untreated site that absorbs everything else that
/// changed in the same weeks — weather, fuel prices, school terms, a diversion
/// three streets over.
///
/// A study with no control site is still produced, and still says so loudly.
/// A naive before/after is what most of this market ships; the product's claim
/// is to label it, not to hide it.
/// </summary>
public class Study
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public string Title { get; set; } = "";
    /// <summary>What was physically changed on the street.</summary>
    public string Intervention { get; set; } = "";
    public DateTime InterventionUtc { get; set; }

    /// <summary>
    /// Days on each side of the intervention that are excluded from both
    /// windows: construction, and the weeks where people have not yet changed
    /// their habits. Counting them would dilute whatever effect exists.
    /// </summary>
    public int WashoutDays { get; set; } = 3;

    /// <summary>Length of each window, in days. The two windows are equal by construction.</summary>
    public int WindowDays { get; set; } = 14;

    /// <summary>
    /// A comparable site that did NOT receive the intervention. Optional, and
    /// its absence is reported rather than assumed away.
    /// </summary>
    public int? ControlSiteId { get; set; }
    public Site? ControlSite { get; set; }
    /// <summary>Why this control was chosen — a buyer is entitled to challenge it.</summary>
    public string ControlRationale { get; set; } = "";

    public DateTime CreatedUtc { get; set; }

    public bool HasControl => ControlSiteId is not null;
}

// --- validation ------------------------------------------------------------

/// <summary>How the ground truth for a validation run was produced.</summary>
public enum GroundTruthMethod
{
    /// <summary>A person watched the recorded video and counted by hand.</summary>
    ManualVideoReview,
    /// <summary>A person stood at the site and counted.</summary>
    FieldObserver,
    /// <summary>A second, independent instrument counted the same period.</summary>
    ParallelInstrument
}

/// <summary>
/// A window at one site for which an independent, human-produced count exists,
/// so that what Gatevio measured can be checked against it.
///
/// This is the point of the whole validation feature: every accuracy figure the
/// product shows must be traceable to one of these, and a site with none of them
/// is reported as unvalidated rather than given a borrowed number.
/// </summary>
public class ValidationRun
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }

    public GroundTruthMethod Method { get; set; }
    /// <summary>Who produced the ground truth. Named so a buyer can ask them.</summary>
    public string Observer { get; set; } = "";

    /// <summary>
    /// The model version this run measured. An accuracy figure belongs to one
    /// version of one model and to nothing else: carried across a retrain it
    /// stops being evidence and becomes a claim.
    /// </summary>
    public int? ModelVersionId { get; set; }
    public ModelVersion? ModelVersion { get; set; }

    public string Note { get; set; } = "";
    public DateTime CreatedUtc { get; set; }

    public List<ValidationCount> Counts { get; set; } = new();

    public double DurationHours => (ToUtc - FromUtc).TotalHours;
}

/// <summary>Ground truth and measured total for one road-user class over one run.</summary>
public class ValidationCount
{
    public long Id { get; set; }
    public int ValidationRunId { get; set; }
    public ValidationRun? Run { get; set; }

    public RoadUserClass Class { get; set; }
    /// <summary>What the independent count found.</summary>
    public int GroundTruth { get; set; }
    /// <summary>What Gatevio reported for the same window and class.</summary>
    public int Measured { get; set; }

    /// <summary>
    /// Signed relative error. Positive means Gatevio counted more than the
    /// observer did. Undefined when the observer counted nothing — a class that
    /// never appeared cannot say anything about accuracy, so it is excluded
    /// rather than scored as perfect.
    /// </summary>
    public double? RelativeError =>
        GroundTruth > 0 ? (Measured - GroundTruth) / (double)GroundTruth : null;
}

// --- access ----------------------------------------------------------------

public enum UserRole
{
    /// <summary>Gatevio staff. Sees every customer — the only role that may.</summary>
    Operator,
    /// <summary>Belongs to exactly one customer and sees only that customer's sites.</summary>
    CustomerUser
}

/// <summary>
/// A person who can sign in.
///
/// Tenancy rule: a CustomerUser's <see cref="CustomerId"/> is the ONLY thing that
/// decides what they can see. It is never taken from a route, a query string or a
/// form field — always from the signed-in principal — so a customer cannot reach
/// another customer's data by editing a URL.
/// </summary>
public class AppUser
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";

    /// <summary>PBKDF2-SHA256 derived key, base64.</summary>
    public string PasswordHash { get; set; } = "";
    /// <summary>Per-user random salt, base64.</summary>
    public string PasswordSalt { get; set; } = "";

    public UserRole Role { get; set; } = UserRole.CustomerUser;

    /// <summary>Null for an Operator; required for a CustomerUser.</summary>
    public int? CustomerId { get; set; }
    public Customer? Customer { get; set; }

    public bool IsActive { get; set; } = true;
    public DateTime CreatedUtc { get; set; }
    public DateTime? LastLoginUtc { get; set; }
}

/// <summary>Why a site stopped reporting. Cause matters because it predicts bias.</summary>
public enum OutageCause
{
    PowerLoss,
    NetworkLoss,
    CameraFault,
    /// <summary>Lens blocked, fogged, iced or sprayed. The camera is up and seeing nothing useful.</summary>
    Obstruction,
    /// <summary>Planned. Still a gap in the record.</summary>
    Maintenance
}

/// <summary>
/// A period during which a site produced no usable measurement.
///
/// This exists because absence of rows is ambiguous and silence is not evidence.
/// A quiet trail writes no buckets at four in the morning because nobody walked
/// past, and a dead camera writes no buckets because it is dead. Inferring
/// outages from missing rows would confuse the two and would do it worst at
/// exactly the low-volume sites where a count matters most.
///
/// So the edge device reports its own gaps, and this table is the record. Every
/// daily total, rate and comparison in the product is computed against it rather
/// than against an assumption that the window was full.
/// </summary>
public class DataOutage
{
    public int Id { get; set; }

    public int SiteId { get; set; }
    public Site? Site { get; set; }

    public DateTime FromUtc { get; set; }
    /// <summary>Null while the site is still down.</summary>
    public DateTime? ToUtc { get; set; }

    public OutageCause Cause { get; set; }
    public string Note { get; set; } = "";
}
