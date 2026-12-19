using Gatevio.Web.Data;
using Microsoft.Data.Sqlite;

namespace Gatevio.Web.Services;

// --- result shapes ---------------------------------------------------------

public record FleetSummary(
    int Sites, int SensorsOnline, int SensorsTotal,
    long Volume24h, long Volume30d, int SafetyEvents7d,
    decimal Arr, double FleetUptime, int PendingSyncBuckets, long ApiCalls);

public record DayVolume(DateOnly Day, long Total);
public record HourVolume(int Hour, double AvgPerDay);
public record ClassShare(RoadUserClass Cls, long Count);
public record SiteVolume(int SiteId, string Name, SiteKind Kind, string City, long Total);
public record SafetyRank(int SiteId, string Name, int Events, double AvgPet, int HighSeverity, double RatePer100k, long Exposure);
public record SafetyRow(long Id, int SiteId, string SiteName, DateTime OccurredUtc, SafetyEventKind Kind,
    RoadUserClass PartyA, RoadUserClass PartyB, double Pet, double Ttc, int Severity, bool AtNight, bool Wet);
public record TurnRow(Approach Approach, TurnMovement Movement, long Count);
public record OccupancyPoint(DateTime LocalTime, int Occupied, int Capacity);
public record ImpressionDay(DateOnly Day, double Impressions, long Passages);
public record ParkingStats(int Sessions, double AvgDwellHours, double TenantShare, double TurnoverPerStall, int PeakOccupied, int Capacity);
public record BeforeAfterRow(string Metric, double Before, double After, string Unit);
public record SpeedPoint(int Hour, double AvgSpeed);

/// <summary>
/// Read-side queries. Written as parameterised SQL rather than LINQ because
/// every one of these is a grouped aggregate over the measurement tables, and
/// the local-time bucketing (<c>date(..., '-8 hours')</c>) has no clean LINQ form.
/// </summary>
public class AnalyticsService
{
    readonly string _cs;
    public AnalyticsService(string connectionString) => _cs = connectionString;

    const string LocalShift = "'-8 hours'";

    // -----------------------------------------------------------------------

