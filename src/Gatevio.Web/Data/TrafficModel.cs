namespace Gatevio.Web.Data;

/// <summary>
/// Behavioural model behind the synthetic feed: diurnal curves, modal split and
/// speed/congestion relationships per site type. Deterministic given a seed, so
/// demo data is reproducible.
/// </summary>
public static class TrafficModel
{
    // Share of the daily peak, by hour. Classic twin-peak commuter profile.
    static readonly double[] Weekday =
    {
        0.10,0.06,0.04,0.04,0.09,0.24,0.55,0.93,1.00,0.76,0.64,0.67,
        0.73,0.71,0.75,0.89,1.00,0.95,0.78,0.60,0.46,0.34,0.24,0.16
    };

    // Weekends: no commuter peaks, a broad midday plateau, later tail.
    static readonly double[] Weekend =
    {
        0.22,0.16,0.11,0.07,0.06,0.10,0.18,0.30,0.45,0.62,0.77,0.87,
        0.93,0.95,0.93,0.89,0.85,0.79,0.71,0.61,0.51,0.43,0.35,0.28
    };

    public static double HourFactor(DateTime local)
    {
        var curve = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? Weekend : Weekday;
        return curve[local.Hour];
    }

    /// <summary>Peak-hour volume (all modes) the site sees in a typical week.</summary>
    public static double PeakHourVolume(SiteKind kind) => kind switch
    {
        SiteKind.Intersection => 1450,
        SiteKind.Corridor     => 1100,
        SiteKind.WorkZone     => 780,
        SiteKind.AdScreen     => 1900,
        SiteKind.Trail        => 180,
        SiteKind.ParkingLot   => 120,
        _                     => 600
    };

    /// <summary>Modal split by site type. Shares sum to 1.</summary>
    public static (RoadUserClass Cls, double Share)[] Mix(SiteKind kind) => kind switch
    {
        SiteKind.Intersection =>
        [
            (RoadUserClass.Car, 0.760), (RoadUserClass.Truck, 0.058), (RoadUserClass.Bus, 0.020),
            (RoadUserClass.Motorcycle, 0.026), (RoadUserClass.Bicycle, 0.052),
            (RoadUserClass.Pedestrian, 0.074), (RoadUserClass.Scooter, 0.010)
        ],
        SiteKind.Corridor =>
        [
            (RoadUserClass.Car, 0.825), (RoadUserClass.Truck, 0.098), (RoadUserClass.Bus, 0.018),
            (RoadUserClass.Motorcycle, 0.028), (RoadUserClass.Bicycle, 0.019),
            (RoadUserClass.Pedestrian, 0.012)
        ],
        SiteKind.WorkZone =>
        [
            (RoadUserClass.Car, 0.700), (RoadUserClass.Truck, 0.222), (RoadUserClass.Bus, 0.016),
            (RoadUserClass.Motorcycle, 0.030), (RoadUserClass.Pedestrian, 0.032)
        ],
        SiteKind.AdScreen =>
        [
            (RoadUserClass.Car, 0.848), (RoadUserClass.Truck, 0.070), (RoadUserClass.Bus, 0.022),
            (RoadUserClass.Motorcycle, 0.022), (RoadUserClass.Pedestrian, 0.038)
        ],
        SiteKind.Trail =>
        [
            (RoadUserClass.Bicycle, 0.455), (RoadUserClass.Pedestrian, 0.472),
            (RoadUserClass.Scooter, 0.073)
        ],
        SiteKind.ParkingLot =>
        [
            (RoadUserClass.Car, 0.918), (RoadUserClass.Truck, 0.028),
            (RoadUserClass.Motorcycle, 0.021), (RoadUserClass.Pedestrian, 0.033)
        ],
        _ => [(RoadUserClass.Car, 1.0)]
    };

