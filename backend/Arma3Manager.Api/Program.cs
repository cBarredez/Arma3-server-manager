using Arma3Manager.Api.Application;
using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Domain;
using Arma3Manager.Api.Endpoints;
using Arma3Manager.Api.Infrastructure;
using Arma3Manager.Api.Infrastructure.Persistence;
using Arma3Manager.Api.Security;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
var config = AppConfig.Load(builder.Environment.ContentRootPath);
await FactoryResetExecutor.ExecutePendingAsync(config);
var paths = await ServerPaths.DetectAsync(config);
var store = new SqliteStore(Path.Combine(config.Arma3Dir, "manager.sqlite3"));
await store.InitAsync();
await store.MigrateJsonStateAsync(paths);
await store.EnsureFileIndexVersionAsync(2);
var storageRepair = WorkshopStorage.RepairDuplicates(config);
await store.NormalizeWorkshopModPathsAsync(config);
if (storageRepair.Converted > 0)
    Console.WriteLine($"Optimized {storageRepair.Converted} duplicated mod folders ({storageRepair.ReclaimedBytes} bytes reclaimed)");
// Reconcile the mod table with disk once at boot: fixes broken "@id" links and restores the Workshop identity
// of rows that the old path-prefix bug turned into anonymous "local" mods.
var modSync = await store.SyncModsAsync(config);
if (modSync.Added + modSync.Pruned + modSync.LinksFixed + modSync.Repaired > 0)
    Console.WriteLine($"Mod sync: {modSync.Added} added, {modSync.Pruned} missing removed, {modSync.LinksFixed} links fixed, {modSync.Repaired} Workshop ids restored");

builder.WebHost.UseKestrel(options =>
{
    options.Limits.MaxRequestBodySize = null;
    options.ListenAnyIP(config.WebPort);
});
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<LogHub>();
builder.Services.AddSingleton<RuntimeState>();
builder.Services.AddSingleton<ServerLifecycleCoordinator>();
builder.Services.AddHostedService(services => services.GetRequiredService<ServerLifecycleCoordinator>());
builder.Services.AddSingleton(services => new LogStreamService(
    services.GetRequiredService<RuntimeState>(),
    services.GetRequiredService<ServerLifecycleCoordinator>(),
    services.GetRequiredService<ILogger<LogStreamService>>()));
builder.Services.AddSingleton<SteamCmdSession>();
builder.Services.AddSingleton<ModJobRegistry>();
builder.Services.AddSingleton<BattlEyeRconClient>();
builder.Services.AddSingleton<PlayerActivityService>();
builder.Services.AddHostedService(services => services.GetRequiredService<PlayerActivityService>());
builder.Services.AddSingleton<ServerPerformanceMonitor>();
builder.Services.AddHostedService(services => services.GetRequiredService<ServerPerformanceMonitor>());
builder.Services.AddSingleton<MetricsSampler>();
builder.Services.AddHostedService(services => services.GetRequiredService<MetricsSampler>());
builder.Services.AddSingleton<FileIndexer>();
builder.Services.AddHostedService(services => services.GetRequiredService<FileIndexer>());
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.Name = "a3mgr.sid";
    options.Cookie.HttpOnly = true;
    // Lax (not Strict): the return from Steam sign-in is a top-level navigation coming from steamcommunity.com, and
    // Strict withheld the session there, so "Link Steam" silently created a brand-new session. Lax still keeps the
    // cookie off cross-site POST/PUT/DELETE requests, which is what protects the API from CSRF.
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.IdleTimeout = TimeSpan.FromHours(24);
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = long.MaxValue);
builder.Services.AddSingleton<SteamNonceCache>();
builder.Services.AddSingleton(new LoginThrottle());
var allowedOrigins = config.AllowedFrontendOrigins();
builder.Services.AddCors(options => options.AddPolicy("frontend", policy => CorsSetup.Apply(policy, allowedOrigins)));

var app = builder.Build();
await app.Services.GetRequiredService<ServerLifecycleCoordinator>().InitializeAsync();
app.UseCors("frontend");
app.UseSession();
app.MapApiEndpoints(config, paths, store);
app.Run();

public partial class Program;
