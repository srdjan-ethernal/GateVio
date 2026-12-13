using Gatevio.Web.Api;
using Gatevio.Web.Components;
using Gatevio.Web.Data;
using Gatevio.Web.Services;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var dbPath = Path.Combine(builder.Environment.ContentRootPath, "gatevio.db");
var connectionString = $"Data Source={dbPath};Cache=Shared";

builder.Services.AddDbContextFactory<GatevioDb>(o => o.UseSqlite(connectionString));
builder.Services.AddSingleton(new AnalyticsService(connectionString));
builder.Services.AddHostedService<LiveFeedService>();

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

// --- seed ------------------------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatevioDb>>();
    await using var db = await factory.CreateDbContextAsync();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Gatevio.Seed");
    await DataSeeder.SeedAsync(db, logger);
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseAntiforgery();
app.MapStaticAssets();

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapGatevioApi();

app.Run();
