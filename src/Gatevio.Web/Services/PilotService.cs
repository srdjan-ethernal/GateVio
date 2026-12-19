using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>Whether one thing the customer asked for can be produced from the cameras offered.</summary>
public enum GoalFeasibility
{
    /// <summary>At least one camera at the named place meets every threshold.</summary>
    Deliverable,

    /// <summary>Deliverable, but with a limit the customer has to be told about first.</summary>
    Qualified,

    /// <summary>No camera offered can carry it. The answer is no, before the invoice.</summary>
    NotDeliverable,

    /// <summary>Nothing has been offered to assess yet.</summary>
    Unknown
}

public record GoalAssessment(
    PilotGoal Goal,
    GoalFeasibility Feasibility,
    List<AssessedCamera> Candidates,
    AssessedCamera? Best,
    List<string> Reasons);

public record PilotView(
    Pilot Pilot,
    List<GoalAssessment> Goals,
    int CamerasOffered)
{
    public int Deliverable => Goals.Count(g => g.Feasibility is GoalFeasibility.Deliverable);
    public int Qualified => Goals.Count(g => g.Feasibility is GoalFeasibility.Qualified);
    public int Blocked => Goals.Count(g => g.Feasibility is GoalFeasibility.NotDeliverable);

    /// <summary>
    /// A pilot is worth running when the estate can carry something. It is worth
    /// refusing when it cannot carry anything, and worth a conversation when part
    /// of what was asked for is out of reach.
    /// </summary>
    public bool ShouldRefuse => Goals.Count > 0 && Blocked == Goals.Count;
    public bool NeedsConversation => Blocked > 0 && !ShouldRefuse;

    /// <summary>
    /// Where the outcome somebody recorded no longer agrees with what the cameras
    /// say, in the direction that costs money — or null when they agree.
    ///
    /// Both directions are worth knowing, but they are not equally expensive. A
    /// pilot refused on an estate that can in fact carry the work is revenue left
    /// on the table and a customer told the wrong thing. A pilot *sold* on an
    /// estate that cannot carry it is a commitment we cannot keep, which is the
    /// failure this whole feature exists to prevent — so it is stated first and
    /// in the stronger words.
    /// </summary>
    public string? OutcomeContradiction =>
        Pilot.Outcome == PilotOutcome.Converted && Blocked > 0
            ? $"This pilot was sold, but {Blocked} of {Goals.Count} goals cannot be produced "
            + "from the cameras offered. Either the scope was never narrowed or the estate "
            + "changed. Settle it before the first delivery date, not after."
      : Pilot.Outcome == PilotOutcome.NotFeasible && Blocked < Goals.Count
            ? $"This pilot was refused as undeliverable, but {Goals.Count - Blocked} of "
            + $"{Goals.Count} goals now assess as deliverable. Either a better camera has "
            + "been offered since, or the refusal was wrong and should be revisited."
      : null;
}

/// <summary>
/// Paid evaluations on a prospect's own cameras.
///
/// The research behind this product recommended selling through a short paid
/// trial — a few thousand euros, six to ten weeks, on CCTV the authority already
/// owns — because it removes the hardware from the first conversation and ends
/// in the reference that the next sale needs. The trap it also identified is
/// that most municipal cameras were bought so a person could watch a junction,
/// not so a machine could count one.
///
/// So the feasibility question is answered here, mechanically, from the camera
/// assessment and the customer's stated goals, before an invoice exists. A fee
/// taken for something the estate cannot produce buys a failed reference, which
/// is worth considerably less than nothing.
/// </summary>
public class PilotService(IDbContextFactory<GatevioDb> dbFactory, CameraService cameras)
{
    public async Task<List<PilotView>> GetAllAsync(int? customerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var pilots = await db.Pilots.AsNoTracking()
            .Include(p => p.Customer)
            .Include(p => p.Goals).ThenInclude(g => g.Site)
            .Include(p => p.Goals).ThenInclude(g => g.CameraSource)
            .Where(p => customerId == null || p.CustomerId == customerId)
            .OrderByDescending(p => p.StartedUtc)
            .ToListAsync();

        var views = new List<PilotView>();
        foreach (var p in pilots) views.Add(await AssessAsync(p));
        return views;
    }

