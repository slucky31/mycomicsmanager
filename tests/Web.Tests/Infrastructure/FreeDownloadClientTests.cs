using System.Net;
using Application.FeedImports;
using AwesomeAssertions;
using Domain.FeedImports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Web.Infrastructure;
using Xunit;

namespace Web.Tests.Infrastructure;

public sealed class FreeDownloadClientTests
{
    private static readonly Uri s_pageUrl = new("https://dailyuploads.net/r4o2q99kc0bp/Buck.Danny.27.cbz");
    private static readonly Uri s_fileUrl = new("https://d900.files-cdn.com/d/xyz/Buck.Danny.27.cbz");

    private const string StartPage = """
        <form method="POST"><input type="hidden" name="op" value="download1"><input type="hidden" name="id" value="r4o2q99kc0bp">
        <button type="submit" name="method_free" value="Free Download">Free</button></form>
        """;

    private const string CountdownPage = """
        <form name="F29" method="POST"><input type="hidden" name="op" value="download2"><input type="hidden" name="id" value="r4o2q99kc0bp">
        <input type="hidden" name="adblock_detected"><span class="seconds">60</span></form>
        """;

    private readonly FreeDownloadSettings _settings = new() { Hosts = ["dailyuploads.net"], DownloadHosts = ["files-cdn.com"] };
    private readonly ImmediateTimeProvider _timeProvider = new();
    private readonly FreeDownloadThrottle _throttle;

    public FreeDownloadClientTests() => _throttle = new FreeDownloadThrottle(_timeProvider);

    private FreeDownloadClient CreateClient(HttpClient httpClient) =>
        new(httpClient, Options.Create(_settings), _throttle, NullLogger<FreeDownloadClient>.Instance, _timeProvider);

    private async Task<(Domain.Primitives.Result<DebridLinkFile> Result, ScriptedHandler Handler)> ResolveAsync(
        Uri pageUrl, params Func<HttpResponseMessage>[] responses)
    {
        var handler = new ScriptedHandler(responses);
        using var httpClient = new HttpClient(handler);
        var result = await CreateClient(httpClient).ResolveAsync(pageUrl, TestContext.Current.CancellationToken);
        return (result, handler);
    }

