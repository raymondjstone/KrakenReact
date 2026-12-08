using System.Diagnostics;
using Hangfire;
using Hangfire.SqlServer;
using KrakenReact.Server.Analysis;
using KrakenReact.Server.Data;
using KrakenReact.Server.Hubs;
using KrakenReact.Server.Services;
using KrakenReact.Server.Tax;
using Microsoft.EntityFrameworkCore;
using Serilog;

// Global reference to Vite process for proper cleanup on shutdown
Process? viteProcess = null;

var builder = WebApplication.CreateBuilder(args);
builder.Environment.WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot");

// Load local config (not committed to git) for connection strings / secrets
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);

// Serilog
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .WriteTo.Console()
    .CreateLogger();
builder.Host.UseSerilog();

// EF Core
builder.Services.AddDbContextFactory<KrakenDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("EFDB"),
        sql => sql
            .CommandTimeout(120)
            .EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null)));

// Hangfire — uses the same SQL Server database, creates its own [HangFire] schema
var hangfireConnStr = builder.Configuration.GetConnectionString("EFDB")!;
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(hangfireConnStr, new SqlServerStorageOptions
    {
        CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
        SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
        QueuePollInterval = TimeSpan.Zero,
        UseRecommendedIsolationLevel = true,
        DisableGlobalLocks = true
    }));
// Slower heartbeat and schedule-polling intervals to reduce baseline write rate on the
// Kraken DB — the SQL host shares disk with two other Hangfire instances and was hitting
// PREEMPTIVE_OS_FLUSHFILEBUFFERS waits on every heartbeat UPDATE.
builder.Services.AddHangfireServer(opts =>
{
    opts.HeartbeatInterval        = TimeSpan.FromMinutes(1);   // was 30 s default
    opts.ServerCheckInterval      = TimeSpan.FromMinutes(10);  // was 5 min default
    opts.SchedulePollingInterval  = TimeSpan.FromSeconds(30);  // was 15 s default
});
builder.Services.AddTransient<DailyPriceRefreshJob>();
builder.Services.AddTransient<PredictionJob>();
builder.Services.AddTransient<StalePredictionRefreshJob>();
builder.Services.AddTransient<PortfolioSnapshotJob>();
builder.Services.AddTransient<DcaJob>();
builder.Services.AddTransient<ScheduledOrderJob>();
builder.Services.AddTransient<StopLossTakeProfitJob>();
builder.Services.AddTransient<DrawdownAlertJob>();
builder.Services.AddTransient<MultiTfPredictionJob>();
builder.Services.AddTransient<BracketMonitorJob>();
builder.Services.AddTransient<SmartRepriceJob>();
builder.Services.AddTransient<MinuteCandleJob>();
builder.Services.AddTransient<HangfireCleanupJob>();
builder.Services.AddTransient<MicroTradeJob>();

// Data access
builder.Services.AddSingleton<DbMethods>();

// Services
builder.Services.AddSingleton<TradingStateService>();
builder.Services.AddSingleton<KrakenReact.Server.Hubs.BookSubscriptions>();
OrderPriceGuard.MaxDeviationPct = Math.Clamp(builder.Configuration.GetValue<decimal?>("Orders:PriceGuardPct") ?? 5m, 0m, 50m);
KrakenRestService.RequestTimeout = TimeSpan.FromSeconds(Math.Clamp(builder.Configuration.GetValue<int?>("Kraken:RequestTimeoutSeconds") ?? 60, 10, 300));
builder.Services.AddSingleton<KrakenRestService>();
builder.Services.AddSingleton<IOrderGateway>(sp => sp.GetRequiredService<KrakenRestService>());
builder.Services.AddSingleton<PriceChangeService>();
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddSingleton<INotifier>(sp => sp.GetRequiredService<NotificationService>());
builder.Services.AddSingleton<AutoOrderService>();
builder.Services.AddSingleton<DelistedPriceService>();
builder.Services.AddSingleton<SqlTimeoutDiagnostics>();
builder.Services.AddSingleton<MarketAnalysisService>();
builder.Services.AddSingleton<TaxReportService>();

