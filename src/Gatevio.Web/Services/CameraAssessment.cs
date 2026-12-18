using Gatevio.Web.Data;

namespace Gatevio.Web.Services;

/// <summary>The things this product sells off a camera. Each is assessed separately.</summary>
public enum CameraOutput
{
    VolumeCounts, ClassSplit, ActiveModes, SpeedProfile, TurningMovements, ConflictAnalysis
}

public record OutputVerdict(CameraOutput Output, bool Supported, List<string> Blockers);

public record CameraVerdict(
    List<OutputVerdict> Outputs,
    List<string> Qualifiers,
    CameraSourceStatus Suggested,
    /// <summary>
    /// Blockers that apply to every output, so they can be stated once instead
    /// of six times. A camera that pans fails everything for one reason, and
    /// repeating that reason down a table buries the specific failures of the
    /// cameras that fail for several different ones.
    /// </summary>
    List<string> CommonBlockers)
{
    public int SupportedCount => Outputs.Count(o => o.Supported);
    public bool Usable => SupportedCount > 0;
    public bool Supports(CameraOutput o) => Outputs.First(x => x.Output == o).Supported;
}

/// <summary>
/// Decides what an existing camera can and cannot measure.
///
/// Running on the customer's own cameras is what removes the hardware from this
/// business, and the price of that is that the input was chosen by someone else,
/// usually so a person could watch a junction rather than so a machine could
/// count one. Most of those cameras are fine for watching and poor for counting.
///
/// Saying so before a contract is signed is not a limitation of the product, it
/// is the product: a city that is told which forty of its two hundred cameras
/// are worth processing has been given something no one else in this market
/// offers, and a vendor who finds out afterwards has sold a failure.
///
/// Every threshold here is stated rather than tuned, so a customer's own engineer
/// can disagree with a specific number instead of with a verdict.
/// </summary>
public static class CameraAssessment
{
    // Pixels per metre of scene. What matters is how many pixels land on the
    // thing being classified: a car is roughly 1.8 m wide, a person about 0.5 m,
    // so a camera that classifies vehicles comfortably can still be blind to the
    // difference between someone walking and someone cycling.
    public const double PpmVolume = 8;      // enough to detect and track a vehicle
    public const double PpmClass = 16;      // enough to separate vehicle types
    public const double PpmActiveModes = 25; // enough to separate people walking from cycling

    // Frames per second. Counting tolerates a low rate; anything timing-based
    // does not. Post-encroachment time is measured in tenths of a second, and
    // the research behind this product found PET shifting by 0.69 s on the
    // choice of reference point alone — a 5 fps feed cannot carry that claim.
    public const double FpsVolume = 8;
    public const double FpsSpeed = 12;
    public const double FpsConflict = 20;

