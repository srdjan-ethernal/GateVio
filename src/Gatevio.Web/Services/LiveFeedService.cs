using Gatevio.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Services;

/// <summary>
/// Stands in for the real edge fleet: keeps writing measurements forward in
/// time so dashboards move while the app is open, and models the offline unit
/// slowly draining its on-device buffer once it comes back.
/// </summary>
public class LiveFeedService : BackgroundService
{
    readonly IDbContextFactory<GatevioDb> _factory;
    readonly ILogger<LiveFeedService> _log;
    readonly Dictionary<int, DateTime> _lastBucket = new();

    public LiveFeedService(IDbContextFactory<GatevioDb> factory, ILogger<LiveFeedService> log)
    {
        _factory = factory;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Let seeding finish first.
        try { await Task.Delay(TimeSpan.FromSeconds(8), ct); } catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (Exception ex) { _log.LogWarning(ex, "Gatevio live feed tick failed"); }

            try { await Task.Delay(TimeSpan.FromSeconds(20), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    async Task TickAsync(CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);

        var sites = await db.Sites.Include(s => s.Sensors).Where(s => s.IsActive).ToListAsync(ct);
        var nowBucket = SiteClock.FloorToQuarter(DateTime.UtcNow);

        var conn = (SqliteConnection)db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);

        foreach (var site in sites)
        {
            if (!_lastBucket.TryGetValue(site.Id, out var last))
            {
                last = await db.CountBuckets.Where(x => x.SiteId == site.Id)
                    .MaxAsync(x => (DateTime?)x.BucketStartUtc, ct) ?? nowBucket.AddMinutes(-15);
                if (site.Kind == SiteKind.ParkingLot)
                    last = await db.OccupancySamples.Where(x => x.SiteId == site.Id)
                        .MaxAsync(x => (DateTime?)x.CapturedUtc, ct) ?? nowBucket.AddMinutes(-15);
                _lastBucket[site.Id] = last;
            }

            // Catch up any whole buckets that have elapsed (cap the catch-up so a
            // long-stopped app does not stall the first tick).
            int generated = 0;
            for (var t = last.AddMinutes(15); t <= nowBucket && generated < 8; t = t.AddMinutes(15))
            {
                GenerateBucket(conn, site, t);
                _lastBucket[site.Id] = t;
                generated++;
            }
        }

        // Keep the fleet view honest: online units report in, the offline one drains.
        var sensors = await db.Sensors.ToListAsync(ct);
        var rng = Random.Shared;
        foreach (var s in sensors)
        {
            if (s.Status == SensorStatus.Offline)
            {
                if (s.PendingSyncBuckets > 0 && rng.NextDouble() < 0.35)
                    s.PendingSyncBuckets = Math.Max(0, s.PendingSyncBuckets - rng.Next(1, 4));
                if (s.PendingSyncBuckets == 0)
                {
                    s.Status = SensorStatus.Online;
                    s.LastSeenUtc = DateTime.UtcNow;
                    _log.LogInformation("Gatevio: sensor {Serial} reconnected and finished backfilling", s.Serial);
                }
            }
            else
            {
                s.LastSeenUtc = DateTime.UtcNow.AddSeconds(-rng.Next(2, 50));
            }
        }
        await db.SaveChangesAsync(ct);
    }

    void GenerateBucket(SqliteConnection conn, Site site, DateTime bucketUtc)
    {
        var local = SiteClock.ToLocal(bucketUtc);
        var rng = new Random(site.Id * 7919 + bucketUtc.GetHashCode());
        bool wet = TrafficModel.IsWetDay(DateOnly.FromDateTime(local));
        bool officeProfile = site.Name.Contains("Center", StringComparison.OrdinalIgnoreCase);

        if (site.Kind == SiteKind.ParkingLot)
        {
            double share = TrafficModel.ParkingOccupancyCurve(local, officeProfile);
            share = Math.Clamp(share * (0.94 + rng.NextDouble() * 0.12), 0.02, 0.99);
            Exec(conn, "INSERT INTO OccupancySamples (SiteId,CapturedUtc,Capacity,Occupied) VALUES ($s,$t,$c,$o)",
                ("$s", site.Id), ("$t", bucketUtc), ("$c", site.Capacity ?? 100),
                ("$o", (int)Math.Round((site.Capacity ?? 100) * share)));
            return;
        }

        var approaches = TrafficModel.Approaches(site.Kind);
        var mix = TrafficModel.Mix(site.Kind);
        double demand = TrafficModel.HourFactor(local) * (0.86 + rng.NextDouble() * 0.28);
        double quarterVolume = TrafficModel.PeakHourVolume(site.Kind) * demand / 4.0;

        double carMod = 1.0, bikeMod = 1.0, pedMod = 1.0, speedMod = 1.0;
        if (site.InterventionDate is { } iv && bucketUtc >= iv)
        { carMod = 0.88; bikeMod = 1.72; pedMod = 1.21; speedMod = 0.91; }

        var sensorIds = site.Sensors.Select(x => x.Id).ToList();
        if (sensorIds.Count == 0) return;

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
                int count = (int)Math.Round(classVolume / approaches.Length * (0.85 + rng.NextDouble() * 0.3));
                if (count <= 0) continue;

                double speed = TrafficModel.SpeedAt(site.Kind, demand, cls, rng) * speedMod;
                Exec(conn,
                    "INSERT INTO CountBuckets (SiteId,SensorId,BucketStartUtc,Class,Approach,\"Count\",AvgSpeedKph) " +
                    "VALUES ($s,$n,$t,$c,$a,$v,$sp)",
                    ("$s", site.Id), ("$n", sensorIds[a % sensorIds.Count]), ("$t", bucketUtc),
                    ("$c", (int)cls), ("$a", (int)approaches[a]), ("$v", count), ("$sp", Math.Round(speed, 1)));

                if (cls == RoadUserClass.Bus) busPassages += count;
                else if (cls == RoadUserClass.Pedestrian) pedPassages += count;
                else vehiclePassages += count;
            }
        }

        if (site.Kind == SiteKind.AdScreen && (vehiclePassages + pedPassages) > 0)
        {
            double impressions = vehiclePassages * TrafficModel.OccupancyFactor(RoadUserClass.Car)
                               + busPassages * TrafficModel.OccupancyFactor(RoadUserClass.Bus)
                               + pedPassages;
            Exec(conn,
                "INSERT INTO ImpressionBuckets (SiteId,BucketStartUtc,VehiclePassages,BusPassages,PedestrianPassages,Impressions,AvgDwellSeconds) " +
                "VALUES ($s,$t,$v,$b,$p,$i,$d)",
                ("$s", site.Id), ("$t", bucketUtc), ("$v", vehiclePassages), ("$b", busPassages),
                ("$p", pedPassages), ("$i", Math.Round(impressions, 1)),
                ("$d", Math.Round(3.4 + rng.NextDouble() * 2.6, 2)));
        }
    }

    static void Exec(SqliteConnection conn, string sql, params (string Name, object Value)[] ps)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }
}