// Never let an unhandled exception in a background service tear down the whole host.
// A transient loss of internet connectivity (e.g. the Kraken WebSocket feeds becoming
// unreachable) used to bubble up out of a BackgroundService and, with the .NET default
// of BackgroundServiceExceptionBehavior.StopHost, stop the entire container. The feeds
// below are written to retry and resume on their own, so the host must stay alive.
builder.Services.Configure<HostOptions>(opts =>
{
    opts.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});

// Background services
builder.Services.AddHostedService<BackgroundTaskService>();
builder.Services.AddHostedService<KrakenWebSocketV1Service>();
builder.Services.AddSingleton<KrakenWebSocketV2Service>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<KrakenWebSocketV2Service>());
builder.Services.AddHostedService<PriceSnapshotService>();

// Controllers + SignalR
builder.Services.AddControllers();
builder.Services.AddSignalR();
// The trades, orders, ledger and price lists are large JSON payloads that compress very well (SignalR's
// WebSocket frames are unaffected). Brotli where the browser supports it, gzip otherwise.
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
});
builder.Services.AddHttpClient();

// CORS for React dev server + production origins (configurable via "Cors:AllowedOrigins")
var defaultOrigins = new[] { "http://localhost:5173", "http://localhost:3000", "https://awakethekraken", "http://awakethekraken" };
var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>();
var allowedOrigins = defaultOrigins.Concat(configuredOrigins).Distinct().ToArray();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

builder.Services.AddOpenApi();

var app = builder.Build();

Log.Information("[Startup] Listening on {Urls}; allowed CORS/hub origins: {Origins}",
    builder.Configuration["urls"] ?? builder.Configuration["ASPNETCORE_URLS"] ?? "(default)",
    string.Join(", ", allowedOrigins));

// Automatically detect schema changes and apply migrations or create missing tables
try
{
    AutoMigrationService.EnsureDatabaseSchema(app.Services);
}
catch (Exception ex)
{
    Log.Error(ex, "Error ensuring database schema");
    throw;
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    var clientDir = Path.Combine(app.Environment.ContentRootPath, "..", "krakenreact.client");
    viteProcess = new Process
    {
        StartInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c npm run dev",
            WorkingDirectory = clientDir,
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        }
    };
    viteProcess.Start();
    Log.Information("Started Vite dev server (PID: {ProcessId})", viteProcess.Id);

    app.Lifetime.ApplicationStopping.Register(() =>
    {
        try
        {
            if (viteProcess != null && !viteProcess.HasExited)
            {
                Log.Information("Killing Vite dev server (PID: {ProcessId})", viteProcess.Id);
                viteProcess.Kill(entireProcessTree: true);
                viteProcess.WaitForExit(5000);
                viteProcess.Dispose();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error killing Vite process");
        }
    });
}

// Host allowlist (opt-in) against DNS rebinding; runs first so nothing else sees a request for an unknown host
var allowedHosts = AllowedHostsMiddleware.Parse(builder.Configuration["Security:AllowedHosts"]);
if (allowedHosts.Length > 0)
    app.UseMiddleware<AllowedHostsMiddleware>((IEnumerable<string>)allowedHosts);
else
    Log.Warning("[Security] Security:AllowedHosts is not set — any Host name is accepted. Set it (e.g. Security__AllowedHosts=localhost,myserver) to block DNS-rebinding attacks.");

app.UseResponseCompression();
app.UseCors();
// State-changing API calls must carry the app's own header (blocks cross-site request forgery; no login needed)
app.UseMiddleware<RequireClientHeaderMiddleware>();
// CORS does not cover WebSockets: without this, any website open in the browser could connect to the live-updates hub and read
// balances and orders. Only this app's own origins (and the configured CORS origins) may connect.
app.UseMiddleware<HubOriginMiddleware>("/tradingHub", (IEnumerable<string>)allowedOrigins, (IEnumerable<string>)allowedHosts);