    private static Func<HttpResponseMessage> Page(string html, string? cookie = null) => () =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(html) };
        if (cookie is not null)
        {
            response.Headers.Add("Set-Cookie", cookie);
        }
        return response;
    };

    private static Func<HttpResponseMessage> Status(HttpStatusCode status) => () => new HttpResponseMessage(status);

    private static Func<HttpResponseMessage> Redirect(string location) => () =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    };

    [Fact]
    public async Task ResolveAsync_Should_ReturnTheFileLink_WhenTheCountdownIsWaitedInFull()
    {
        var (result, handler) = await ResolveAsync(s_pageUrl,
            Page(StartPage, "affiliate=abc; domain=.dailyuploads.net; path=/"), Page(CountdownPage), Redirect(s_fileUrl.ToString()));

        result.IsSuccess.Should().BeTrue();
        result.Value!.DownloadUrl.Should().Be(s_fileUrl);
        result.Value.Name.Should().Be("Buck.Danny.27.cbz");
        result.Value.SizeBytes.Should().BeNull();
        _timeProvider.Delays.Should().Equal(TimeSpan.FromSeconds(60) + FreeDownloadClient.WaitMargin);
        handler.Requests.Select(r => r.Method).Should().Equal(HttpMethod.Get, HttpMethod.Post, HttpMethod.Post);
        handler.Requests[0].Cookie.Should().BeNull();
        handler.Requests[1].Cookie.Should().Be("affiliate=abc");
        handler.Requests[1].Body.Should().Be("op=download1&id=r4o2q99kc0bp&method_free=Free+Download");
        handler.Requests[2].Body.Should().Be("op=download2&id=r4o2q99kc0bp&adblock_detected=0");
        handler.Requests[2].Referrer.Should().Be(s_pageUrl);
    }

    [Fact]
    public async Task ResolveAsync_Should_ResolveTheLinkAgainstThePage_WhenTheRedirectIsRelative()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage.Replace(">60<", "><", StringComparison.Ordinal)), Redirect("/files/x.cbz"));

        result.Value!.DownloadUrl.Should().Be(new Uri("https://dailyuploads.net/files/x.cbz"));
        _timeProvider.Delays.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveAsync_Should_RequestNothing_WhenTheHostIsNotAFreeDownloadHost()
    {
        var (result, handler) = await ResolveAsync(new Uri("https://rapidgator.net/file/x"));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (rapidgator.net not in FreeDownload:Hosts)");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveAsync_Should_NotWait_WhenTheCountdownIsLongerThanTheMaximum()
    {
        _settings.MaxWait = TimeSpan.FromSeconds(30);

        var (result, handler) = await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (wait of 60 s over FreeDownload:MaxWait)");
        handler.Requests.Should().HaveCount(2);
        _timeProvider.Delays.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolveAsync_Should_ReturnCaptcha_WhenTheLinkPageAsksForOne()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage), Page("<div class=\"g-recaptcha\"></div>"));

        result.Error.Should().Be(FeedImportError.FreeDownloadCaptcha);
    }

    [Fact]
    public async Task ResolveAsync_Should_Fail_WhenNoLinkFollowsTheCountdown()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage), Page("<p>Skipped countdown</p>"));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (no download link, HTTP 200)");
    }

    [Fact]
    public async Task ResolveAsync_Should_Fail_WhenTheLinkIsNotHttps()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage), Redirect("http://d900.files-cdn.com/d/xyz/a.cbz"));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (download link not in HTTPS)");
    }

    [Fact]
    public async Task ResolveAsync_Should_ReturnFileUnavailable_WhenThePageIsNotFound()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, Status(HttpStatusCode.NotFound));

        result.Error.Should().Be(FeedImportError.DebridLinkFileUnavailable);
    }

    [Fact]
    public async Task ResolveAsync_Should_GiveTheStatus_WhenThePageIsNotServed()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, Status(HttpStatusCode.ServiceUnavailable));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (HTTP 503)");
    }

    [Fact]
    public async Task ResolveAsync_Should_StopAtTheStartPage_WhenItHasNoFreeDownloadForm()
    {
        var (result, handler) = await ResolveAsync(s_pageUrl, Page("<h2>File Not Found</h2>"));

        result.Error.Should().Be(FeedImportError.DebridLinkFileUnavailable);
        handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task ResolveAsync_Should_StopAtTheCountdownPage_WhenItIsNotServed()
    {
        var (result, handler) = await ResolveAsync(s_pageUrl, Page(StartPage), Status(HttpStatusCode.NotFound));

        result.Error.Should().Be(FeedImportError.DebridLinkFileUnavailable);
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task ResolveAsync_Should_StopAtTheCountdownPage_WhenItHasNoLinkForm()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, Page(StartPage), Page(StartPage));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (no download2 form)");
    }

    [Fact]
    public async Task ResolveAsync_Should_Fail_WhenTheHostCannotBeReached()
    {
        var (result, _) = await ResolveAsync(s_pageUrl, () => throw new HttpRequestException("refused"));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (host unreachable)");
    }

    [Fact]
    public async Task ResolveAsync_Should_Throw_WhenThePageUrlIsNull()
    {
        using var httpClient = new HttpClient();
        var client = CreateClient(httpClient);

        var act = () => client.ResolveAsync(null!, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ResolveAsync_Should_WaitTheMinimumInterval_WhenTheHostHandedOutALinkJustBefore()
    {
        await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage), Redirect(s_fileUrl.ToString()));
        _timeProvider.Delays.Clear();

        await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage), Redirect(s_fileUrl.ToString()));

        _timeProvider.Delays.Should().HaveCount(2);
        _timeProvider.Delays[0].Should().BeCloseTo(_settings.MinInterval, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void NoteDownloadEnded_Should_CountTheIntervalFromTheEndOfTheDownload()
    {
        _settings.MinInterval = TimeSpan.FromMinutes(10);
        using var httpClient = new HttpClient();
        CreateClient(httpClient).NoteDownloadEnded(s_pageUrl);

        _throttle.WaitBefore("dailyuploads.net").Should().BeCloseTo(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(5));
        _throttle.WaitBefore("katfile.biz").Should().Be(TimeSpan.Zero);
    }

    [Fact]
    public async Task ResolveAsync_Should_HoldTheHost_WhenTheLinkWasAskedButNotGiven()
    {
        await ResolveAsync(s_pageUrl, Page(StartPage), Page(CountdownPage), Page("<p>Skipped countdown</p>"));

        _throttle.WaitBefore("dailyuploads.net").Should().BeCloseTo(_settings.MinInterval, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ResolveAsync_Should_TryAgainAfterTheWait_WhenTheHostAsksToWait()
    {
        var (result, handler) = await ResolveAsync(s_pageUrl,
            Page(StartPage), Page(CountdownPage), Page("<div class=\"err\">You have to wait 1 minute, 30 seconds till next download</div>"),
            Page(StartPage), Page(CountdownPage), Redirect(s_fileUrl.ToString()));

        result.Value!.DownloadUrl.Should().Be(s_fileUrl);
        handler.Requests.Should().HaveCount(6);
        _timeProvider.Delays.Should().Contain(TimeSpan.FromSeconds(90) + FreeDownloadClient.WaitMargin);
    }

    [Fact]
    public async Task ResolveAsync_Should_ReturnTheLimit_WhenTheHostAsksToWaitLongerThanTheMaximum()
    {
        var (result, handler) = await ResolveAsync(s_pageUrl,
            Page(StartPage), Page("<div class=\"err\">You have to wait 5 hours till next download</div>"));

        result.Error!.Code.Should().Be(FeedImportError.FreeDownloadLimit.Code);
        result.Error.Description.Should().Be("Free download limit of the host reached. (You have to wait 5 hours till next download)");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task ResolveAsync_Should_ReturnTheLimit_WhenTheDailyLimitIsReached()
    {
        var (result, _) = await ResolveAsync(s_pageUrl,
            Page("<p>You have reached the download-limit: 5000 Mb for last 1 days</p>"));

        result.Error!.Description.Should().Be("Free download limit of the host reached. (You have reached the download-limit: 5000 Mb for last 1 days)");
    }

    [Fact]
    public async Task ResolveAsync_Should_KeepTheMessageOfTheHost_WhenItShowsNoLink()
    {
        var (result, _) = await ResolveAsync(s_pageUrl,
            Page(StartPage), Page(CountdownPage), Page("<div class=\"alert alert-danger\">Expired download session</div>"));

        result.Error!.Description.Should().Be("The free download page of the host could not be followed. (no download link, HTTP 200) Host: Expired download session");
    }

    private sealed record SentRequest(HttpMethod Method, string? Cookie, string? Body, Uri? Referrer);

    private sealed class ScriptedHandler(Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int _next;

        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var cookie = request.Headers.TryGetValues("Cookie", out var values) ? string.Join("; ", values) : null;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new SentRequest(request.Method, cookie, body, request.Headers.Referrer));
            return responses[_next++]();
        }
    }

    // Task.Delay(…, timeProvider) completes at once; the requested delays are recorded.
    private sealed class ImmediateTimeProvider : TimeProvider
    {
        public List<TimeSpan> Delays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