    /// <summary>
    /// The tenant filter is inside the query, so another customer's pilot is not
    /// found rather than refused.
    /// </summary>
    public async Task<PilotView?> GetAsync(int id, int? customerId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var pilot = await db.Pilots.AsNoTracking()
            .Include(p => p.Customer)
            .Include(p => p.Goals).ThenInclude(g => g.Site)
            .Include(p => p.Goals).ThenInclude(g => g.CameraSource)
            .FirstOrDefaultAsync(p => p.Id == id
                                   && (customerId == null || p.CustomerId == customerId));

        return pilot is null ? null : await AssessAsync(pilot);
    }

    async Task<PilotView> AssessAsync(Pilot p)
    {
        // Assessed against the prospect's own estate, never the whole fleet: a
        // pilot is feasible only on the cameras this customer actually offered.
        var portfolio = await cameras.GetPortfolioAsync(p.CustomerId);

        var goals = p.Goals
            .OrderBy(g => g.Output)
            .Select(g => Assess(g, portfolio.Cameras))
            .ToList();

        return new PilotView(p, goals, portfolio.Total);
    }

    static GoalAssessment Assess(PilotGoal goal, List<AssessedCamera> estate)
    {
        // Narrowest binding wins. A goal pinned to one camera is judged on that
        // camera; one tied to a site, on the cameras there; one tied to neither,
        // on anything in the estate.
        var candidates =
            goal.CameraSourceId is int cid ? estate.Where(c => c.Camera.Id == cid).ToList()
          : goal.SiteId is int sid ? estate.Where(c => c.Camera.SiteId == sid).ToList()
          : estate;

        if (candidates.Count == 0)
        {
            var where =
                goal.CameraSourceId is not null
                    ? "The camera this goal names is not in the estate offered."
              : goal.SiteId is not null
                    ? $"No camera has been offered at {goal.Site?.Name ?? "the named site"}."
              : "No cameras have been offered for this pilot yet.";
            return new(goal, GoalFeasibility.Unknown, candidates, null, [where]);
        }

        var able = candidates.Where(c => c.Verdict.Supports(goal.Output)).ToList();

        if (able.Count == 0)
        {
            // Say why, per camera, rather than "not possible". The customer may
            // own a better camera they did not think to offer, and the reason is
            // what tells them which one to look for.
            var reasons = candidates
                .Select(c =>
                {
                    var v = c.Verdict.Outputs.FirstOrDefault(o => o.Output == goal.Output);
                    var why = v?.Blockers.FirstOrDefault() ?? "does not meet the threshold";
                    return $"{c.Camera.Label}: {why}";
                })
                .Take(6)
                .ToList();

            return new(goal, GoalFeasibility.NotDeliverable, candidates, null, reasons);
        }

        // Prefer the camera that can do the most: a pilot run on the best
        // available source is the fairest test of what the estate can do.
        var best = able.OrderByDescending(c => c.Verdict.SupportedCount)
                       .ThenByDescending(c => c.Camera.PixelsPerMetre)
                       .First();

        var qualifiers = best.Verdict.Qualifiers;
        return new(goal,
            qualifiers.Count > 0 ? GoalFeasibility.Qualified : GoalFeasibility.Deliverable,
            candidates, best, qualifiers);
    }

    public static string StageLabel(PilotStage s) => s switch
    {
        PilotStage.Enquiry => "Enquiry",
        PilotStage.EstateReview => "Estate review",
        PilotStage.FootageReceived => "Footage received",
        PilotStage.Processing => "Processing",
        PilotStage.Validation => "Validation",
        PilotStage.Findings => "Findings delivered",
        _ => "Decided"
    };

    public static string OutcomeLabel(PilotOutcome o) => o switch
    {
        PilotOutcome.Converted => "Converted",
        PilotOutcome.Declined => "Declined by customer",
        PilotOutcome.NotFeasible => "Refused — estate cannot deliver",
        _ => "Open"
    };

    public static string FeasibilityLabel(GoalFeasibility f) => f switch
    {
        GoalFeasibility.Deliverable => "Deliverable",
        GoalFeasibility.Qualified => "Deliverable, with limits",
        GoalFeasibility.NotDeliverable => "Not deliverable",
        _ => "Nothing offered yet"
    };
}
