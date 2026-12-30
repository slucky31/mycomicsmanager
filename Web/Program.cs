using Application;
using Application.Abstractions.Messaging;
using Application.ComicInfoSearch;
using Application.ImportJobs;
using Application.ImportJobs.Process;
using Application.Interfaces;
using Application.Libraries.RenameLegacyImported;
using Auth0.AspNetCore.Authentication;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using MudBlazor;
using MudBlazor.Services;
using Persistence;
using Serilog;
using Web;
using Web.Components;
using Web.Configuration;
using Web.EndPoints;
using Web.Infrastructure;
using Web.Services;

var builder = WebApplication.CreateBuilder(args);

var configuration = builder.Configuration;

// Config Global Exception Management
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

// Get connection string from configuration
var connectionString = configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("ConnectionStrings:DefaultConnection is missing.");
}

// Config Import settings
var importSection = builder.Configuration.GetSection("Import");
builder.Services.AddOptions<ImportSettings>()
    .Bind(importSection)
    .Validate(cfg => !string.IsNullOrWhiteSpace(cfg.ImportDirectory), "Import:ImportDirectory is required")
    .Validate(cfg => !string.IsNullOrWhiteSpace(cfg.TempDirectory), "Import:TempDirectory is required")
    .ValidateOnStart();

// Config Hangfire with PostgreSQL
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connectionString)));

builder.Services.AddHangfireServer(options =>
{
    options.WorkerCount = 1; // Sequential for RPi4
    options.Queues = ["import", "default"];
});

// Feed import downloads: their own server, so a long (or stuck) download never blocks the sync and the imports.
// One worker: the downloads stay sequential (bandwidth, Debrid-Link quota).
builder.Services.AddHangfireServer(options =>
{
    options.ServerName = $"{Environment.MachineName}:{FeedImportDownloadJob.Queue}";
    options.WorkerCount = 1;
    options.Queues = [FeedImportDownloadJob.Queue];
});

// Free downloads (Debrid-Link refused the link): their own server too, one worker, since the host allows one
// download at a time (FreeDownload:MinInterval between two).
builder.Services.AddHangfireServer(options =>
{
    options.ServerName = $"{Environment.MachineName}:{FeedImportDownloadJob.FreeQueue}";
    options.WorkerCount = 1;
    options.Queues = [FeedImportDownloadJob.FreeQueue];
});

// Config LocalStorage
var localStorageSection = builder.Configuration.GetSection("LocalStorage");
builder.Services.AddOptions<LocalStorageConfiguration>()
    .Bind(localStorageSection)
    .Validate(cfg => !string.IsNullOrWhiteSpace(cfg.RootPath), "LocalStorage:RootPath is required")
    .Validate(cfg => Path.IsPathFullyQualified(cfg.RootPath), "LocalStorage:RootPath must be an absolute path")
    .Validate(cfg => Directory.Exists(cfg.RootPath), "LocalStorage:RootPath does not exist; check the volume is mounted")
    .ValidateOnStart();

// Identifies the application to the book data services it calls.
const string appUserAgent = "MyComicsManager/1.0 (https://github.com/slucky31/mycomicsmanager)";

// Config OpenLibrary settings
var openLibrarySection = configuration.GetSection("OpenLibrary");
builder.Services.AddOptions<OpenLibrarySettings>()
    .Bind(openLibrarySection)
    .ValidateOnStart();

// Config OpenLibrary service for ISBN lookup
builder.Services.AddHttpClient<IOpenLibraryService, OpenLibraryService>(client =>
{
    client.DefaultRequestHeaders.Add(HeaderNames.UserAgent, appUserAgent);
    client.Timeout = TimeSpan.FromSeconds(30);
})
    .AddHttpMessageHandler(sp => new SsrfGuardHandler(
        sp.GetRequiredService<ILogger<SsrfGuardHandler>>(),
        new HashSet<string>(["openlibrary.org", "covers.openlibrary.org"], StringComparer.OrdinalIgnoreCase)))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

// Config BnF catalogue (SRU API) for ISBN lookup: knows almost every French comic
builder.Services.AddOptions<BnfCatalogueSettings>()
    .Bind(configuration.GetSection("BnfCatalogue"))
    .ValidateOnStart();
builder.Services.AddHttpClient<IBnfCatalogueService, BnfCatalogueService>(client =>
{
    client.DefaultRequestHeaders.Add(HeaderNames.UserAgent, appUserAgent);
    client.Timeout = TimeSpan.FromSeconds(30);
})
    .AddHttpMessageHandler(sp => new SsrfGuardHandler(
        sp.GetRequiredService<ILogger<SsrfGuardHandler>>(),
        new HashSet<string>(["catalogue.bnf.fr"], StringComparer.OrdinalIgnoreCase)))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

