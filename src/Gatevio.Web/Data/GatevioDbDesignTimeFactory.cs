using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Gatevio.Web.Data;

/// <summary>
/// Used only by `dotnet ef` when it builds a migration.
///
/// Without this the tool would have to start the application to find the
/// DbContext, which drags the seeder and the live feed into a design-time
/// command. The connection string here is never used to talk to a real
/// database — EF only needs the provider to know it is writing SQLite.
/// </summary>
public class GatevioDbDesignTimeFactory : IDesignTimeDbContextFactory<GatevioDb>
{
    public GatevioDb CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<GatevioDb>()
            .UseSqlite("Data Source=design-time.db")
            .Options;
        return new GatevioDb(options);
    }
}