// Hangfire dashboard — Authorization = [] allows access from Docker/reverse proxy (no localhost restriction)
app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    IsReadOnlyFunc = _ => false,
    Authorization = []
});

// Schedule the recurring price download job from the time stored in the database.
// Change the time via Settings → Schedule in the app UI.
app.Lifetime.ApplicationStarted.Register(() =>
{
    try
    {
        var dbFactory = app.Services.GetRequiredService<IDbContextFactory<KrakenDbContext>>();
        using var db = dbFactory.CreateDbContext();
        var timeSetting = db.AppSettings.FirstOrDefault(s => s.Key == "PriceDownloadTime");
        var cron = TimeToCron(timeSetting?.Value ?? "04:00");
        var manager = app.Services.GetRequiredService<IRecurringJobManager>();
        manager.AddOrUpdate<DailyPriceRefreshJob>(
            "daily-price-download",
            job => job.ExecuteAsync(CancellationToken.None),
            cron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Local });
        Log.Information("[Hangfire] Daily price download scheduled at {Time} (cron: {Cron})", timeSetting?.Value ?? "04:00", cron);

        // One-off: re-fetch and correct the stored daily candles (older versions saved each day's still-forming candle). Delayed so
        // the symbol and price lists are loaded first; if they are not, the job leaves the flag unset and the next daily run retries.
        if (db.AppSettings.FirstOrDefault(s => s.Key == DailyPriceRefreshJob.RepairFlagKey)?.Value != "true")
        {
            app.Services.GetRequiredService<IBackgroundJobClient>().Schedule<DailyPriceRefreshJob>(
                job => job.ExecuteAsync(CancellationToken.None), TimeSpan.FromMinutes(10));
            Log.Information("[Hangfire] Daily candle repair scheduled in 10 minutes");
        }

        // Schedule prediction job from DB setting (default 05:00)
        var predTimeSetting = db.AppSettings.FirstOrDefault(s => s.Key == "PredictionJobTime");
        var predCron = TimeToCron(predTimeSetting?.Value ?? "05:00");
        manager.AddOrUpdate<PredictionJob>(
            "daily-prediction",
            job => job.ExecuteAsync(CancellationToken.None),
            predCron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Local });
        Log.Information("[Hangfire] ML prediction job scheduled at {Time} (cron: {Cron})", predTimeSetting?.Value ?? "05:00", predCron);

        // Schedule nightly portfolio snapshot at 23:55 local time
        // One-minute candles can only be collected forwards: Kraken serves at most 720 OHLC bars, so
        // anything older than twelve hours is gone for good. The interval must stay comfortably under
        // that or every restart tears an unrecoverable hole in the series.
        var minuteEnabled = db.AppSettings.FirstOrDefault(s => s.Key == "MinuteCandleCollectionEnabled")?.Value;
        if (!string.Equals(minuteEnabled, "false", StringComparison.OrdinalIgnoreCase))
        {
            var minuteMinsSetting = db.AppSettings.FirstOrDefault(s => s.Key == "MinuteCandleIntervalMinutes")?.Value;
            var minuteMins = int.TryParse(minuteMinsSetting, out var m) ? Math.Clamp(m, 5, 240) : 10;
            manager.AddOrUpdate<MinuteCandleJob>(
                "minute-candle-collection",
                job => job.ExecuteAsync(CancellationToken.None),
                CronSchedules.EveryMinutes(minuteMins),
                new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
            Log.Information("[Hangfire] Minute-candle collection scheduled every {Mins} min", minuteMins);
        }
        else
        {
            manager.RemoveIfExists("minute-candle-collection");
            Log.Information("[Hangfire] Minute-candle collection is disabled by setting");
        }

        // Hangfire never expires failed jobs, so a persistently failing job grows these tables
        // without bound. Runs in the small hours, when the server has least to contend with.
        manager.AddOrUpdate<HangfireCleanupJob>(
            "hangfire-failed-job-cleanup",
            job => job.ExecuteAsync(CancellationToken.None),
            "40 3 * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        Log.Information("[Hangfire] Failed-job cleanup scheduled at 03:40 UTC");

        manager.AddOrUpdate<PortfolioSnapshotJob>(
            "portfolio-snapshot",
            job => job.ExecuteAsync(),
            "55 23 * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Local });
        Log.Information("[Hangfire] Portfolio snapshot scheduled at 23:55");

        // Schedule stale-prediction auto-refresh job
        var autoRefreshSetting = db.AppSettings.FirstOrDefault(s => s.Key == "PredictionAutoRefreshIntervalMinutes");
        var autoRefreshMins = autoRefreshSetting != null && int.TryParse(autoRefreshSetting.Value, out var arm) && arm >= 5 ? arm : 15;
        var autoRefreshCron = IntervalToCron(autoRefreshMins);
        manager.AddOrUpdate<StalePredictionRefreshJob>(
            "stale-prediction-refresh",
            job => job.ExecuteAsync(CancellationToken.None),
            autoRefreshCron,
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        Log.Information("[Hangfire] Stale prediction refresh scheduled every {Mins} min (cron: {Cron})", autoRefreshMins, autoRefreshCron);

        // Schedule stop-loss/take-profit check every 5 minutes.
        // Offset to :02/:07/:12... — ScheduledOrderJob and BracketMonitorJob already claim every
        // :00, so landing here instead of "*/5" spreads the DB load across the minute rather than
        // stacking four jobs onto the same tick.
        manager.AddOrUpdate<StopLossTakeProfitJob>(
            "stop-loss-take-profit",
            job => job.ExecuteAsync(CancellationToken.None),
            "2-59/5 * * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        Log.Information("[Hangfire] Stop-loss/take-profit check scheduled every 5 minutes (offset :02)");

        // Schedule daily drawdown alert at 08:00 local time
        manager.AddOrUpdate<DrawdownAlertJob>(
            "drawdown-alert",
            job => job.ExecuteAsync(CancellationToken.None),
            "0 8 * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Local });
        Log.Information("[Hangfire] Drawdown alert scheduled at 08:00");

        // Auto-cancel stale orders — runs once daily at 09:00 local time
        manager.AddOrUpdate<AutoCancelJob>(
            "auto-cancel-orders",
            job => job.ExecuteAsync(CancellationToken.None),
            "0 9 * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Local });
        Log.Information("[Hangfire] Auto-cancel stale orders scheduled at 09:00");

        // Scheduled one-time orders — check every minute
        manager.AddOrUpdate<ScheduledOrderJob>(
            "scheduled-orders",
            job => job.ExecuteAsync(CancellationToken.None),
            "* * * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        Log.Information("[Hangfire] Scheduled orders job registered (every minute)");

        // Bracket order monitor — check every minute for parent fill and OCO management
        manager.AddOrUpdate<BracketMonitorJob>(
            "bracket-monitor",
            job => job.ExecuteAsync(CancellationToken.None),
            "* * * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        Log.Information("[Hangfire] Bracket monitor job registered (every minute)");

        // Smart limit order repricing — check every 5 minutes, offset to :03/:08/:13... (see
        // stop-loss-take-profit above for why these no longer sit on "*/5")
        manager.AddOrUpdate<SmartRepriceJob>(
            "smart-reprice",
            job => job.ExecuteAsync(CancellationToken.None),
            "3-59/5 * * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        Log.Information("[Hangfire] Smart reprice job registered (every 5 minutes, offset :03)");

        // Micro trading — 24h-drop entry detector and buy/sell fill monitor, every 15 minutes,
        // offset to :07/:22/:37/:52 so it never lands on the same tick as the 5-minute jobs above
        manager.AddOrUpdate<MicroTradeJob>(
            "micro-trade",
            job => job.ExecuteAsync(CancellationToken.None),
            "7-59/15 * * * *",
            new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        Log.Information("[Hangfire] Micro trade job registered (every 15 minutes, offset :07)");

        // Restore rebalance schedule jobs from DB
        var rebalSchedules = db.RebalanceSchedules.Where(s => s.Active).ToList();
        var restored = 0;
        foreach (var sched in rebalSchedules)
        {
            // One schedule with a bad cron (saved before cron was validated) must not stop the ones after it being restored
            if (!InputRules.IsValidCron(sched.CronExpression, out var cronError))
            {
                Log.Warning("[Hangfire] Rebalance schedule {Id} not restored — {Error}", sched.Id, cronError);
                continue;
            }
            try
            {
                manager.AddOrUpdate<RebalanceJob>(
                    $"rebal-{sched.Id}",
                    job => job.ExecuteAsync(sched.Id, CancellationToken.None),
                    sched.CronExpression,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Local });
                restored++;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Hangfire] Rebalance schedule {Id} could not be restored", sched.Id);
            }
        }
        Log.Information("[Hangfire] Restored {Count} of {Total} rebalance schedule(s)", restored, rebalSchedules.Count);

        // Re-register active DCA rules so every one runs in local time (rules saved before that change were stored as UTC)
        var dcaRules = db.DcaRules.Where(r => r.Active).ToList();
        var dcaRestored = 0;
        foreach (var rule in dcaRules)
        {
            if (!InputRules.IsValidCron(rule.CronExpression, out var cronError))
            {
                Log.Warning("[Hangfire] DCA rule {Id} not restored — {Error}", rule.Id, cronError);
                continue;
            }
            try
            {
                manager.AddOrUpdate<DcaJob>(
                    $"dca-{rule.Id}",
                    job => job.ExecuteAsync(rule.Id, CancellationToken.None),
                    rule.CronExpression,
                    new RecurringJobOptions { TimeZone = TimeZoneInfo.Local });
                dcaRestored++;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Hangfire] DCA rule {Id} could not be restored", rule.Id);
            }
        }
        Log.Information("[Hangfire] Restored {Count} of {Total} DCA rule(s)", dcaRestored, dcaRules.Count);
    }
    catch (Exception ex)
    {
        Log.Error(ex, "[Hangfire] Failed to schedule Hangfire jobs");
    }
});

static string TimeToCron(string hhmm)
{
    var parts = hhmm.Split(':');
    if (parts.Length == 2 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m)
        && h is >= 0 and <= 23 && m is >= 0 and <= 59)
        return $"{m} {h} * * *";
    return "0 4 * * *";
}

static string IntervalToCron(int intervalMins) => CronSchedules.EveryMinutes(intervalMins, offsetMinute: 1);

// Log static file diagnostics
var webRoot = app.Environment.WebRootPath;
var contentRoot = app.Environment.ContentRootPath;
Log.Information("ContentRootPath: {ContentRoot}", contentRoot);
Log.Information("WebRootPath: {WebRoot}", webRoot);
if (!string.IsNullOrEmpty(webRoot) && Directory.Exists(webRoot))
{
    var files = Directory.GetFiles(webRoot, "*", SearchOption.AllDirectories);
    Log.Information("wwwroot contains {Count} files", files.Length);
    foreach (var f in files.Take(10))
        Log.Information("  {File}", f);
}
else
{
    Log.Warning("wwwroot directory does not exist at: {WebRoot}", webRoot);
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapControllers();
app.MapHub<TradingHub>("/tradingHub");
app.MapFallbackToFile("index.html");

app.Run();
