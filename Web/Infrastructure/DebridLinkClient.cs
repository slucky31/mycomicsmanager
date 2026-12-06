using System.Net.Http.Headers;
using System.Text.Json;
using Application.FeedImports;
using Domain.FeedImports;
using Domain.Primitives;
using Microsoft.Extensions.Options;

namespace Web.Infrastructure;

// Debrid-Link API v2 (https://debrid-link.com/api_doc/v2): every answer is {"success": bool, "value" | "error"}.
// The API key is sent with each call except the status page: with a key, Debrid-Link answers another list whose states
// differ from its public status page (katfile down there while up on the page).
internal sealed class DebridLinkClient(
    HttpClient httpClient,
    DebridLinkHostCache hostCache,
    IOptions<DebridLinkSettings> settings,
    ILogger<DebridLinkClient> logger) : IDebridLinkClient
{
    private static readonly Uri s_domainsUri = new("downloader/domains", UriKind.Relative);
    private static readonly Uri s_addUri = new("downloader/add", UriKind.Relative);
    private static readonly Uri s_accountUri = new("account/infos", UriKind.Relative);
    private static readonly Uri s_hostsUri = new("downloader/hosts", UriKind.Relative);
    private static readonly Uri s_limitsUri = new("downloader/limits/all", UriKind.Relative);

    public async Task<Result<IReadOnlyList<string>>> GetSupportedDomainsAsync(CancellationToken cancellationToken = default)
    {
        var value = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, s_domainsUri), cancellationToken);
        if (value.IsFailure)
        {
            return value.Error!;
        }

        if (value.Value.ValueKind != JsonValueKind.Array)
        {
            return FeedImportError.DebridLinkUnavailable;
        }

        IReadOnlyList<string> domains = value.Value.EnumerateArray()
            .Where(d => d.ValueKind == JsonValueKind.String)
            .Select(d => d.GetString()!)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .ToList();
        return Result.Success<IReadOnlyList<string>>(domains);
    }

    // Status page: {"name": "ddl", "type": "host", "status": 0 | 1, "domains": [...]}, 1 = up. Read without the API key,
    // as the public status page is.
    public async Task<Result<IReadOnlyList<DebridLinkHost>>> GetHostsAsync(CancellationToken cancellationToken = default) =>
        hostCache.Get() is { } cached ? Result.Success(cached) : await RefreshHostsAsync(cancellationToken);

    public async Task<Result<IReadOnlyList<DebridLinkHost>>> RefreshHostsAsync(CancellationToken cancellationToken = default)
    {
        var value = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, s_hostsUri), cancellationToken, authenticated: false);
        if (value.IsFailure)
        {
            return value.Error!;
        }

        if (value.Value.ValueKind != JsonValueKind.Array)
        {
            return FeedImportError.DebridLinkUnavailable;
        }

        IReadOnlyList<DebridLinkHost> hosts = value.Value.EnumerateArray().Select(ToHost).OfType<DebridLinkHost>().ToList();
        hostCache.Set(hosts);
        return Result.Success(hosts);
    }

    internal static DebridLinkHost? ToHost(JsonElement host)
    {
        if (host.ValueKind != JsonValueKind.Object || !IsFileHost(host) ||
            !host.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out var state) ||
            !host.TryGetProperty("domains", out var domains) || domains.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var name = host.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString() ?? string.Empty
            : string.Empty;
        var hostDomains = domains.EnumerateArray()
            .Where(d => d.ValueKind == JsonValueKind.String)
            .Select(d => d.GetString()!)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .ToList();
        return hostDomains.Count == 0 ? null : new DebridLinkHost(name, state == 1, hostDomains);
    }

    // The list also holds streaming sites ("type": "stream"): only the file hosts are kept.
    private static bool IsFileHost(JsonElement host) =>
        !host.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() == "host";

    // {"usagePercent": {"current": 0, "value": 100}, "nextResetSeconds": {"current": -1, "value": 82251},
    //  "hosters": [{"name": "katfile", "dayCount": {"current": 0, "value": 50}, "daySize": {"current": 0, "value": 53687091200}}]}
    // "current" is the part used, "value" the allowed one; nextResetSeconds.value is the time left until the daily reset.
    public async Task<Result<DebridLinkLimits>> GetLimitsAsync(CancellationToken cancellationToken = default)
    {
        var value = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, s_limitsUri), cancellationToken);
        if (value.IsFailure)
        {
            return value.Error!;
        }

        return value.Value.ValueKind == JsonValueKind.Object ? ToLimits(value.Value) : FeedImportError.DebridLinkUnavailable;
    }

    internal static DebridLinkLimits ToLimits(JsonElement limits)
    {
        var usage = ReadUsage(limits, "usagePercent");
        var isAccountQuotaReached = usage is { Allowed: > 0 } percent && percent.Used >= percent.Allowed;
        TimeSpan? nextReset = ReadUsage(limits, "nextResetSeconds") is { Allowed: > 0 } reset ? TimeSpan.FromSeconds(reset.Allowed) : null;
        IReadOnlyList<DebridLinkHostLimit> hosts = limits.TryGetProperty("hosters", out var hosters) && hosters.ValueKind == JsonValueKind.Array
            ? hosters.EnumerateArray().Select(ToHostLimit).OfType<DebridLinkHostLimit>().ToList()
            : [];
        return new DebridLinkLimits(isAccountQuotaReached, nextReset, hosts);
    }

    private static DebridLinkHostLimit? ToHostLimit(JsonElement host)
    {
        if (host.ValueKind != JsonValueKind.Object ||
            !host.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String ||
            nameElement.GetString() is not { Length: > 0 } name)
        {
            return null;
        }

        var files = ReadUsage(host, "dayCount");
        var bytes = ReadUsage(host, "daySize");
        return new DebridLinkHostLimit(name, files?.Used ?? 0, files?.Allowed ?? 0, bytes?.Used ?? 0, bytes?.Allowed ?? 0);
    }

    private static (long Used, long Allowed)? ReadUsage(JsonElement parent, string property) =>
        parent.TryGetProperty(property, out var usage) && usage.ValueKind == JsonValueKind.Object &&
        TryReadInt64(usage, "current", out var used) && TryReadInt64(usage, "value", out var allowed)
            ? (used, allowed)
            : null;

    private static bool TryReadInt64(JsonElement parent, string property, out long value)
    {
        value = 0;
        return parent.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
    }

    public async Task<Result> CheckAccountAsync(CancellationToken cancellationToken = default)
    {
        var value = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, s_accountUri), cancellationToken);
        return value.IsSuccess ? Result.Success() : value.Error!;
    }

