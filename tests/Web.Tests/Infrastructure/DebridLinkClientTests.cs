using System.Net;
using System.Text;
using Application.FeedImports;
using AwesomeAssertions;
using Domain.FeedImports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Web.Infrastructure;
using Xunit;

namespace Web.Tests.Infrastructure;

public sealed class DebridLinkClientTests
{
    private static readonly Uri s_baseAddress = new("https://debrid-link.com/api/v2/");

    private static (DebridLinkClient Client, RecordingHandler Handler, HttpClient HttpClient) Build(
        Func<HttpRequestMessage, HttpResponseMessage> responder, string apiKey = "secret")
    {
        var handler = new RecordingHandler(responder);
        var httpClient = new HttpClient(handler) { BaseAddress = s_baseAddress };
        var settings = Options.Create(new DebridLinkSettings { ApiKey = apiKey });
        return (new DebridLinkClient(httpClient, new DebridLinkHostCache(TimeProvider.System), settings, NullLogger<DebridLinkClient>.Instance), handler, httpClient);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task CheckAccountAsync_Should_Succeed_WhenDebridLinkReturnsAccountInfos()
    {
        var (client, handler, httpClient) = Build(_ => Json("""{"success":true,"value":{"username":"reader","accountType":1}}"""));
        using var _ = httpClient;

        var result = await client.CheckAccountAsync(TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        handler.Requests.Should().ContainSingle().Which.Should().Be("GET /api/v2/account/infos");
        handler.Authorizations.Should().ContainSingle().Which.Should().Be("Bearer secret");
    }

    [Fact]
    public async Task CheckAccountAsync_Should_SendNoKey_WhenNoneIsConfigured()
    {
        var (client, handler, httpClient) = Build(_ => Json("""{"success":false,"error":"badToken"}""", HttpStatusCode.Unauthorized), apiKey: "");
        using var _ = httpClient;

        await client.CheckAccountAsync(TestContext.Current.CancellationToken);

        handler.Authorizations.Should().ContainSingle().Which.Should().Be("-");
    }

    [Fact]
    public async Task CheckAccountAsync_Should_ReturnUnauthorized_WhenTokenIsRejected()
    {
        var (client, _, httpClient) = Build(_ => Json("""{"success":false,"error":"badToken"}""", HttpStatusCode.Unauthorized));
        using var _ = httpClient;

        var result = await client.CheckAccountAsync(TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(FeedImportError.DebridLinkUnauthorized);
    }

    [Fact]
    public async Task UnlockAsync_Should_PostUrlAndMapDownloadLink_WhenDebridLinkSucceeds()
    {
        var (client, handler, httpClient) = Build(_ => Json(
            """{"success":true,"value":{"id":"x1","name":"Blacksad T03.cbz","url":"https://1fichier.com/?abc","downloadUrl":"https://srv1.debrid.link/dl/x1/Blacksad%20T03.cbz","size":52428800,"created":1700000000}}"""));
        using var _ = httpClient;

        var result = await client.UnlockAsync("https://1fichier.com/?abc", TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Name.Should().Be("Blacksad T03.cbz");
        result.Value.SizeBytes.Should().Be(52_428_800);
        result.Value.DownloadUrl.Host.Should().Be("srv1.debrid.link");
        handler.Requests.Should().ContainSingle().Which.Should().Be("POST /api/v2/downloader/add");
        handler.Bodies.Should().ContainSingle().Which.Should().Be("""{"url":"https://1fichier.com/?abc"}""");
    }

    [Fact]
    public async Task UnlockAsync_Should_UseFirstLink_WhenDebridLinkReturnsAFolder()
    {
        var (client, _, httpClient) = Build(_ => Json(
            """{"success":true,"value":[{"name":"a.cbz","downloadUrl":"https://srv1.debrid.link/dl/a"},{"name":"b.cbz","downloadUrl":"https://srv1.debrid.link/dl/b"}]}"""));
        using var _ = httpClient;

        var result = await client.UnlockAsync("https://1fichier.com/dir/?abc", TestContext.Current.CancellationToken);

        result.Value!.Name.Should().Be("a.cbz");
        result.Value.SizeBytes.Should().BeNull();
    }

    [Fact]
    public async Task UnlockAsync_Should_ReturnUnavailable_WhenDownloadUrlIsMissing()
    {
        var (client, _, httpClient) = Build(_ => Json("""{"success":true,"value":{"name":"a.cbz"}}"""));
        using var _ = httpClient;

        var result = await client.UnlockAsync("https://1fichier.com/?abc", TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.DebridLinkUnavailable);
    }

    [Fact]
    public async Task UnlockAsync_Should_MapApiErrorCode_WhenDebridLinkRefuses()
    {
        var (client, _, httpClient) = Build(_ => Json("""{"success":false,"error":"badToken"}""", HttpStatusCode.Unauthorized));
        using var _ = httpClient;

        var result = await client.UnlockAsync("https://1fichier.com/?abc", TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.DebridLinkUnauthorized);
    }

    [Fact]
    public async Task UnlockAsync_Should_ReturnUnavailable_WhenTransportFails()
    {
        var (client, _, httpClient) = Build(_ => throw new HttpRequestException("connection refused"));
        using var _ = httpClient;

        var result = await client.UnlockAsync("https://1fichier.com/?abc", TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.DebridLinkUnavailable);
    }

    [Fact]
    public async Task UnlockAsync_Should_ReturnUnavailable_WhenBodyIsNotJson()
    {
        var (client, _, httpClient) = Build(_ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>502</html>") });
        using var _ = httpClient;

        var result = await client.UnlockAsync("https://1fichier.com/?abc", TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.DebridLinkUnavailable);
    }

    [Fact]
    public async Task GetSupportedDomainsAsync_Should_ReturnDomains_WhenDebridLinkSucceeds()
    {
        var (client, handler, httpClient) = Build(_ => Json("""{"success":true,"value":["1fichier.com","rapidgator.net",""]}"""));
        using var _ = httpClient;

        var result = await client.GetSupportedDomainsAsync(TestContext.Current.CancellationToken);

        result.Value.Should().Equal("1fichier.com", "rapidgator.net");
        handler.Requests.Should().ContainSingle().Which.Should().Be("GET /api/v2/downloader/domains");
    }

    [Fact]
    public async Task GetHostsAsync_Should_ReadTheStatusPageWithoutTheKey_AndCacheIt()
    {
        var (client, handler, httpClient) = Build(_ => Json("""
            {"success":true,"value":[
              {"name":"1fichier","type":"host","status":1,"domains":["1fichier.com","alterupload.com"]},
              {"name":"ddl","type":"host","status":0,"domains":["ddl.to",""]},
              {"name":"broken","status":"x","domains":["a.b"]},
              {"name":"nodomain","status":1,"domains":[]},
              {"name":"vimeo","type":"stream","status":1,"domains":["vimeo.com"]},
              "garbage"
            ]}
            """));
        using var _ = httpClient;

        var first = await client.GetHostsAsync(TestContext.Current.CancellationToken);
        var second = await client.GetHostsAsync(TestContext.Current.CancellationToken);

        first.Value.Should().BeEquivalentTo(
        [
            new Application.FeedImports.DebridLinkHost("1fichier", true, ["1fichier.com", "alterupload.com"]),
            new Application.FeedImports.DebridLinkHost("ddl", false, ["ddl.to"])
        ]);
        second.Value.Should().BeSameAs(first.Value);
        handler.Requests.Should().ContainSingle().Which.Should().Be("GET /api/v2/downloader/hosts");
        handler.Authorizations.Should().ContainSingle().Which.Should().Be("-");
    }

    [Fact]
    public async Task GetLimitsAsync_Should_ReadTheQuotasWithTheKey()
    {
        var (client, handler, httpClient) = Build(_ => Json("""
            {"success":true,"value":{
              "usagePercent":{"current":12,"value":100},
              "nextResetSeconds":{"current":-1,"value":82251},
              "hosters":[
                {"name":"katfile","displayName":"Katfile","daySize":{"current":1024,"value":53687091200},"dayCount":{"current":50,"value":50}},
                {"name":"nolimit"},
                {"displayName":"No name","dayCount":{"current":0,"value":5}},
                {"name":"text","dayCount":{"current":"0","value":5}},
                "garbage"
              ]}}
            """));
        using var _ = httpClient;

        var result = await client.GetLimitsAsync(TestContext.Current.CancellationToken);

        result.Value.Should().BeEquivalentTo(new DebridLinkLimits(false, TimeSpan.FromSeconds(82251),
        [
            new DebridLinkHostLimit("katfile", 50, 50, 1024, 53687091200),
            new DebridLinkHostLimit("nolimit", 0, 0, 0, 0),
            new DebridLinkHostLimit("text", 0, 0, 0, 0)
        ]));
        handler.Requests.Should().ContainSingle().Which.Should().Be("GET /api/v2/downloader/limits/all");
        handler.Authorizations.Should().ContainSingle().Which.Should().Be("Bearer secret");
    }

    [Fact]
    public async Task GetLimitsAsync_Should_SayTheAccountQuotaIsReached_WhenItsUsageIsFull()
    {
        var (client, _, httpClient) = Build(_ => Json("""{"success":true,"value":{"usagePercent":{"current":100,"value":100},"hosters":{}}}"""));
        using var _ = httpClient;

        var result = await client.GetLimitsAsync(TestContext.Current.CancellationToken);

        result.Value.Should().BeEquivalentTo(new DebridLinkLimits(true, null, []));
    }

    [Theory]
    [InlineData("""{"success":true,"value":[]}""")]
    [InlineData("""{"success":false,"error":"badToken"}""")]
    public async Task GetLimitsAsync_Should_Fail_WhenTheQuotasCannotBeRead(string body)
    {
        var (client, _, httpClient) = Build(_ => Json(body));
        using var _ = httpClient;

        var result = await client.GetLimitsAsync(TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
    }

    [Fact]
    public async Task RefreshHostsAsync_Should_ReadTheStatusPageDespiteTheCache_AndCacheTheNewStates()
    {
        var calls = 0;
        var (client, handler, httpClient) = Build(_ => Json(
            $$"""{"success":true,"value":[{"name":"mega","type":"host","status":{{(++calls == 1 ? 0 : 1)}},"domains":["mega.nz"]}]}"""));
        using var _ = httpClient;

        var cached = await client.GetHostsAsync(TestContext.Current.CancellationToken);
        var refreshed = await client.RefreshHostsAsync(TestContext.Current.CancellationToken);
        var after = await client.GetHostsAsync(TestContext.Current.CancellationToken);

        cached.Value!.Single().IsUp.Should().BeFalse();
        refreshed.Value!.Single().IsUp.Should().BeTrue();
        after.Value.Should().BeSameAs(refreshed.Value);
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetHostsAsync_Should_ReturnUnavailable_WhenTheValueIsNotAList()
    {
        var (client, _, httpClient) = Build(_ => Json("""{"success":true,"value":{}}"""));
        using var _ = httpClient;

        var result = await client.GetHostsAsync(TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.DebridLinkUnavailable);
    }

    [Fact]
    public async Task GetHostsAsync_Should_ReturnTheError_WhenDebridLinkFails()
    {
        var (client, _, httpClient) = Build(_ => Json("""{"success":false,"error":"server_error"}""", HttpStatusCode.InternalServerError));
        using var _ = httpClient;

        var result = await client.GetHostsAsync(TestContext.Current.CancellationToken);

        result.Error!.Code.Should().Be(FeedImportError.DebridLinkUnavailable.Code);
    }

    [Theory]
    [InlineData("maxLink", "FEED429D")]
    [InlineData("maxData", "FEED429D")]
    [InlineData("maxLinkHost", "FEED429H")]
    [InlineData("maxDataHost", "FEED429H")]
    [InlineData("fileNotFound", "FEED410D")]
    [InlineData("fileNotAvailable", "FEED410D")]
    [InlineData("hostNotValid", "FEED422D")]
    [InlineData("notDebrid", "FEED422D")]
    [InlineData("floodDetected", "FEED502D")]
    [InlineData(null, "FEED502D")]
    public void MapError_Should_TranslateDocumentedCodes(string? apiCode, string expectedCode)
    {
        DebridLinkClient.MapError(apiCode).Code.Should().Be(expectedCode);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        // The Authorization header of each request, "-" when absent.
        public List<string> Authorizations { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            Authorizations.Add(request.Headers.Authorization?.ToString() ?? "-");
            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return responder(request);
        }
    }
}