    public static CameraVerdict Assess(CameraSource c)
    {
        var ppm = c.PixelsPerMetre;
        var outputs = new List<OutputVerdict>();

        void Add(CameraOutput output, params (bool Failed, string Reason)[] checks) =>
            outputs.Add(new OutputVerdict(
                output,
                Supported: !checks.Any(x => x.Failed),
                Blockers: checks.Where(x => x.Failed).Select(x => x.Reason).ToList()));

        // A camera that can be moved cannot hold a counting line. The moment an
        // operator pans it for something else, the geometry every count depends
        // on is gone, and nothing in the feed says that it happened.
        var ptz = (c.IsPtz,
            "Pan-tilt-zoom. The counting geometry is lost the moment an operator moves it, "
          + "and the feed gives no signal that it moved. Usable only if locked to a fixed preset.");

        Add(CameraOutput.VolumeCounts,
            ptz,
            (ppm < PpmVolume, $"{ppm:N1} px per metre of scene; {PpmVolume:N0} needed to track a vehicle."),
            (c.Fps < FpsVolume, $"{c.Fps:N0} fps; {FpsVolume:N0} needed to follow a vehicle between frames."));

        Add(CameraOutput.ClassSplit,
            ptz,
            (ppm < PpmClass, $"{ppm:N1} px per metre; {PpmClass:N0} needed to tell vehicle types apart."),
            (c.Fps < FpsVolume, $"{c.Fps:N0} fps is below the {FpsVolume:N0} fps tracking floor."));

        Add(CameraOutput.ActiveModes,
            ptz,
            (ppm < PpmActiveModes,
                $"{ppm:N1} px per metre. A person is about half a metre across, so {PpmActiveModes:N0} "
              + "is the floor for separating walking from cycling rather than guessing."),
            (c.Fps < FpsVolume, $"{c.Fps:N0} fps is below the {FpsVolume:N0} fps tracking floor."),
            (c.View == CameraView.StreetLevel,
                "Street-level view. People on foot disappear behind vehicles, and the undercount "
              + "is worst exactly when the footway is busy."));

        Add(CameraOutput.SpeedProfile,
            ptz,
            (c.Fps < FpsSpeed, $"{c.Fps:N0} fps; {FpsSpeed:N0} needed before a speed is more than a guess."),
            (ppm < PpmVolume, $"{ppm:N1} px per metre is below the {PpmVolume:N0} tracking floor."),
            (c.View == CameraView.StreetLevel,
                "Street-level view. Without a usable ground plane, distance per frame cannot be "
              + "recovered reliably."));

        Add(CameraOutput.TurningMovements,
            ptz,
            (c.View == CameraView.StreetLevel,
                "Street-level view cannot see all arms of the junction at once, which is what a "
              + "turning count requires."),
            (ppm < PpmClass, $"{ppm:N1} px per metre; {PpmClass:N0} needed to hold a track across the junction."),
            (c.Fps < FpsVolume, $"{c.Fps:N0} fps is below the {FpsVolume:N0} fps tracking floor."));

        Add(CameraOutput.ConflictAnalysis,
            ptz,
            (c.Fps < FpsConflict,
                $"{c.Fps:N0} fps. Post-encroachment time is measured in tenths of a second; "
              + $"{FpsConflict:N0} fps is the floor at which a PET figure is worth publishing."),
            (ppm < PpmClass, $"{ppm:N1} px per metre; {PpmClass:N0} needed to resolve who was involved."),
            (c.View == CameraView.StreetLevel,
                "Street-level view. Occlusion hides exactly the near-misses that matter."));

        // Qualifiers narrow what the supported outputs cover, without stopping them.
        var qualifiers = new List<string>();

        if (!c.NightCapable)
            qualifiers.Add("No usable image after dark. Everything this camera produces is "
                         + "daytime-only, and a daily total from it is not a daily total.");

        if (c.View == CameraView.Oblique && ppm < PpmActiveModes)
            qualifiers.Add("Oblique view at this resolution: road users far from the camera are "
                         + "counted less reliably than those near it, so a count is not uniform "
                         + "across the scene.");

        if (c.IsPtz)
            qualifiers.Add("If this camera is locked to a fixed preset and the lock is enforced, "
                         + "reassess it — the geometry objection goes away, and little else here does.");

        var suggested = outputs.Any(o => o.Supported)
            ? CameraSourceStatus.Approved
            : CameraSourceStatus.Rejected;

        var common = outputs[0].Blockers
            .Where(b => outputs.All(o => o.Blockers.Contains(b)))
            .ToList();

        return new CameraVerdict(outputs, qualifiers, suggested, common);
    }

    public static string Label(CameraOutput o) => o switch
    {
        CameraOutput.VolumeCounts => "Volume counts",
        CameraOutput.ClassSplit => "Vehicle classification",
        CameraOutput.ActiveModes => "Walking and cycling",
        CameraOutput.SpeedProfile => "Speed profile",
        CameraOutput.TurningMovements => "Turning movements",
        CameraOutput.ConflictAnalysis => "Conflict analysis",
        _ => o.ToString()
    };

    public static string ViewLabel(CameraView v) => v switch
    {
        CameraView.Overhead => "Overhead",
        CameraView.Oblique => "Oblique",
        CameraView.StreetLevel => "Street level",
        _ => v.ToString()
    };
}