    public async Task<FleetSummary> GetFleetSummaryAsync(int? customerId = null)
    {
        await using var c = await OpenAsync();
        var now = DateTime.UtcNow;

        string siteScope = Scope(customerId);                                        // tables with SiteId
        string ownScope = customerId is null ? "" : " AND CustomerId = $cu";         // tables with CustomerId

        // Only bind $cu when a statement actually references it.
        (string, object)[] P(params (string, object)[] extra) =>
            customerId is null ? extra : extra.Append(("$cu", (object)customerId.Value)).ToArray();

        long v24 = await ScalarLongAsync(c,
            $"SELECT COALESCE(SUM(\"Count\"),0) FROM CountBuckets WHERE BucketStartUtc >= $f{siteScope}",
            P(("$f", now.AddHours(-24))));
        long v30 = await ScalarLongAsync(c,
            $"SELECT COALESCE(SUM(\"Count\"),0) FROM CountBuckets WHERE BucketStartUtc >= $f{siteScope}",
            P(("$f", now.AddDays(-30))));
        int sites = (int)await ScalarLongAsync(c,
            $"SELECT COUNT(*) FROM Sites WHERE IsActive = 1{ownScope}", P());
        int sensorsTotal = (int)await ScalarLongAsync(c,
            $"SELECT COUNT(*) FROM Sensors WHERE 1=1{siteScope}", P());
        // Online means reporting, not flagged online. The sensor's own status
        // field is what the device last claimed about itself; an open outage is
        // what the record says about whether data arrived. When they disagree the
        // record wins, because the dashboard used to show "6/6" beside "1 not
        // reporting" and a tile that contradicts itself teaches the reader to
        // trust neither half.
        int online = (int)await ScalarLongAsync(c,
            "SELECT COUNT(*) FROM Sensors WHERE Status = 0 AND SiteId NOT IN "
          + "(SELECT SiteId FROM DataOutages WHERE ToUtc IS NULL)"
          + $"{siteScope}", P());
        int safety7 = (int)await ScalarLongAsync(c,
            $"SELECT COUNT(*) FROM SafetyEvents WHERE OccurredUtc >= $f{siteScope}",
            P(("$f", now.AddDays(-7))));
        int pending = (int)await ScalarLongAsync(c,
            $"SELECT COALESCE(SUM(PendingSyncBuckets),0) FROM Sensors WHERE 1=1{siteScope}", P());
        // Measured fraction of the last 30 days across the sites in scope,
        // computed from the outage record rather than read off Sensor.Uptime30Day
        // — a stored figure that nothing recomputes and that sat at 99.5% while a
        // site had been dark for three days.
        double uptime = 1.0;
        if (sites > 0)
        {
            var from30 = now.AddDays(-30);
            double lostMinutes = await ScalarDoubleAsync(c,
                "SELECT COALESCE(SUM((julianday(MIN(COALESCE(ToUtc, $n), $n)) "
              + "- julianday(MAX(FromUtc, $f))) * 1440.0), 0) FROM DataOutages "
              + $"WHERE FromUtc < $n AND COALESCE(ToUtc, $n) > $f{siteScope}",
                P(("$f", from30), ("$n", now)));

            uptime = Math.Clamp(1.0 - lostMinutes / (sites * 30.0 * 1440.0), 0, 1);
        }
        long apiCalls = await ScalarLongAsync(c,
            $"SELECT COALESCE(SUM(CallCount),0) FROM ApiKeys WHERE 1=1{ownScope}", P());
        decimal arr = (decimal)await ScalarDoubleAsync(c,
            $"SELECT COALESCE(SUM(Units * AnnualUnitPriceUsd),0) FROM Subscriptions WHERE IsActive = 1{ownScope}", P());

        return new FleetSummary(sites, online, sensorsTotal, v24, v30, safety7, arr, uptime, pending, apiCalls);
    }

    public async Task<List<DayVolume>> GetDailyVolumeAsync(int? siteId, DateTime fromUtc, DateTime toUtc,
        RoadUserClass? cls = null, int? customerId = null)
    {
        var where = "BucketStartUtc >= $f AND BucketStartUtc < $t";
        if (siteId is not null) where += " AND SiteId = $s";
        if (cls is not null) where += " AND Class = $c";
        where += Scope(customerId);

        return await QueryAsync(
            $"SELECT date(BucketStartUtc, {LocalShift}) AS d, SUM(\"Count\") " +
            $"FROM CountBuckets WHERE {where} GROUP BY d ORDER BY d",
            r => new DayVolume(DateOnly.Parse(r.GetString(0)), r.GetInt64(1)),
            Params(siteId, fromUtc, toUtc, cls, customerId));
    }

    public async Task<List<HourVolume>> GetHourlyProfileAsync(int? siteId, DateTime fromUtc, DateTime toUtc,
        int? customerId = null)
    {
        var where = "BucketStartUtc >= $f AND BucketStartUtc < $t";
        if (siteId is not null) where += " AND SiteId = $s";
        where += Scope(customerId);

        var days = Math.Max(1, (toUtc - fromUtc).TotalDays);
        var rows = await QueryAsync(
            $"SELECT CAST(strftime('%H', BucketStartUtc, {LocalShift}) AS INTEGER) AS h, SUM(\"Count\") " +
            $"FROM CountBuckets WHERE {where} GROUP BY h ORDER BY h",
            r => (Hour: r.GetInt32(0), Total: r.GetInt64(1)),
            Params(siteId, fromUtc, toUtc, null, customerId));

        var byHour = rows.ToDictionary(x => x.Hour, x => x.Total);
        return Enumerable.Range(0, 24)
            .Select(h => new HourVolume(h, byHour.TryGetValue(h, out var t) ? t / days : 0))
            .ToList();
    }

