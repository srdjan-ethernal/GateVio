using Gatevio.Web.Data;

namespace Gatevio.Web.Components.Viz;

/// <summary>
/// Chart colour assignment.
///
/// Categorical hues are taken in FIXED slot order from the validated reference
/// palette — slot = (int)RoadUserClass + 1 — so a class keeps its colour no
/// matter which classes a filter leaves on screen. Never cycled, never
/// reassigned by rank.
///
/// Light-surface contrast is below 3:1 for the orange/aqua/yellow/magenta
/// slots, so every chart that uses them ships visible direct labels (the
/// "relief rule"). Status colours are reserved and never used as a series.
/// </summary>
public static class Palette
{
    // Categorical slots 1-8, light surface (#ffffff).
    public static readonly string[] Series =
    [
        "#257de0", // 1 blue
        "#f47230", // 2 orange
        "#00b894", // 3 aqua
        "#f2a600", // 4 yellow
        "#ee7fac", // 5 magenta
        "#008a17", // 6 green
        "#6a4ce2", // 7 violet
        "#ec4647"  // 8 red
    ];

    /// <summary>Stable colour for a road user class — follows the entity, not its rank.</summary>
    public static string For(RoadUserClass cls) => Series[(int)cls % Series.Length];

    // Sequential blue ramp (single hue, light -> dark).
    public static readonly string[] Blues =
    [
        "#cce3fd", "#b6d5f8", "#9dc8f7", "#84b9f3", "#6aabf1",
        "#519ced", "#338ced", "#257de0", "#2370cd", "#1b64be"
    ];

    public static string Sequential(double t)
    {
        t = Math.Clamp(t, 0, 1);
        // Ordinal floor: never lighter than step 250 so marks stay visible on white.
        int idx = 3 + (int)Math.Round(t * (Blues.Length - 1 - 3));
        return Blues[Math.Clamp(idx, 3, Blues.Length - 1)];
    }

    // Reserved status palette — always paired with an icon or label, never colour alone.
    public const string Good = "#0aac23";
    public const string Warning = "#fbb315";
    public const string Serious = "#f18a59";
    public const string Critical = "#dc3c3d";

    public static string Severity(int severity) => severity switch
    {
        >= 5 => Critical,
        4 => Serious,
        3 => Warning,
        _ => "#9c9c9c"
    };

    // Chart chrome.
    public const string Ink = "#191919";
    public const string InkSecondary = "#666666";
    public const string Grid = "#e7e7e7";
    public const string Baseline = "#c2c2c2";
    public const string Surface = "#ffffff";

    public static string Label(RoadUserClass cls) => cls switch
    {
        RoadUserClass.Car => "Cars",
        RoadUserClass.Truck => "Trucks",
        RoadUserClass.Bus => "Buses",
        RoadUserClass.Motorcycle => "Motorcycles",
        RoadUserClass.Bicycle => "Bicycles",
        RoadUserClass.Pedestrian => "Pedestrians",
        RoadUserClass.Scooter => "Scooters",
        _ => cls.ToString()
    };

    public static string Label(SiteKind kind) => kind switch
    {
        SiteKind.Intersection => "Intersection",
        SiteKind.Corridor => "Corridor",
        SiteKind.Trail => "Trail",
        SiteKind.ParkingLot => "Parking",
        SiteKind.AdScreen => "Ad screen",
        SiteKind.WorkZone => "Work zone",
        _ => kind.ToString()
    };

    public static string Label(SafetyEventKind kind) => kind switch
    {
        SafetyEventKind.VehicleVehicleConflict => "Vehicle / vehicle",
        SafetyEventKind.VehiclePedestrianConflict => "Vehicle / pedestrian",
        SafetyEventKind.VehicleCyclistConflict => "Vehicle / cyclist",
        SafetyEventKind.WrongWayMovement => "Wrong-way movement",
        SafetyEventKind.HardBraking => "Hard braking",
        _ => kind.ToString()
    };

    public static string Label(Product p) => p switch
    {
        Product.A1_ContinuousCounts => "A1 · Continuous counts",
        Product.A2_SafetyAnalytics => "A2 · Safety analytics",
        Product.A3_ActiveModes => "A3 · Active modes",
        Product.A4_BeforeAfter => "A4 · Before/after study",
        Product.B1_AudienceMeasurement => "B1 · Audience measurement",
        Product.B2_ParkingAnalytics => "B2 · Parking analytics",
        _ => p.ToString()
    };
}