    public static Approach[] Approaches(SiteKind kind) => kind switch
    {
        SiteKind.Intersection => [Approach.North, Approach.East, Approach.South, Approach.West],
        SiteKind.Corridor or SiteKind.WorkZone or SiteKind.Trail => [Approach.North, Approach.South],
        _ => [Approach.North]
    };

    public static double FreeFlowSpeedKph(SiteKind kind) => kind switch
    {
        SiteKind.Intersection => 46,
        SiteKind.Corridor     => 62,
        SiteKind.WorkZone     => 48,
        SiteKind.AdScreen     => 78,
        SiteKind.Trail        => 16,
        SiteKind.ParkingLot   => 12,
        _                     => 50
    };

    /// <summary>
    /// Speed falls as demand approaches capacity — a crude but visible
    /// speed-flow relationship so congestion shows up in the charts.
    /// </summary>
    public static double SpeedAt(SiteKind kind, double demandFactor, RoadUserClass cls, Random rng)
    {
        if (cls is RoadUserClass.Pedestrian) return 4.6 + rng.NextDouble() * 1.2;
        if (cls is RoadUserClass.Bicycle) return 15 + rng.NextDouble() * 6;
        if (cls is RoadUserClass.Scooter) return 18 + rng.NextDouble() * 5;

        var free = FreeFlowSpeedKph(kind);
        var congestion = Math.Clamp(demandFactor, 0, 1.2);
        var speed = free * (1.0 - 0.38 * Math.Pow(congestion, 2.2));
        if (cls is RoadUserClass.Truck or RoadUserClass.Bus) speed *= 0.92;
        return Math.Max(8, speed + (rng.NextDouble() - 0.5) * 6);
    }

    /// <summary>Weather multiplier — wet days suppress active modes far more than cars.</summary>
    public static double WeatherFactor(RoadUserClass cls, bool wet)
    {
        if (!wet) return 1.0;
        return cls switch
        {
            RoadUserClass.Bicycle => 0.46,
            RoadUserClass.Pedestrian => 0.62,
            RoadUserClass.Scooter => 0.40,
            RoadUserClass.Motorcycle => 0.35,
            _ => 0.96
        };
    }

    /// <summary>Occupancy factor used to turn a passage into an audience impression.</summary>
    public static double OccupancyFactor(RoadUserClass cls) => cls switch
    {
        RoadUserClass.Car => 1.9,
        RoadUserClass.Truck => 1.2,
        RoadUserClass.Bus => 7.0,
        RoadUserClass.Motorcycle => 1.1,
        _ => 1.0
    };

    /// <summary>Share of a parking lot's capacity that is occupied at a given local hour.</summary>
    public static double ParkingOccupancyCurve(DateTime local, bool officeProfile)
    {
        bool weekend = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
        double h = local.Hour + local.Minute / 60.0;

        if (officeProfile)
        {
            if (weekend) return 0.08 + 0.06 * Math.Sin((h - 9) / 12 * Math.PI);
            // Fills 07-09, plateau to 16, drains by 19.
            if (h < 6) return 0.07;
            if (h < 9) return 0.07 + (h - 6) / 3 * 0.74;
            if (h < 16) return 0.81 + 0.07 * Math.Sin((h - 9) / 7 * Math.PI);
            if (h < 19) return 0.81 - (h - 16) / 3 * 0.68;
            return 0.13;
        }

        // Retail/leisure profile: midday and evening peaks, busier at weekends.
        double baseline = weekend ? 0.30 : 0.18;
        double midday = 0.42 * Math.Exp(-Math.Pow(h - 13, 2) / 9);
        double evening = 0.34 * Math.Exp(-Math.Pow(h - 19, 2) / 6);
        return Math.Clamp(baseline + midday + evening, 0.04, 0.97);
    }

    /// <summary>Deterministic wet-day flag so weather is consistent across all sites.</summary>
    public static bool IsWetDay(DateOnly day)
    {
        // ~22% of days are wet, stable for a given date.
        var h = day.DayNumber * 2654435761u;
        return (h % 100) < 22;
    }
}
