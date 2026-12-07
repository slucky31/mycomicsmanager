using Application.FeedImports;
using Application.FeedImports.Analyze;
using Application.Interfaces;
using Domain.FeedImports;
using Domain.Settings;
using Hangfire;
using Microsoft.Extensions.Options;
using Web.Infrastructure;
using Web.Services;

namespace Web.Configuration;

public static class FeedImportConfiguration
{
    // Hoster pages and file servers answer a browser.
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    public static IServiceCollection AddFeedImport(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FeedImportSettings>()
            .Bind(configuration.GetSection("FeedImport"))
            .Validate(cfg => !cfg.Enabled || !string.IsNullOrWhiteSpace(cfg.UserEmail), "FeedImport:UserEmail is required when FeedImport:Enabled is true")
            .Validate(cfg => FeedImportSyncJob.IsValidInterval(cfg.SyncIntervalMinutes), "FeedImport:SyncIntervalMinutes must be between 1 and 59, or a multiple of 60 up to 1440")
            .Validate(cfg => cfg.DownloadIdleTimeout > TimeSpan.Zero, "FeedImport:DownloadIdleTimeout must be positive")
            .Validate(cfg => cfg.DownloadTimeout > TimeSpan.Zero && cfg.DownloadTimeout < FeedImportConstants.StaleDownloadDelay,
                $"FeedImport:DownloadTimeout must be positive and shorter than {FeedImportConstants.StaleDownloadDelay.TotalMinutes} minutes")
            .ValidateOnStart();

        services.AddOptions<MinifluxSettings>()
            .Bind(configuration.GetSection("Miniflux"))
            .Validate<IOptions<FeedImportSettings>>(
                (cfg, feedImport) => !feedImport.Value.Enabled || IsHttpUri(cfg.BaseUrl),
                "Miniflux:BaseUrl must be an absolute http(s) URL when FeedImport:Enabled is true")
            .Validate<IOptions<FeedImportSettings>>(
                (cfg, feedImport) => !feedImport.Value.Enabled || !string.IsNullOrWhiteSpace(cfg.ApiKey),
                "Miniflux:ApiKey is required when FeedImport:Enabled is true (env: Miniflux__ApiKey)")
            .Validate<IOptions<FeedImportSettings>>(
                (cfg, feedImport) => !feedImport.Value.Enabled || !string.IsNullOrWhiteSpace(cfg.CategoryName),
                "Miniflux:CategoryName is required when FeedImport:Enabled is true")
            .ValidateOnStart();

        // Miniflux is reached over the internal Docker network (http://miniflux:8080): plain HTTP is accepted,
        // but only towards the single configured host.
        services.AddHttpClient<IMinifluxClient, MinifluxClient>((sp, client) =>
        {
            var miniflux = sp.GetRequiredService<IOptions<MinifluxSettings>>().Value;
            if (IsHttpUri(miniflux.BaseUrl))
            {
                client.BaseAddress = WithTrailingSlash(miniflux.BaseUrl!);
            }
            if (!string.IsNullOrWhiteSpace(miniflux.ApiKey))
            {
                client.DefaultRequestHeaders.Add("X-Auth-Token", miniflux.ApiKey);
            }
            client.Timeout = TimeSpan.FromSeconds(30);
        })
            .AddHttpMessageHandler(sp =>
            {
                var baseUrl = sp.GetRequiredService<IOptions<MinifluxSettings>>().Value.BaseUrl;
                var allowedHosts = IsHttpUri(baseUrl)
                    ? new HashSet<string>([baseUrl!.Host], StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                return new SsrfGuardHandler(sp.GetRequiredService<ILogger<SsrfGuardHandler>>(), allowedHosts, allowHttp: baseUrl?.Scheme == Uri.UriSchemeHttp);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        // Article pages: only the feed sites listed in FeedImport:AllowedSourceHosts (subdomains included), HTTPS only.
        services.AddHttpClient<IArticlePageFetcher, ArticlePageFetcher>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", BrowserUserAgent);
            client.Timeout = TimeSpan.FromSeconds(30);
        })
            .AddHttpMessageHandler(sp =>
            {
                var sourceHosts = sp.GetRequiredService<IOptions<FeedImportSettings>>().Value.AllowedSourceHosts;
                return new SsrfGuardHandler(sp.GetRequiredService<ILogger<SsrfGuardHandler>>(), new HashSet<string>(sourceHosts, StringComparer.OrdinalIgnoreCase), allowSubdomains: true);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        services.AddOptions<DebridLinkSettings>()
            .Bind(configuration.GetSection("DebridLink"))
            .Validate(cfg => cfg.BaseUrl is { IsAbsoluteUri: true } && cfg.BaseUrl.Scheme == Uri.UriSchemeHttps, "DebridLink:BaseUrl must be an absolute https URL")
            .ValidateOnStart();

        // Debrid-Link API: a single fixed host, HTTPS only. Without DebridLink:ApiKey downloads are simply not started.
        services.AddHttpClient<IDebridLinkClient, DebridLinkClient>((sp, client) =>
        {
            var debridLink = sp.GetRequiredService<IOptions<DebridLinkSettings>>().Value;
            client.BaseAddress = WithTrailingSlash(debridLink.BaseUrl);
            client.Timeout = TimeSpan.FromSeconds(60);
        })
            .AddHttpMessageHandler(sp =>
            {
                var baseUrl = sp.GetRequiredService<IOptions<DebridLinkSettings>>().Value.BaseUrl;
                return new SsrfGuardHandler(sp.GetRequiredService<ILogger<SsrfGuardHandler>>(), new HashSet<string>([baseUrl.Host], StringComparer.OrdinalIgnoreCase));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        // Free download pages (when Debrid-Link refuses the link): FreeDownload:Hosts only, checked by the client,
        // which reads the redirect to the file instead of following it. No cookie kept between two downloads.
        services.AddOptions<FreeDownloadSettings>()
            .Bind(configuration.GetSection("FreeDownload"))
            .Validate(cfg => cfg.MaxWait > TimeSpan.Zero, "FreeDownload:MaxWait must be positive")
            .Validate(cfg => cfg.MinInterval >= TimeSpan.Zero, "FreeDownload:MinInterval must not be negative")
            .Validate(cfg => cfg.MaxHostWait >= TimeSpan.Zero, "FreeDownload:MaxHostWait must not be negative")
            .ValidateOnStart();
        services.AddSingleton<FreeDownloadThrottle>();
        services.AddScoped<IFreeDownloadQueue, FreeDownloadQueue>();
        services.AddHttpClient<IFreeDownloadClient, FreeDownloadClient>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", BrowserUserAgent);
            client.Timeout = TimeSpan.FromSeconds(30);
        })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });

        // Unlocked files: hoster domains (FeedImport:AllowedDownloadHosts), Debrid-Link file servers
        // (DebridLink:DownloadHosts) and free download file servers (FreeDownload:DownloadHosts), subdomains included,
        // HTTPS only. HttpClient.Timeout only covers the headers (ResponseHeadersRead): the body is bounded by
        // FeedImport:DownloadIdleTimeout and FeedImport:DownloadTimeout.
        services.AddHttpClient<IFeedImportFileDownloader, FeedImportFileDownloader>(client =>
        {
            client.DefaultRequestHeaders.Add("User-Agent", BrowserUserAgent);
            client.Timeout = TimeSpan.FromMinutes(5);
        })
            .AddHttpMessageHandler(sp =>
            {
                var hosts = sp.GetRequiredService<IOptions<FeedImportSettings>>().Value.AllowedDownloadHosts
                    .Concat(sp.GetRequiredService<IOptions<DebridLinkSettings>>().Value.DownloadHosts)
                    .Concat(sp.GetRequiredService<IOptions<FreeDownloadSettings>>().Value.DownloadHosts);
                return new SsrfGuardHandler(sp.GetRequiredService<ILogger<SsrfGuardHandler>>(), new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase), allowSubdomains: true);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        services.AddScoped<FeedImportSyncJob>();
        services.AddScoped<HostStatusJob>();
        services.AddScoped<IHostStatusCheck>(sp => sp.GetRequiredService<HostStatusJob>());
        services.AddSingleton<DebridLinkHostCache>();
        services.AddScoped<FeedImportDownloadJob>();
        services.AddScoped<FeedImportHandlers>();
        services.AddScoped<ArticleLinkSources>();
        services.AddScoped<FeedImportNotifier>();
        services.AddScoped<IFeedImportService, FeedImportService>();
        services.AddSingleton<IHostCheckSchedule, HostCheckSchedule>();

        return services;
    }

    public static void ScheduleFeedImportSync(this IServiceProvider services)
    {
        var settings = services.GetRequiredService<IOptions<FeedImportSettings>>().Value;
        var enabled = services.GetRequiredService<IFeatureToggles>().IsEnabled(FeatureToggle.FeedImport);
        FeedImportSyncJob.Schedule(services.GetRequiredService<IRecurringJobManager>(), settings, enabled);
    }

    private static bool IsHttpUri(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static Uri WithTrailingSlash(Uri uri)
    {
        var builder = new UriBuilder(uri);
        if (!builder.Path.EndsWith('/', StringComparison.Ordinal))
        {
            builder.Path += '/';
        }
        return builder.Uri;
    }
}
