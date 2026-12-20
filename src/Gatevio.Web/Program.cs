using Gatevio.Web.Api;
using Gatevio.Web.Components;
using Gatevio.Web.Data;
using Gatevio.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var dbPath = Path.Combine(builder.Environment.ContentRootPath, "gatevio.db");
var connectionString = $"Data Source={dbPath};Cache=Shared";

builder.Services.AddDbContextFactory<GatevioDb>(o => o.UseSqlite(connectionString));
builder.Services.AddSingleton(new AnalyticsService(connectionString));
builder.Services.AddHostedService<LiveFeedService>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/login";
        o.LogoutPath = "/account/logout";
        o.AccessDeniedPath = "/no-access";
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
        o.Cookie.Name = "gatevio_auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<Tenant>();
builder.Services.AddScoped<AccuracyService>();
builder.Services.AddScoped<CameraService>();
builder.Services.AddScoped<PilotService>();
builder.Services.AddScoped<ModelRegistry>();
builder.Services.AddScoped<DataProtection>(_ => new DataProtection(connectionString));
builder.Services.AddScoped<Coverage>();
builder.Services.AddScoped<StudyService>(sp => new StudyService(
    connectionString,
    sp.GetRequiredService<IDbContextFactory<GatevioDb>>(),
    sp.GetRequiredService<Coverage>()));
builder.Services.AddScoped<EvidencePack>();
builder.Services.AddScoped<ChangeWatch>();
builder.Services.AddScoped<Provenance>();
builder.Services.AddScoped<CountReport>(sp => new CountReport(
    connectionString,
    sp.GetRequiredService<IDbContextFactory<GatevioDb>>(),
    sp.GetRequiredService<Coverage>(),
    sp.GetRequiredService<ModelRegistry>(),
    sp.GetRequiredService<AccuracyService>(),
    sp.GetRequiredService<AnnualAverage>()));
builder.Services.AddScoped<AnnualAverage>(sp => new AnnualAverage(
    connectionString,
    sp.GetRequiredService<IDbContextFactory<GatevioDb>>(),
    sp.GetRequiredService<Coverage>(),
    sp.GetRequiredService<AccuracyService>()));

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

// --- seed ------------------------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<GatevioDb>>();
    await using var db = await factory.CreateDbContextAsync();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Gatevio.Seed");
    await DataSeeder.SeedAsync(db, logger);

    // Demo sign-ins exist only where a password has been supplied. In Development
    // that comes from appsettings.Development.json; anywhere else it must be set
    // explicitly (Gatevio__DemoPassword), so deploying without one yields an app
    // with no accounts rather than an app with a known default password.
    await DataSeeder.SeedUsersAsync(db, builder.Configuration["Gatevio:DemoPassword"], logger);
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
    app.UseHttpsRedirection();
}

app.UseAuthentication();
app.UseAuthorization();

app.UseAntiforgery();
app.MapStaticAssets();

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.MapGatevioApi();
app.MapAccountEndpoints();
app.MapDownloadEndpoints();

app.Run();
