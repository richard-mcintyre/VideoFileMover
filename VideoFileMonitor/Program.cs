using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using VideoFileMonitor.Components;
using VideoFileMonitor.Data;
using VideoFileMonitor.Services;
using VideoFileMonitor.Data.Models;

namespace VideoFileMonitor;

internal sealed class Program
{
    private static async Task Main(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        // Trust forwarded headers from IIS ARR reverse proxy
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
        });

        // Windows Service hosting
        builder.Host.UseWindowsService();

        // Configure Kestrel from appsettings (http://localhost:5100)
        builder.WebHost.UseKestrel();

        // EF Core + SQLite
        string dbPath = Path.Combine(AppContext.BaseDirectory, "monitor.db");
        builder.Services.AddDbContextFactory<AppDbContext>(options =>
            options
                .UseSqlite($"Data Source={dbPath}")
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning)));

        // App services
        builder.Services.AddSingleton<DbReadySignal>();
        builder.Services.AddSingleton<AppConfigService>();
        builder.Services.AddSingleton<MonitorStateService>();
        builder.Services.AddSingleton<MultiFileQueueService>();
        builder.Services.AddSingleton<FileProcessingService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<FileProcessingService>());
        builder.Services.AddSingleton<FileWatcherService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<FileWatcherService>());
        builder.Services.AddSingleton<PendingRetryService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<PendingRetryService>());
        builder.Services.AddHostedService<HistoryPruningService>();

        // Blazor Server
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents();

        WebApplication app = builder.Build();
        ILogger<Program> startupLogger = app.Services.GetRequiredService<ILogger<Program>>();

        // Ensure DB is created and migrations applied
        startupLogger.LogInformation("Applying database migrations…");
        using (IServiceScope scope = app.Services.CreateScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
            db.Database.Migrate();
        }
        startupLogger.LogInformation("Database migrations complete. Signalling services.");
        app.Services.GetRequiredService<DbReadySignal>().SetReady();

        // Load config before watchers start
        AppConfigService configService = app.Services.GetRequiredService<AppConfigService>();
        await configService.LoadAsync();

        // Apply forwarded headers from IIS ARR proxy before any other middleware
        app.UseForwardedHeaders();

        // Redirect bare root requests to /monitor/transfers
        app.MapGet("/", () => Results.Redirect("/monitor/transfers"));

        // Export history as pretty-printed JSON (opens in browser tab)
        app.MapGet("/history/json", async (IDbContextFactory<AppDbContext> dbFactory) =>
        {
            await using AppDbContext db = dbFactory.CreateDbContext();
            List<OperationHistory> entries = await db.OperationHistory
                .OrderByDescending(h => h.Timestamp)
                .ToListAsync();

            string json = System.Text.Json.JsonSerializer.Serialize(entries, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            });
            return Results.Content(json, "application/json");
        });

        // IIS reverse-proxy base path
        app.UsePathBase("/monitor");
        app.UseRouting();

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
        }

        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode();

        await app.RunAsync();
    }
}
