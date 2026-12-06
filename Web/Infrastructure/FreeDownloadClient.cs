using System.Globalization;
using System.Net;
using Application.FeedImports;
using Application.FeedImports.Download;
using Domain.Extensions;
using Domain.FeedImports;
using Domain.Primitives;
using Microsoft.Extensions.Options;

namespace Web.Infrastructure;

// Follows a free download page like a browser: page, "Free Download", countdown waited in full, then
// "Create Download Link", which redirects to the file. Only FreeDownload:Hosts pages are requested (HTTPS),
// and the redirect is never followed here: the file is downloaded by FeedImportFileDownloader. Two free downloads
// of a host are FreeDownload:MinInterval apart (FreeDownloadThrottle).
internal sealed class FreeDownloadClient(
    HttpClient httpClient,
    IOptions<FreeDownloadSettings> settings,
    FreeDownloadThrottle throttle,
    ILogger<FreeDownloadClient> logger,
    TimeProvider timeProvider) : IFreeDownloadClient
{
    // The countdown is checked by the server: posting right at the end may be refused.
    internal static readonly TimeSpan WaitMargin = TimeSpan.FromSeconds(2);

    public async Task<Result<DebridLinkFile>> ResolveAsync(Uri pageUrl, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pageUrl);
        if (!pageUrl.IsAbsoluteUri || pageUrl.Scheme != Uri.UriSchemeHttps || !pageUrl.Host.IsSameOrSubdomainOf(settings.Value.Hosts))
        {
            return Failed($"{pageUrl.Host} not in FreeDownload:Hosts");
        }

        var pause = throttle.WaitBefore(pageUrl.Host);
        if (pause > TimeSpan.Zero)
        {
            logger.LogInformation("Free download of {Host}: waiting {Seconds:0} s since the previous one", pageUrl.Host, pause.TotalSeconds);
            await Task.Delay(pause, timeProvider, cancellationToken);
        }

        try
        {
            return await FollowAsync(pageUrl, new CookieJar(), cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Free download page of {Host} could not be reached", pageUrl.Host);
            return Failed("host unreachable");
        }
    }

    private async Task<Result<DebridLinkFile>> FollowAsync(Uri pageUrl, CookieJar cookies, CancellationToken cancellationToken)
    {
        var page = await ReadPageAsync(pageUrl, cookies, null, cancellationToken);
        if (page.IsFailure)
        {
            return page.Error!;
        }

        var start = FreeDownloadPage.ReadForm(page.Value, FreeDownloadPage.StartOp);
        if (start.IsFailure)
        {
            return start.Error!;
        }

        var countdown = await ReadPageAsync(pageUrl, cookies, start.Value!.Fields, cancellationToken);
        if (countdown.IsFailure)
        {
            return countdown.Error!;
        }

        var link = FreeDownloadPage.ReadForm(countdown.Value, FreeDownloadPage.LinkOp);
        if (link.IsFailure)
        {
            return link.Error!;
        }

        var wait = TimeSpan.FromSeconds(link.Value!.WaitSeconds);
        if (wait > settings.Value.MaxWait)
        {
            return Failed(string.Create(CultureInfo.InvariantCulture, $"wait of {wait.TotalSeconds:0} s over FreeDownload:MaxWait"));
        }

        if (wait > TimeSpan.Zero)
        {
            logger.LogInformation("Free download of {Host}: waiting for the {Seconds} s countdown", pageUrl.Host, link.Value.WaitSeconds);
            await Task.Delay(wait + WaitMargin, timeProvider, cancellationToken);
        }

        return await CreateLinkAsync(pageUrl, cookies, link.Value.Fields, cancellationToken);
    }

    public void NoteDownloadEnded(Uri pageUrl)
    {
        ArgumentNullException.ThrowIfNull(pageUrl);
        throttle.Hold(pageUrl.Host, settings.Value.MinInterval);
    }

    // "Create Download Link": a redirect to the file.
    private async Task<Result<DebridLinkFile>> CreateLinkAsync(
        Uri pageUrl, CookieJar cookies, IReadOnlyList<KeyValuePair<string, string>> fields, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(pageUrl, cookies, fields);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        cookies.Keep(response);
        var location = response.Headers.Location;
        if (!IsRedirect(response.StatusCode) || location is null)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return FreeDownloadPage.HasCaptcha(body)
                ? FeedImportError.FreeDownloadCaptcha
                : Failed(string.Create(CultureInfo.InvariantCulture, $"no download link, HTTP {(int)response.StatusCode}"));
        }

        var fileUrl = location.IsAbsoluteUri ? location : new Uri(pageUrl, location);
        if (fileUrl.Scheme != Uri.UriSchemeHttps)
        {
            return Failed("download link not in HTTPS");
        }

        // A link was handed out: the next one waits, even if this file is never downloaded.
        throttle.Hold(pageUrl.Host, settings.Value.MinInterval);
        logger.LogInformation("Free download of {Host}: file served by {FileHost}", pageUrl.Host, fileUrl.Host);
        return new DebridLinkFile(FileNameOf(fileUrl) ?? FileNameOf(pageUrl) ?? string.Empty, null, fileUrl);
    }

    // GET the page (fields null) or POST its form; the page itself must be served (200).
    private async Task<Result<string>> ReadPageAsync(
        Uri pageUrl, CookieJar cookies, IReadOnlyList<KeyValuePair<string, string>>? fields, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(pageUrl, cookies, fields);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        cookies.Keep(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return FeedImportError.DebridLinkFileUnavailable;
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            return Failed(string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)response.StatusCode}"));
        }

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    private static HttpRequestMessage CreateRequest(Uri pageUrl, CookieJar cookies, IReadOnlyList<KeyValuePair<string, string>>? fields)
    {
        var request = fields is null
            ? new HttpRequestMessage(HttpMethod.Get, pageUrl)
            : new HttpRequestMessage(HttpMethod.Post, pageUrl) { Content = new FormUrlEncodedContent(fields) };
        if (fields is not null)
        {
            request.Headers.Referrer = pageUrl;
        }

        cookies.AddTo(request);
        return request;
    }

    private static bool IsRedirect(HttpStatusCode status) => (int)status is >= 300 and < 400;

    private static string? FileNameOf(Uri url)
    {
        var name = Uri.UnescapeDataString(url.Segments[^1]).Trim('/');
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static TError Failed(string reason) =>
        new(FeedImportError.FreeDownloadFailed.Code, $"{FeedImportError.FreeDownloadFailed.Description} ({reason})");

    // The cookies of one free download (the handler does not keep any: UseCookies = false).
    private sealed class CookieJar
    {
        private readonly Dictionary<string, string> _cookies = new(StringComparer.Ordinal);

        public void Keep(HttpResponseMessage response)
        {
            if (!response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                return;
            }

            foreach (var value in values)
            {
                var pair = value.Split(';', 2)[0];
                var separator = pair.IndexOf('=', StringComparison.Ordinal);
                if (separator > 0)
                {
                    _cookies[pair[..separator].Trim()] = pair[(separator + 1)..].Trim();
                }
            }
        }

        public void AddTo(HttpRequestMessage request)
        {
            if (_cookies.Count > 0)
            {
                request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
            }
        }
    }
}