#pragma warning disable CA1054 // URL comes from the decision links (JSON)
    public async Task<Result<DebridLinkFile>> UnlockAsync(string url, CancellationToken cancellationToken = default)
#pragma warning restore CA1054
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        var value = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, s_addUri) { Content = JsonContent.Create(new { url }) }, cancellationToken);
        if (value.IsFailure)
        {
            return value.Error!;
        }

        // A folder link returns an array of links: the decision describes a single file, the first one is used.
        var link = value.Value.ValueKind == JsonValueKind.Array && value.Value.GetArrayLength() > 0
            ? value.Value[0]
            : value.Value;
        return ToFile(link);
    }

    internal Result<DebridLinkFile> ToFile(JsonElement link)
    {
        if (link.ValueKind != JsonValueKind.Object ||
            !link.TryGetProperty("downloadUrl", out var downloadUrl) ||
            downloadUrl.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(downloadUrl.GetString(), UriKind.Absolute, out var downloadUri))
        {
            logger.LogWarning("Debrid-Link returned a link without a valid downloadUrl");
            return FeedImportError.DebridLinkUnavailable;
        }

        var name = link.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString() ?? string.Empty
            : string.Empty;
        long? size = link.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var bytes) && bytes > 0
            ? bytes
            : null;
        return new DebridLinkFile(name, size, downloadUri);
    }

    // Error codes listed in the API documentation ("Errors" table).
    internal static TError MapError(string? code) => code switch
    {
        "badToken" => FeedImportError.DebridLinkUnauthorized,
        "maxLink" or "maxData" => FeedImportError.DebridLinkQuotaReached,
        "maxLinkHost" or "maxDataHost" => FeedImportError.DebridLinkHostQuotaReached,
        "fileNotFound" or "fileNotAvailable" or "infringingFile" or "badFileUrl" or "badFilePassword"
            => WithCode(FeedImportError.DebridLinkFileUnavailable, code),
        "hostNotValid" or "notFreeHost" or "maintenanceHost" or "notDebrid"
            => WithCode(FeedImportError.DebridLinkHostNotSupported, code),
        null or "" => FeedImportError.DebridLinkUnavailable,
        _ => WithCode(FeedImportError.DebridLinkUnavailable, code)
    };

    private static TError WithCode(TError error, string code) => new(error.Code, $"{error.Description} ({code})");

    private async Task<Result<JsonElement>> SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken, bool authenticated = true)
    {
        try
        {
            using var request = createRequest();
            var apiKey = settings.Value.ApiKey;
            if (authenticated && !string.IsNullOrWhiteSpace(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            using var response = await httpClient.SendAsync(request, cancellationToken);
            var body = await ReadBodyAsync(response, cancellationToken);
            if (body is { } json &&
                json.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True &&
                json.TryGetProperty("value", out var value))
            {
                return value.Clone();
            }

            var code = body is { } error && error.TryGetProperty("error", out var errorCode) && errorCode.ValueKind == JsonValueKind.String
                ? errorCode.GetString()
                : null;
            logger.LogWarning("Debrid-Link returned {StatusCode} for {Uri}: {ErrorCode}",
                (int)response.StatusCode, response.RequestMessage?.RequestUri?.AbsolutePath, code ?? "(no error code)");
            return MapError(code);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
                                   || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Debrid-Link request failed");
            return FeedImportError.DebridLinkUnavailable;
        }
    }

    private static async Task<JsonElement?> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        using var document = JsonDocument.Parse(text);
        return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
    }
}
