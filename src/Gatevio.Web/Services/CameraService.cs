using Gatevio.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

public record AssessedCamera(CameraSource Camera, CameraVerdict Verdict);

/// <summary>Fleet-level answer to "which of our cameras are worth processing?".</summary>
public record CameraPortfolio(
    List<AssessedCamera> Cameras,
    Dictionary<CameraOutput, int> SupportedByOutput)
{
    public int Total => Cameras.Count;
    public int Usable => Cameras.Count(c => c.Verdict.Usable);
    public int FullAnalytics => Cameras.Count(c => c.Verdict.SupportedCount == Enum.GetValues<CameraOutput>().Length);
    public int Rejected => Total - Usable;
    public int NightBlind => Cameras.Count(c => !c.Camera.NightCapable);
    public int Ptz => Cameras.Count(c => c.Camera.IsPtz);
}

public class CameraService(IDbContextFactory<GatevioDb> dbFactory)
{
    public async Task<CameraPortfolio> GetPortfolioAsync(int? customerId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var cameras = await db.CameraSources.AsNoTracking()
            .Include(c => c.Site).Include(c => c.Customer)
            .Where(c => customerId == null || c.CustomerId == customerId)
            .OrderBy(c => c.Label)
            .ToListAsync();

        var assessed = cameras.Select(c => new AssessedCamera(c, CameraAssessment.Assess(c))).ToList();

        var byOutput = Enum.GetValues<CameraOutput>()
            .ToDictionary(o => o, o => assessed.Count(a => a.Verdict.Supports(o)));

        return new CameraPortfolio(assessed, byOutput);
    }

    /// <summary>
    /// One camera, or null when it does not exist or belongs to another customer.
    /// The filter sits inside the query so the two cases are indistinguishable.
    /// </summary>
    public async Task<AssessedCamera?> GetAsync(int id, int? customerId = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();

        var cam = await db.CameraSources.AsNoTracking()
            .Include(c => c.Site).Include(c => c.Customer)
            .Where(c => customerId == null || c.CustomerId == customerId)
            .FirstOrDefaultAsync(c => c.Id == id);

        return cam is null ? null : new AssessedCamera(cam, CameraAssessment.Assess(cam));
    }
}
