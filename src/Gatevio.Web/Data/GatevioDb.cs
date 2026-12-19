using Microsoft.EntityFrameworkCore;

namespace Gatevio.Web.Data;

public class GatevioDb : DbContext
{
    public GatevioDb(DbContextOptions<GatevioDb> options) : base(options) { }

    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Sensor> Sensors => Set<Sensor>();
    public DbSet<CountBucket> CountBuckets => Set<CountBucket>();
    public DbSet<TurningCount> TurningCounts => Set<TurningCount>();
    public DbSet<OccupancySample> OccupancySamples => Set<OccupancySample>();
    public DbSet<ParkingSession> ParkingSessions => Set<ParkingSession>();
    public DbSet<ImpressionBucket> ImpressionBuckets => Set<ImpressionBucket>();
    public DbSet<SafetyEvent> SafetyEvents => Set<SafetyEvent>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<ReportRun> ReportRuns => Set<ReportRun>();
    public DbSet<CameraSource> CameraSources => Set<CameraSource>();
    public DbSet<ModelVersion> ModelVersions => Set<ModelVersion>();
    public DbSet<ModelDeployment> ModelDeployments => Set<ModelDeployment>();
    public DbSet<Pilot> Pilots => Set<Pilot>();
    public DbSet<PilotGoal> PilotGoals => Set<PilotGoal>();
    public DbSet<Study> Studies => Set<Study>();
    public DbSet<ValidationRun> ValidationRuns => Set<ValidationRun>();
    public DbSet<ValidationCount> ValidationCounts => Set<ValidationCount>();
    public DbSet<DataOutage> DataOutages => Set<DataOutage>();
    public DbSet<AppUser> Users => Set<AppUser>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Customer>().HasIndex(x => x.Name);

        b.Entity<Site>()
            .HasOne(x => x.Customer).WithMany(x => x.Sites)
            .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Site>().HasIndex(x => x.Kind);

        b.Entity<Sensor>()
            .HasOne(x => x.Site).WithMany(x => x.Sensors)
            .HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Sensor>().HasIndex(x => x.Serial).IsUnique();

        // Hot query path: "give me this site's buckets for a window".
        b.Entity<CountBucket>().HasIndex(x => new { x.SiteId, x.BucketStartUtc });
        b.Entity<CountBucket>().HasIndex(x => x.BucketStartUtc);

        b.Entity<TurningCount>().HasIndex(x => new { x.SiteId, x.BucketStartUtc });
        b.Entity<OccupancySample>().HasIndex(x => new { x.SiteId, x.CapturedUtc });
        b.Entity<ParkingSession>().HasIndex(x => new { x.SiteId, x.EnteredUtc });
        b.Entity<ImpressionBucket>().HasIndex(x => new { x.SiteId, x.BucketStartUtc });
        b.Entity<SafetyEvent>().HasIndex(x => new { x.SiteId, x.OccurredUtc });

        b.Entity<Subscription>()
            .HasOne(x => x.Customer).WithMany(x => x.Subscriptions)
            .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Subscription>().Property(x => x.AnnualUnitPriceUsd).HasColumnType("decimal(18,2)");

        b.Entity<ApiKey>()
            .HasOne(x => x.Customer).WithMany()
            .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ApiKey>().HasIndex(x => x.Key).IsUnique();

        b.Entity<CameraSource>()
            .HasOne(x => x.Customer).WithMany()
            .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        // A camera outlives the site it was feeding: unassigning it must not
        // delete the registration and the assessment that went with it.
        b.Entity<CameraSource>()
            .HasOne(x => x.Site).WithMany()
            .HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<CameraSource>().HasIndex(x => x.CustomerId);

        b.Entity<ModelVersion>().HasIndex(x => x.Name).IsUnique();

        b.Entity<ModelDeployment>()
            .HasOne(x => x.ModelVersion).WithMany()
            .HasForeignKey(x => x.ModelVersionId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ModelDeployment>()
            .HasOne(x => x.Site).WithMany()
            .HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ModelDeployment>().HasIndex(x => new { x.SiteId, x.FromUtc });

        b.Entity<DataOutage>()
            .HasOne(x => x.Site).WithMany()
            .HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<DataOutage>().HasIndex(x => new { x.SiteId, x.FromUtc });

        // Deleting a model version must never silently detach the evidence that
        // was measured against it — a validation run with no version is an
        // accuracy figure with no instrument.
        b.Entity<ValidationRun>()
            .HasOne(x => x.ModelVersion).WithMany()
            .HasForeignKey(x => x.ModelVersionId).OnDelete(DeleteBehavior.Restrict);

        b.Entity<Pilot>()
            .HasOne(x => x.Customer).WithMany()
            .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Pilot>().HasIndex(x => x.CustomerId);
        b.Entity<Pilot>().Property(x => x.FeeEur).HasPrecision(10, 2);

        b.Entity<PilotGoal>()
            .HasOne(x => x.Pilot).WithMany(p => p.Goals)
            .HasForeignKey(x => x.PilotId).OnDelete(DeleteBehavior.Cascade);
        // A goal outlives the site it named: dropping the site must not silently
        // delete what the customer asked to have measured.
        b.Entity<PilotGoal>()
            .HasOne(x => x.Site).WithMany()
            .HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<PilotGoal>()
            .HasOne(x => x.CameraSource).WithMany()
            .HasForeignKey(x => x.CameraSourceId).OnDelete(DeleteBehavior.SetNull);

        b.Entity<Study>()
            .HasOne(x => x.Site).WithMany()
            .HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        // Deleting a control site must not delete the studies that cited it —
        // the study becomes uncontrolled and says so, which is the honest outcome.
        b.Entity<Study>()
            .HasOne(x => x.ControlSite).WithMany()
            .HasForeignKey(x => x.ControlSiteId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Study>().HasIndex(x => x.SiteId);

        b.Entity<ValidationRun>()
            .HasOne(x => x.Site).WithMany()
            .HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ValidationRun>().HasIndex(x => new { x.SiteId, x.FromUtc });

        b.Entity<ValidationCount>()
            .HasOne(x => x.Run).WithMany(x => x.Counts)
            .HasForeignKey(x => x.ValidationRunId).OnDelete(DeleteBehavior.Cascade);
        // One row per class per run: a class cannot be scored twice in one window.
        b.Entity<ValidationCount>().HasIndex(x => new { x.ValidationRunId, x.Class }).IsUnique();

        b.Entity<AppUser>()
            .HasOne(x => x.Customer).WithMany()
            .HasForeignKey(x => x.CustomerId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<AppUser>().HasIndex(x => x.Email).IsUnique();
    }
}