// Config Google Books settings
var googleBooksSection = configuration.GetSection("GoogleBooks");
builder.Services.AddOptions<GoogleBooksSettings>()
    .Bind(googleBooksSection)
    .Validate(cfg => cfg.BaseUrl is not null, "GoogleBooks:BaseUrl is required")
    .ValidateOnStart();

// Config Google Books service for ISBN lookup (fallback)
builder.Services.AddHttpClient<IGoogleBooksService, GoogleBooksService>(client =>
{
    client.DefaultRequestHeaders.Add(HeaderNames.UserAgent, appUserAgent);
    client.Timeout = TimeSpan.FromSeconds(30);
})
    .AddHttpMessageHandler(sp => new SsrfGuardHandler(
        sp.GetRequiredService<ILogger<SsrfGuardHandler>>(),
        new HashSet<string>(["www.googleapis.com", "books.googleapis.com"], StringComparer.OrdinalIgnoreCase)))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

// Config Bedetheque settings
var bedethequeSection = configuration.GetSection("Bedetheque");
builder.Services.AddOptions<BedethequeSettings>()
    .Bind(bedethequeSection)
    .ValidateOnStart();

// Config Bedetheque HTTP clients
builder.Services.AddHttpClient("Bedetheque", client =>
{
    client.DefaultRequestHeaders.Add(HeaderNames.UserAgent, "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
    client.Timeout = TimeSpan.FromSeconds(30);
})
    .AddHttpMessageHandler(sp => new SsrfGuardHandler(
        sp.GetRequiredService<ILogger<SsrfGuardHandler>>(),
        new HashSet<string>(["www.bedetheque.com"], StringComparer.OrdinalIgnoreCase)))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("SerpApi", client => client.Timeout = TimeSpan.FromSeconds(15))
    .AddHttpMessageHandler(sp => new SsrfGuardHandler(
        sp.GetRequiredService<ILogger<SsrfGuardHandler>>(),
        new HashSet<string>(["serpapi.com"], StringComparer.OrdinalIgnoreCase)))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
// Cloudflare Browser Run loads Bedetheque pages in a browser (45 s navigation timeout, plus a rate-limit retry)
builder.Services.AddHttpClient("BrowserRun", client => client.Timeout = TimeSpan.FromSeconds(90))
    .AddHttpMessageHandler(sp => new SsrfGuardHandler(
        sp.GetRequiredService<ILogger<SsrfGuardHandler>>(),
        new HashSet<string>(["api.cloudflare.com"], StringComparer.OrdinalIgnoreCase)))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

// Config Bedetheque service
builder.Services.AddSingleton<BedethequeCircuit>();
builder.Services.AddScoped<IBedethequeService, BedethequeService>();

// Config Bubble: its Algolia search by ISBN, then its album pages; turned off without Bubble:ApiKey
builder.Services.AddOptions<BubbleSettings>()
    .Bind(configuration.GetSection("Bubble"))
    .ValidateOnStart();
builder.Services.AddHttpClient<IBubbleService, BubbleService>(client =>
{
    client.DefaultRequestHeaders.Add(HeaderNames.UserAgent, appUserAgent);
    client.Timeout = TimeSpan.FromSeconds(30);
})
    .AddHttpMessageHandler(sp => new SsrfGuardHandler(
        sp.GetRequiredService<ILogger<SsrfGuardHandler>>(),
        new HashSet<string>(["www.bubblebd.com", "6a891z72zd-dsn.algolia.net"], StringComparer.OrdinalIgnoreCase)))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

// Config feed import (Miniflux starred entries -> FeedImportDecisions)
builder.Services.AddFeedImport(configuration);

builder.Services
    .AddApplication()
    .AddInfrastructure(connectionString, configuration["LocalStorage:RootPath"]!, configuration);

// Config Serilog: levels from Serilog:MinimumLevel, tunable at runtime by admins (LogLevelSwitches),
// HTTP traffic and business logs in two separate files
var logLevelSwitches = LogLevelSwitches.FromConfiguration(configuration,
    [typeof(Program).Assembly, typeof(ApplicationDependencyInjection).Assembly, typeof(ProjectDependencyInjection).Assembly]);
builder.Services.AddSingleton(logLevelSwitches);
builder.Host.UseSerilog((context, loggerConfiguration) =>
    logLevelSwitches.ApplyTo(loggerConfiguration.ReadFrom.Configuration(context.Configuration))
        .WriteToSplitFiles());

// Config Auth0
var config = configuration.GetSection("Auth0");
builder.Services.AddOptions<Auth0Configuration>()
    .Bind(config)
    .Validate(cfg => !string.IsNullOrWhiteSpace(cfg.ClientId), "Auth0:ClientId is required")
    .Validate(cfg => !string.IsNullOrWhiteSpace(cfg.Domain), "Auth0:Domain is required")
    .ValidateOnStart();

// Add Auth0 services
builder.Services.AddAuth0WebAppAuthentication(options =>
{
    config.Bind(options);
    options.Scope = "openid profile email";
});

builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
    .Configure(options =>
    {
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
    });

// The keys encrypting the auth cookie are kept in PostgreSQL: stored in the container, they were lost
// at each redeploy, signing every user out.
builder.Services.AddDataProtection()
    .SetApplicationName("MyComicsManager")
    .PersistKeysToDbContext<ApplicationDbContext>();

// Register CustomAuthenticationStateProvider
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, CustomAuthenticationStateProvider>();

// Add services to the container.
builder.Services.AddRazorComponents().AddInteractiveServerComponents();

// Config HealthChecks
builder.Services.AddAppHealthChecks(connectionString);

// Config MudBlazor Services
builder.Services.AddMudServices(config =>
{
    config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.BottomRight;
    config.SnackbarConfiguration.PreventDuplicates = false;
    config.SnackbarConfiguration.NewestOnTop = false;
    config.SnackbarConfiguration.ShowCloseIcon = true;
    config.SnackbarConfiguration.VisibleStateDuration = 10000;
    config.SnackbarConfiguration.HideTransitionDuration = 500;
    config.SnackbarConfiguration.ShowTransitionDuration = 500;
    config.SnackbarConfiguration.SnackbarVariant = Variant.Filled;
});

// Config Services
builder.Services.AddScoped<ILibrariesService, LibrariesService>();
builder.Services.AddScoped<BookQueryHandlers>();
builder.Services.AddScoped<BookCommandHandlers>();
builder.Services.AddScoped<IBooksService, BooksService>();
builder.Services.AddScoped<IBookMoveService, BookMoveService>();
builder.Services.AddScoped<IBookMoveWorkflow, BookMoveWorkflow>();
builder.Services.AddScoped<IBookReaderService, BookReaderService>();
builder.Services.AddScoped<IFeatureToggleService, FeatureToggleService>();
builder.Services.AddScoped<ILegacyMigrationService, LegacyMigrationService>();
builder.Services.AddScoped<IIsbnScanService, IsbnScanService>();
builder.Services.AddScoped<IComicInfoSyncService, ComicInfoSyncService>();
builder.Services.AddScoped<IArchiveRefreshService, ArchiveRefreshService>();
builder.Services.AddScoped<ICloudinaryCoversService, CloudinaryCoversService>();
builder.Services.AddScoped<IStatisticsService, StatisticsService>();
builder.Services.AddScoped<IReadingService, ReadingService>();
builder.Services.AddScoped<ISeriesService, SeriesService>();
builder.Services.AddScoped<ImportJobHandlers>();
builder.Services.AddScoped<ProcessImportJobRepositories>();
builder.Services.AddScoped<ProcessImportJobFileProcessors>();
builder.Services.AddScoped<ProcessImportJobExternalServices>();
builder.Services.AddScoped<IImportService, ImportService>();
builder.Services.AddScoped<ICurrentUserService, CurrentUserService>();
builder.Services.AddScoped<LibraryStateService>();
builder.Services.AddScoped<SeriesStateService>();
builder.Services.AddScoped<FeedImportsStateService>();
builder.Services.AddScoped<LibrariesNotifier>();
builder.Services.AddScoped<IHiddenLibrariesService, HiddenLibrariesService>();
builder.Services.AddScoped<PopupAnchorLocator>();
builder.Services.AddScoped<IImportOrchestrator, ImportOrchestrator>();
builder.Services.AddSingleton<IImportJobEnqueuer, HangfireImportJobEnqueuer>();
builder.Services.AddScoped<IIsbnScanOrchestrator, IsbnScanOrchestrator>();
builder.Services.AddSingleton<IIsbnScanJobEnqueuer, HangfireIsbnScanJobEnqueuer>();
builder.Services.AddScoped<IComicInfoSyncOrchestrator, ComicInfoSyncOrchestrator>();
builder.Services.AddSingleton<IComicInfoSyncJobEnqueuer, HangfireComicInfoSyncJobEnqueuer>();
builder.Services.AddScoped<IArchiveRefreshOrchestrator, ArchiveRefreshOrchestrator>();
builder.Services.AddSingleton<IArchiveRefreshJobEnqueuer, HangfireArchiveRefreshJobEnqueuer>();
builder.Services.AddScoped<ICoverMoveOrchestrator, CoverMoveOrchestrator>();
builder.Services.AddSingleton<ICoverMoveJobEnqueuer, HangfireCoverMoveJobEnqueuer>();
builder.Services.AddScoped<ILegacyMigrationOrchestrator, LegacyMigrationOrchestrator>();
builder.Services.AddSingleton<ILegacyMigrationJobEnqueuer, HangfireLegacyMigrationJobEnqueuer>();
builder.Services.AddHostedService<FileWatcherService>();
builder.Services.AddHostedService<LibraryIconsWarmupService>();

// Pauses the open circuits when the app stops, so a deployment keeps the pages where they were (#1342)
builder.Services.AddSingleton<CircuitPauseOnShutdown>();
builder.Services.AddSingleton<CircuitHandler>(sp => sp.GetRequiredService<CircuitPauseOnShutdown>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<CircuitPauseOnShutdown>());

var app = builder.Build();

// Apply pending EF Core migrations automatically on startup
// ponytail: no distributed lock, fine for a single instance; add one (e.g. pg_advisory_lock) if this ever runs with multiple replicas
await using (var migrationScope = app.Services.CreateAsyncScope())
{
    await migrationScope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync(app.Lifetime.ApplicationStopping);

    // The library of the feed imports was called "À trier" before it became "Imported" (#1109).
    await migrationScope.ServiceProvider
        .GetRequiredService<ICommandHandler<RenameLegacyImportedLibrariesCommand, int>>()
        .Handle(new RenameLegacyImportedLibrariesCommand(), CancellationToken.None);
}

// Ensure import and temp directories exist at startup
var importSettings = app.Services.GetRequiredService<IOptions<ImportSettings>>().Value;
Directory.CreateDirectory(importSettings.ImportDirectory);
Directory.CreateDirectory(importSettings.TempDirectory);

// Values chosen in the Settings page (Features), before anything reads them
await app.Services.LoadFeatureTogglesAsync();

// Register (or remove) the recurring Miniflux sync according to the FeedImport feature toggle
app.Services.ScheduleFeedImportSync();

// Refuse to start if a dependency (database, Cloudinary, import directory, ...) is unreachable,
// rather than accepting traffic and failing later on the first request that needs it.
// Degraded checks (optional feed import services: Debrid-Link, Miniflux) only log a warning.
await using (var healthScope = app.Services.CreateAsyncScope())
{
    var healthCheckService = healthScope.ServiceProvider.GetRequiredService<HealthCheckService>();
    var startupHealthReport = await healthCheckService.CheckHealthAsync(app.Lifetime.ApplicationStopping);
    foreach (var entry in startupHealthReport.Entries.Where(e => e.Value.Status == HealthStatus.Degraded))
    {
        Log.Warning("Startup health check degraded: {Check} - {Description}", entry.Key, entry.Value.Description);
    }
    if (startupHealthReport.Status == HealthStatus.Unhealthy)
    {
        var unhealthyEntries = startupHealthReport.Entries.Where(e => e.Value.Status == HealthStatus.Unhealthy).ToList();
        foreach (var entry in unhealthyEntries)
        {
            Log.Fatal("Startup health check failed: {Check} - {Description}", entry.Key, entry.Value.Description);
        }
        var summary = string.Join("; ", unhealthyEntries.Select(e => $"{e.Key}: {e.Value.Description}"));
        throw new InvalidOperationException($"One or more startup health checks failed: {summary}");
    }
}

app.UseSerilogRequestLogging(options => options.GetLevel = (httpContext, _, exception) => LoggingConfiguration.GetRequestLevel(httpContext, exception));

app.UseExceptionHandler();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.UseStaticFiles();
app.UseAntiforgery();

app.UseHangfireDashboard("/hangfire", new DashboardOptions
{
    Authorization = [new HangfireAuthorizationFilter()]
});

// A tab hidden for 2 minutes (the default) pauses its circuit, which resumes when the tab shows again (#1341).
// The browser keeps the page state meanwhile; a field with unsaved changes prevents the pause.
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .WithBrowserOptions(options => options.AddAutoPause());

// Register Accounts Endpoints for Auth0 login/logout
app.RegisterAccountEndpoints();

// Register Books download endpoint
app.RegisterBooksEndpoints();

// Register the download of a failed import's file
app.RegisterImportJobsEndpoints();

app.MapAppHealthChecks();

StartupInfo.Print(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(StartupInfo)));

await app.RunAsync();