    public async Task<List<SpeedPoint>> GetSpeedProfileAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        return await QueryAsync(
            $"SELECT CAST(strftime('%H', BucketStartUtc, {LocalShift}) AS INTEGER) AS h, " +
            "AVG(AvgSpeedKph) FROM CountBuckets " +
            "WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t AND Class IN (0,1,2,3) " +
            "GROUP BY h ORDER BY h",
            r => new SpeedPoint(r.GetInt32(0), Math.Round(r.GetDouble(1), 1)),
            Params(siteId, fromUtc, toUtc, null));
    }

    public async Task<List<ClassShare>> GetClassMixAsync(int? siteId, DateTime fromUtc, DateTime toUtc,
        int? customerId = null)
    {
        var where = "BucketStartUtc >= $f AND BucketStartUtc < $t";
        if (siteId is not null) where += " AND SiteId = $s";
        where += Scope(customerId);

        return await QueryAsync(
            $"SELECT Class, SUM(\"Count\") FROM CountBuckets WHERE {where} GROUP BY Class ORDER BY 2 DESC",
            r => new ClassShare((RoadUserClass)r.GetInt32(0), r.GetInt64(1)),
            Params(siteId, fromUtc, toUtc, null, customerId));
    }

    public async Task<List<SiteVolume>> GetSiteVolumesAsync(DateTime fromUtc, DateTime toUtc, int? customerId = null)
    {
        var siteWhere = customerId is null ? "" : " WHERE s.CustomerId = $cu";

        return await QueryAsync(
            "SELECT s.Id, s.Name, s.Kind, s.City, COALESCE(SUM(c.\"Count\"),0) AS total " +
            "FROM Sites s LEFT JOIN CountBuckets c " +
            "  ON c.SiteId = s.Id AND c.BucketStartUtc >= $f AND c.BucketStartUtc < $t " +
            $"{siteWhere} GROUP BY s.Id ORDER BY total DESC",
            r => new SiteVolume(r.GetInt32(0), r.GetString(1), (SiteKind)r.GetInt32(2), r.GetString(3), r.GetInt64(4)),
            Params(null, fromUtc, toUtc, null, customerId));
    }

    // --- safety -------------------------------------------------------------

    public async Task<List<SafetyRank>> GetSafetyRankingAsync(DateTime fromUtc, DateTime toUtc, int? customerId = null)
    {
        var events = await QueryAsync(
            "SELECT e.SiteId, s.Name, COUNT(*), AVG(e.PetSeconds), " +
            "       SUM(CASE WHEN e.Severity >= 4 THEN 1 ELSE 0 END) " +
            "FROM SafetyEvents e JOIN Sites s ON s.Id = e.SiteId " +
            "WHERE e.OccurredUtc >= $f AND e.OccurredUtc < $t " +
            (customerId is null ? "" : "AND s.CustomerId = $cu ") +
            "GROUP BY e.SiteId",
            r => (SiteId: r.GetInt32(0), Name: r.GetString(1), Events: r.GetInt32(2),
                  AvgPet: r.GetDouble(3), High: r.GetInt32(4)),
            Params(null, fromUtc, toUtc, null, customerId));

        var exposure = (await QueryAsync(
            "SELECT SiteId, SUM(\"Count\") FROM CountBuckets " +
            $"WHERE BucketStartUtc >= $f AND BucketStartUtc < $t{Scope(customerId)} GROUP BY SiteId",
            r => (SiteId: r.GetInt32(0), Total: r.GetInt64(1)),
            Params(null, fromUtc, toUtc, null, customerId))).ToDictionary(x => x.SiteId, x => x.Total);

        // Conflicts per 100k counted road users. Plain, unweighted.
        //
        // This used to be `events + high * 2`, a severity weighting with nothing
        // behind the 2. It was taken off the safety page when the method was put
        // on a footing, but it survived here and the dashboard was still printing
        // it — so the two pages quoted different rates for the same junction, and
        // the invented one had top billing. Any weighting would also have to be
        // divided by a comparator computed the same way, and the network rate is
        // unweighted.
        return events.Select(e =>
        {
            long exp = exposure.TryGetValue(e.SiteId, out var v) ? v : 0;
            double rate = exp > 0 ? e.Events / (exp / 100_000.0) : 0;
            return new SafetyRank(e.SiteId, e.Name, e.Events, Math.Round(e.AvgPet, 2), e.High,
                Math.Round(rate, 2), exp);
        })
        .OrderByDescending(x => x.RatePer100k)
        .ToList();
    }

    public async Task<List<SafetyRow>> GetSafetyEventsAsync(int? siteId, DateTime fromUtc, DateTime toUtc,
        int limit = 200, int? customerId = null)
    {
        var where = "e.OccurredUtc >= $f AND e.OccurredUtc < $t";
        if (siteId is not null) where += " AND e.SiteId = $s";
        if (customerId is not null) where += " AND s.CustomerId = $cu";

        return await QueryAsync(
            "SELECT e.Id, e.SiteId, s.Name, e.OccurredUtc, e.Kind, e.PartyA, e.PartyB, " +
            "       e.PetSeconds, e.TtcSeconds, e.Severity, e.AtNight, e.WetSurface " +
            $"FROM SafetyEvents e JOIN Sites s ON s.Id = e.SiteId WHERE {where} " +
            $"ORDER BY e.Severity DESC, e.OccurredUtc DESC LIMIT {limit}",
            r => new SafetyRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetDateTime(3),
                (SafetyEventKind)r.GetInt32(4), (RoadUserClass)r.GetInt32(5), (RoadUserClass)r.GetInt32(6),
                r.GetDouble(7), r.GetDouble(8), r.GetInt32(9), r.GetInt32(10) == 1, r.GetInt32(11) == 1),
            Params(siteId, fromUtc, toUtc, null, customerId));
    }

    // --- turning movements ---------------------------------------------------

    public async Task<List<TurnRow>> GetTurningMovementsAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        return await QueryAsync(
            "SELECT Approach, Movement, SUM(\"Count\") FROM TurningCounts " +
            "WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t " +
            "GROUP BY Approach, Movement ORDER BY Approach, Movement",
            r => new TurnRow((Approach)r.GetInt32(0), (TurnMovement)r.GetInt32(1), r.GetInt64(2)),
            Params(siteId, fromUtc, toUtc, null));
    }

    /// <summary>Finds the busiest clock hour in the window — the peak hour a TMC report is built on.</summary>
    public async Task<int> GetPeakHourAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        var rows = await QueryAsync(
            $"SELECT CAST(strftime('%H', BucketStartUtc, {LocalShift}) AS INTEGER) AS h, SUM(\"Count\") " +
            "FROM CountBuckets WHERE SiteId = $s AND BucketStartUtc >= $f AND BucketStartUtc < $t " +
            "GROUP BY h ORDER BY 2 DESC LIMIT 1",
            r => r.GetInt32(0), Params(siteId, fromUtc, toUtc, null));
        return rows.FirstOrDefault(8);
    }

    // --- parking -------------------------------------------------------------

    public async Task<List<OccupancyPoint>> GetOccupancyAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        return await QueryAsync(
            "SELECT CapturedUtc, Occupied, Capacity FROM OccupancySamples " +
            "WHERE SiteId = $s AND CapturedUtc >= $f AND CapturedUtc < $t ORDER BY CapturedUtc",
            r => new OccupancyPoint(SiteClock.ToLocal(r.GetDateTime(0)), r.GetInt32(1), r.GetInt32(2)),
            Params(siteId, fromUtc, toUtc, null));
    }

    public async Task<ParkingStats> GetParkingStatsAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        await using var c = await OpenAsync();

        int sessions = (int)await ScalarLongAsync(c,
            "SELECT COUNT(*) FROM ParkingSessions WHERE SiteId=$s AND EnteredUtc>=$f AND EnteredUtc<$t",
            ("$s", siteId), ("$f", fromUtc), ("$t", toUtc));
        double dwell = await ScalarDoubleAsync(c,
            "SELECT COALESCE(AVG((julianday(ExitedUtc)-julianday(EnteredUtc))*24),0) FROM ParkingSessions " +
            "WHERE SiteId=$s AND EnteredUtc>=$f AND EnteredUtc<$t AND ExitedUtc IS NOT NULL",
            ("$s", siteId), ("$f", fromUtc), ("$t", toUtc));
        double tenants = await ScalarDoubleAsync(c,
            "SELECT COALESCE(AVG(CAST(IsTenant AS REAL)),0) FROM ParkingSessions " +
            "WHERE SiteId=$s AND EnteredUtc>=$f AND EnteredUtc<$t",
            ("$s", siteId), ("$f", fromUtc), ("$t", toUtc));
        int peak = (int)await ScalarLongAsync(c,
            "SELECT COALESCE(MAX(Occupied),0) FROM OccupancySamples WHERE SiteId=$s AND CapturedUtc>=$f AND CapturedUtc<$t",
            ("$s", siteId), ("$f", fromUtc), ("$t", toUtc));
        int capacity = (int)await ScalarLongAsync(c,
            "SELECT COALESCE(MAX(Capacity),0) FROM OccupancySamples WHERE SiteId=$s", ("$s", siteId));

        double days = Math.Max(1, (toUtc - fromUtc).TotalDays);
        double turnover = capacity > 0 ? sessions / days / capacity : 0;

        return new ParkingStats(sessions, Math.Round(dwell, 2), Math.Round(tenants, 3),
            Math.Round(turnover, 2), peak, capacity);
    }

    // --- audience ------------------------------------------------------------

    public async Task<List<ImpressionDay>> GetImpressionDaysAsync(int siteId, DateTime fromUtc, DateTime toUtc)
    {
        return await QueryAsync(
            $"SELECT date(BucketStartUtc, {LocalShift}) AS d, SUM(Impressions), " +
            "       SUM(VehiclePassages + BusPassages + PedestrianPassages) " +
            "FROM ImpressionBuckets WHERE SiteId=$s AND BucketStartUtc>=$f AND BucketStartUtc<$t " +
            "GROUP BY d ORDER BY d",
            r => new ImpressionDay(DateOnly.Parse(r.GetString(0)), Math.Round(r.GetDouble(1), 0), r.GetInt64(2)),
            Params(siteId, fromUtc, toUtc, null));
    }

    // --- before / after ------------------------------------------------------

    /// <summary>
    /// Compares equal-length windows either side of the intervention date.
    /// Deliberately uses matched window lengths so the comparison is defensible.
    /// </summary>
    public async Task<List<BeforeAfterRow>> GetBeforeAfterAsync(int siteId, DateTime interventionUtc, DateTime nowUtc)
    {
        var afterDays = Math.Max(1, (nowUtc - interventionUtc).TotalDays);
        var beforeFrom = interventionUtc.AddDays(-afterDays);

        async Task<double> Vol(DateTime f, DateTime t, RoadUserClass? cls)
        {
            await using var c = await OpenAsync();
            var sql = "SELECT COALESCE(SUM(\"Count\"),0) FROM CountBuckets WHERE SiteId=$s AND BucketStartUtc>=$f AND BucketStartUtc<$t";
            if (cls is not null) sql += " AND Class=$c";
            var ps = new List<(string, object)> { ("$s", siteId), ("$f", f), ("$t", t) };
            if (cls is not null) ps.Add(("$c", (int)cls));
            return await ScalarDoubleAsync(c, sql, ps.ToArray());
        }
        async Task<double> Speed(DateTime f, DateTime t)
        {
            await using var c = await OpenAsync();
            return await ScalarDoubleAsync(c,
                "SELECT COALESCE(AVG(AvgSpeedKph),0) FROM CountBuckets " +
                "WHERE SiteId=$s AND BucketStartUtc>=$f AND BucketStartUtc<$t AND Class IN (0,1,2,3)",
                ("$s", siteId), ("$f", f), ("$t", t));
        }
        async Task<double> Conflicts(DateTime f, DateTime t)
        {
            await using var c = await OpenAsync();
            return await ScalarDoubleAsync(c,
                "SELECT COUNT(*) FROM SafetyEvents WHERE SiteId=$s AND OccurredUtc>=$f AND OccurredUtc<$t",
                ("$s", siteId), ("$f", f), ("$t", t));
        }

        double perDay(double v) => Math.Round(v / afterDays, 1);

        return new List<BeforeAfterRow>
        {
            new("All road users", perDay(await Vol(beforeFrom, interventionUtc, null)),
                                  perDay(await Vol(interventionUtc, nowUtc, null)), "per day"),
            new("Motor vehicles",  perDay(await Vol(beforeFrom, interventionUtc, RoadUserClass.Car)),
                                   perDay(await Vol(interventionUtc, nowUtc, RoadUserClass.Car)), "per day"),
            new("Cyclists",        perDay(await Vol(beforeFrom, interventionUtc, RoadUserClass.Bicycle)),
                                   perDay(await Vol(interventionUtc, nowUtc, RoadUserClass.Bicycle)), "per day"),
            new("Pedestrians",     perDay(await Vol(beforeFrom, interventionUtc, RoadUserClass.Pedestrian)),
                                   perDay(await Vol(interventionUtc, nowUtc, RoadUserClass.Pedestrian)), "per day"),
            new("Average speed",   Math.Round(await Speed(beforeFrom, interventionUtc), 1),
                                   Math.Round(await Speed(interventionUtc, nowUtc), 1), "km/h"),
            new("Conflicts",       perDay(await Conflicts(beforeFrom, interventionUtc)),
                                   perDay(await Conflicts(interventionUtc, nowUtc)), "per day")
        };
    }

    // --- plumbing ------------------------------------------------------------

    async Task<SqliteConnection> OpenAsync()
    {
        var c = new SqliteConnection(_cs);
        await c.OpenAsync();
        return c;
    }

    static (string, object)[] Params(int? siteId, DateTime from, DateTime to, RoadUserClass? cls,
        int? customerId = null)
    {
        var list = new List<(string, object)> { ("$f", from), ("$t", to) };
        if (siteId is not null) list.Add(("$s", siteId.Value));
        if (cls is not null) list.Add(("$c", (int)cls.Value));
        if (customerId is not null) list.Add(("$cu", customerId.Value));
        return list.ToArray();
    }

    /// <summary>
    /// Tenant filter for any table with a SiteId column. A null customerId means
    /// "every customer" and is only ever passed by an Operator — see <c>Tenant</c>.
    /// </summary>
    static string Scope(int? customerId, string siteColumn = "SiteId") =>
        customerId is null ? "" : $" AND {siteColumn} IN (SELECT Id FROM Sites WHERE CustomerId = $cu)";

    async Task<List<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object Value)[] ps)
    {
        await using var c = await OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);

        var result = new List<T>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) result.Add(map((SqliteDataReader)r));
        return result;
    }

    static async Task<long> ScalarLongAsync(SqliteConnection c, string sql, params (string Name, object Value)[] ps)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var o = await cmd.ExecuteScalarAsync();
        return o is null or DBNull ? 0 : Convert.ToInt64(o);
    }

    static async Task<double> ScalarDoubleAsync(SqliteConnection c, string sql, params (string Name, object Value)[] ps)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        var o = await cmd.ExecuteScalarAsync();
        return o is null or DBNull ? 0 : Convert.ToDouble(o);
    }
}
