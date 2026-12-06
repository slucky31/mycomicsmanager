using Application.Abstractions.Messaging;
using Application.FeedImports;
using Application.FeedImports.Arbitrate;
using Application.FeedImports.Delete;
using Application.FeedImports.HostStatus;
using Application.FeedImports.List;
using Application.FeedImports.Manage;
using Application.FeedImports.Retry;
using Application.Interfaces;
using Application.Libraries;
using AwesomeAssertions;
using Domain.FeedImports;
using Domain.Libraries;
using Domain.Primitives;
using Domain.Settings;
using Domain.Users;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Web.Models;
using Web.Services;
using Xunit;

namespace Web.Tests.Services;

public sealed class FeedImportServiceTests : IDisposable
{
    private static readonly Guid s_userId = Guid.CreateVersion7();
    private static readonly string[] s_oneHost = ["1fichier.com"];

    private readonly IQueryHandler<GetPagedFeedImportDecisionsQuery, FeedImportDecisionPage> _handler;
    private readonly ICommandHandler<ResolveFeedImportArbitrationCommand> _resolveHandler;
    private readonly ICurrentUserService _currentUserService;
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly ILibraryReadService _libraryReadService = Substitute.For<ILibraryReadService>();
    private readonly IFeedImportDecisionReadService _decisionReadService = Substitute.For<IFeedImportDecisionReadService>();
    private readonly ICommandHandler<ManageFeedImportDecisionCommand, FeedImportDecisionStatus> _manageHandler =
        Substitute.For<ICommandHandler<ManageFeedImportDecisionCommand, FeedImportDecisionStatus>>();
    private readonly ICommandHandler<CorrectFeedImportDecisionCommand, FeedImportDecisionStatus> _correctHandler =
        Substitute.For<ICommandHandler<CorrectFeedImportDecisionCommand, FeedImportDecisionStatus>>();
    private readonly ICommandHandler<DeleteFeedImportDecisionCommand> _deleteHandler =
        Substitute.For<ICommandHandler<DeleteFeedImportDecisionCommand>>();
    private readonly ICommandHandler<DeleteDownloadedFeedImportDecisionsCommand, DeleteDownloadedFeedImportDecisionsResult> _deleteDownloadedHandler =
        Substitute.For<ICommandHandler<DeleteDownloadedFeedImportDecisionsCommand, DeleteDownloadedFeedImportDecisionsResult>>();
    private readonly ICommandHandler<RetryWaitingFeedImportDecisionsCommand, IReadOnlyList<RetriedFeedImportDecision>> _retryWaitingHandler =
        Substitute.For<ICommandHandler<RetryWaitingFeedImportDecisionsCommand, IReadOnlyList<RetriedFeedImportDecision>>>();
    private readonly IQueryHandler<CountRetryableFeedImportDecisionsQuery, int> _countRetryableHandler =
        Substitute.For<IQueryHandler<CountRetryableFeedImportDecisionsQuery, int>>();
    private readonly IQueryHandler<GetHostStatusOverviewQuery, HostStatusOverview> _hostOverviewHandler =
        Substitute.For<IQueryHandler<GetHostStatusOverviewQuery, HostStatusOverview>>();
    private readonly IFeatureToggles _featureToggles = Substitute.For<IFeatureToggles>();
    private readonly DebridLinkSettings _debridLinkSettings = new() { ApiKey = "key" };
    private readonly ServiceProvider _provider;
    private readonly FeedImportService _service;
    private int _handlerScopes;

    public FeedImportServiceTests()
    {
        _handler = Substitute.For<IQueryHandler<GetPagedFeedImportDecisionsQuery, FeedImportDecisionPage>>();
        _resolveHandler = Substitute.For<ICommandHandler<ResolveFeedImportArbitrationCommand>>();
        _featureToggles.IsEnabled(FeatureToggle.FeedImport).Returns(true);
        _currentUserService = Substitute.For<ICurrentUserService>();
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(s_userId);
        _backgroundJobClient = Substitute.For<IBackgroundJobClient>();
        _hostOverviewHandler.Handle(Arg.Any<GetHostStatusOverviewQuery>(), Arg.Any<CancellationToken>()).Returns(HostStatusOverview.Empty);
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            _handlerScopes++;
            return new FeedImportHandlers(_handler, _resolveHandler, _manageHandler, _correctHandler, _deleteHandler, _deleteDownloadedHandler,
                _retryWaitingHandler, _countRetryableHandler, _hostOverviewHandler);
        });
        _provider = services.BuildServiceProvider();
        _service = new FeedImportService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _currentUserService, _libraryReadService, _decisionReadService, _backgroundJobClient,
            _featureToggles, Options.Create(_debridLinkSettings), NullLogger<FeedImportService>.Instance, TimeProvider.System);
    }

    public void Dispose() => _provider.Dispose();

    [Fact]
    public async Task ApplyActionAsync_Should_RunEachActionInANewScope_WhenCalledTwice()
    {
        _manageHandler.Handle(Arg.Any<ManageFeedImportDecisionCommand>(), Arg.Any<CancellationToken>())
            .Returns(FeedImportDecisionStatus.Ignored);

        await _service.ApplyActionAsync(Guid.CreateVersion7(), FeedImportDecisionAction.Ignore, TestContext.Current.CancellationToken);
        await _service.ApplyActionAsync(Guid.CreateVersion7(), FeedImportDecisionAction.Ignore, TestContext.Current.CancellationToken);

        // A fresh DbContext per action: decisions tracked by a previous action cannot go stale (#1307).
        _handlerScopes.Should().Be(2);
    }

    [Fact]
    public async Task GetDecisionsAsync_Should_ReturnError_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        var result = await _service.GetDecisionsAsync(null, null, null, 1, 20, TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(UsersError.NotFound);
        await _handler.DidNotReceive().Handle(Arg.Any<GetPagedFeedImportDecisionsQuery>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDecisionsAsync_Should_MapDecisionsAndLabelMultiBookArticles_WhenQuerySucceeds()
    {
        var multiBook = FeedImportDecision.Create(s_userId, 1, "Blacksad - Tomes 1 à 2", "https://planete-bd.org/1", null).Value!;
        var singleBook = FeedImportDecision.Create(s_userId, 2, "Blacksad T3", "https://planete-bd.org/2", null).Value!;
        var pagedList = Substitute.For<IPagedList<FeedImportDecision>>();
        pagedList.Items.Returns([multiBook, singleBook]);
        pagedList.TotalCount.Returns(41);
        _handler.Handle(new GetPagedFeedImportDecisionsQuery(s_userId, FeedImportDecisionStatus.Pending, null, "black", 3, 20), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPage>(new FeedImportDecisionPage(pagedList, new HashSet<long> { 1 })));

        var result = await _service.GetDecisionsAsync(FeedImportDecisionStatus.Pending, null, "black", 3, 20, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.TotalCount.Should().Be(41);
        result.Value.Items.Select(i => i.Id).Should().Equal(multiBook.Id, singleBook.Id);
        result.Value.Items[0].ItemDisplay.Should().Be("Book 1 of the article");
        result.Value.Items[1].ItemDisplay.Should().BeNull();
        await _libraryReadService.DidNotReceive().GetByNameAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetDecisionsAsync_Should_LinkDownloadedDecisionsToImportPageOfTargetLibrary()
    {
        var decision = FeedImportDecision.Create(s_userId, 3, "Blacksad T3", "https://planete-bd.org/3", null).Value!;
        decision.RecordLinks(
            [new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", null, [new DownloadMirror("https://1fichier.com/?a", "1fichier.com")])],
            ParsedComicTitle.Empty, "1 lien", FeedImportDecidedBy.Auto);
        decision.StartDownload();
        decision.MarkDownloaded("https://1fichier.com/?a", Guid.CreateVersion7(), "À trier");
        var pagedList = Substitute.For<IPagedList<FeedImportDecision>>();
        pagedList.Items.Returns([decision]);
        _handler.Handle(Arg.Any<GetPagedFeedImportDecisionsQuery>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPage>(new FeedImportDecisionPage(pagedList, new HashSet<long>())));
        var library = Library.Create("À trier", "#5C6BC0", "CollectionsBookmark", LibraryBookType.Digital, s_userId).Value!;
        _libraryReadService.GetByNameAsync(LibraryConstants.ImportedName, s_userId, Arg.Any<CancellationToken>()).Returns(library);

        var result = await _service.GetDecisionsAsync(null, null, null, 1, 20, TestContext.Current.CancellationToken);

        result.Value!.Items.Should().ContainSingle().Which.ImportPageUrl.Should().Be($"/import?libraryId={library.Id}");
    }

    [Fact]
    public void TriggerSync_Should_EnqueueSyncJob_WhenEnabled()
    {
        var result = _service.TriggerSync();

        result.IsSuccess.Should().BeTrue();
        _backgroundJobClient.Received(1).Create(
            Arg.Is<Job>(j => j.Type == typeof(FeedImportSyncJob) && j.Method.Name == nameof(FeedImportSyncJob.SyncAsync)),
            Arg.Any<IState>());
    }

    [Fact]
    public void TriggerSync_Should_ReturnDisabled_WhenFeedImportIsDisabled()
    {
        _featureToggles.IsEnabled(FeatureToggle.FeedImport).Returns(false);

        var result = _service.TriggerSync();

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(FeedImportError.Disabled);
        _backgroundJobClient.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task ResolveArbitrationAsync_Should_ForwardCurrentUser_WhenUserResolved()
    {
        var decisionId = Guid.CreateVersion7();
        _resolveHandler.Handle(Arg.Any<ResolveFeedImportArbitrationCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Success());

        var result = await _service.ResolveArbitrationAsync(decisionId, FeedImportArbitrationAction.KeepCandidate, 2, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        await _resolveHandler.Received(1).Handle(
            new ResolveFeedImportArbitrationCommand(decisionId, s_userId, FeedImportArbitrationAction.KeepCandidate, 2),
            Arg.Any<CancellationToken>());
        AssertDownloadEnqueued(decisionId);
    }

    private void AssertDownloadEnqueued(Guid decisionId) =>
        _backgroundJobClient.Received(1).Create(
            Arg.Is<Job>(j => j.Type == typeof(FeedImportDownloadJob) && (Guid)j.Args[0] == decisionId), Arg.Any<IState>());

    [Fact]
    public async Task ApplyActionAsync_Should_StartDownload_WhenDecisionEndsLinksExtracted()
    {
        var decisionId = Guid.CreateVersion7();
        _manageHandler.Handle(new ManageFeedImportDecisionCommand(decisionId, s_userId, FeedImportDecisionAction.ForceDownload), Arg.Any<CancellationToken>())
            .Returns(FeedImportDecisionStatus.LinksExtracted);

        var result = await _service.ApplyActionAsync(decisionId, FeedImportDecisionAction.ForceDownload, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        AssertDownloadEnqueued(decisionId);
    }

    [Fact]
    public async Task ApplyActionAsync_Should_NotStartDownload_WhenApiKeyIsMissing()
    {
        _debridLinkSettings.ApiKey = string.Empty;
        _manageHandler.Handle(Arg.Any<ManageFeedImportDecisionCommand>(), Arg.Any<CancellationToken>()).Returns(FeedImportDecisionStatus.LinksExtracted);

        await _service.ApplyActionAsync(Guid.CreateVersion7(), FeedImportDecisionAction.Retry, TestContext.Current.CancellationToken);

        _backgroundJobClient.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task ApplyActionAsync_Should_StartSync_WhenRetriedArticleMustBeAnalyzedAgain()
    {
        _manageHandler.Handle(Arg.Any<ManageFeedImportDecisionCommand>(), Arg.Any<CancellationToken>()).Returns(FeedImportDecisionStatus.Pending);

        await _service.ApplyActionAsync(Guid.CreateVersion7(), FeedImportDecisionAction.Retry, TestContext.Current.CancellationToken);

        _backgroundJobClient.Received(1).Create(Arg.Is<Job>(j => j.Type == typeof(FeedImportSyncJob)), Arg.Any<IState>());
    }

    [Fact]
    public async Task ApplyActionAsync_Should_ReturnErrorWithoutEnqueuing_WhenActionFails()
    {
        _manageHandler.Handle(Arg.Any<ManageFeedImportDecisionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<FeedImportDecisionStatus>(FeedImportError.InvalidStatusTransition));

        var result = await _service.ApplyActionAsync(Guid.CreateVersion7(), FeedImportDecisionAction.Ignore, TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.InvalidStatusTransition);
        _backgroundJobClient.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task CorrectAsync_Should_ForwardValuesForCurrentUser()
    {
        var decisionId = Guid.CreateVersion7();
        _correctHandler.Handle(Arg.Any<CorrectFeedImportDecisionCommand>(), Arg.Any<CancellationToken>()).Returns(FeedImportDecisionStatus.SkippedDuplicate);

        var result = await _service.CorrectAsync(decisionId, "Blacksad", "Âme rouge", 3, TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        await _correctHandler.Received(1).Handle(
            new CorrectFeedImportDecisionCommand(decisionId, s_userId, "Blacksad", "Âme rouge", 3), Arg.Any<CancellationToken>());
        _backgroundJobClient.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task DeleteAsync_Should_DeleteEachDecisionForCurrentUser_AndCountDeleted()
    {
        var deletable = Guid.CreateVersion7();
        var inProgress = Guid.CreateVersion7();
        _deleteHandler.Handle(new DeleteFeedImportDecisionCommand(deletable, s_userId), Arg.Any<CancellationToken>()).Returns(Result.Success());
        _deleteHandler.Handle(new DeleteFeedImportDecisionCommand(inProgress, s_userId), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(FeedImportError.DeleteInProgress));

        var result = await _service.DeleteAsync([deletable, inProgress], TestContext.Current.CancellationToken);

        result.Value.Should().Be(1);
        await _deleteHandler.Received(2).Handle(Arg.Any<DeleteFeedImportDecisionCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAsync_Should_ReturnError_WhenNoDecisionCouldBeDeleted()
    {
        _deleteHandler.Handle(Arg.Any<DeleteFeedImportDecisionCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(FeedImportError.DeleteInProgress));

        var result = await _service.DeleteAsync([Guid.CreateVersion7()], TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.DeleteInProgress);
    }

    [Fact]
    public async Task DeleteAsync_Should_ReturnError_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        var result = await _service.DeleteAsync([Guid.CreateVersion7()], TestContext.Current.CancellationToken);

        result.Error.Should().Be(UsersError.NotFound);
        await _deleteHandler.DidNotReceiveWithAnyArgs().Handle(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DeleteDownloadedAsync_Should_DeleteForCurrentUser_WhenUserIsResolved()
    {
        var summary = new DeleteDownloadedFeedImportDecisionsResult(3, 1);
        _deleteDownloadedHandler.Handle(new DeleteDownloadedFeedImportDecisionsCommand(s_userId), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DeleteDownloadedFeedImportDecisionsResult>(summary));

        var result = await _service.DeleteDownloadedAsync(TestContext.Current.CancellationToken);

        result.Value.Should().Be(summary);
    }

    [Fact]
    public async Task DeleteDownloadedAsync_Should_ReturnError_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        var result = await _service.DeleteDownloadedAsync(TestContext.Current.CancellationToken);

        result.Error.Should().Be(UsersError.NotFound);
        await _deleteDownloadedHandler.DidNotReceiveWithAnyArgs().Handle(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CountAwaitingArbitrationAsync_Should_CountForCurrentUser_AndReturnZeroWhenUserIsUnknown()
    {
        _decisionReadService.CountByStatusAsync(s_userId, FeedImportDecisionStatus.AwaitingArbitration, Arg.Any<CancellationToken>()).Returns(3);

        (await _service.CountAwaitingArbitrationAsync(TestContext.Current.CancellationToken)).Should().Be(3);

        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));
        (await _service.CountAwaitingArbitrationAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    [Fact]
    public async Task GetStatusCountsAsync_Should_CountTheDecisionsOfTheCurrentUser()
    {
        _decisionReadService.CountPerStatusAsync(s_userId, Arg.Is<IReadOnlyList<string>?>(h => h!.SequenceEqual(s_oneHost)), Arg.Any<CancellationToken>()).Returns(new Dictionary<FeedImportDecisionStatus, int>
        {
            [FeedImportDecisionStatus.Failed] = 2,
            [FeedImportDecisionStatus.Downloaded] = 1,
        });

        var result = await _service.GetStatusCountsAsync(" 1fichier.com ", TestContext.Current.CancellationToken);

        result.Value.Should().Be(new FeedImportStatusCounts(3, 0, 2, 1));
    }

    [Fact]
    public async Task GetStatusCountsAsync_Should_ReturnError_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        var result = await _service.GetStatusCountsAsync(null, TestContext.Current.CancellationToken);

        result.Error.Should().Be(UsersError.NotFound);
        await _decisionReadService.DidNotReceive().CountPerStatusAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetStatusCountsAsync_Should_FilterOnTheLinkHostsOfADebridLinkHost_WhenItsNameIsChosen()
    {
        _hostOverviewHandler.Handle(Arg.Any<GetHostStatusOverviewQuery>(), Arg.Any<CancellationToken>())
            .Returns(new HostStatusOverview([new HostStatusRow("katfile", true, ["katfile.com", "katfile.biz"], null, false, 0)], [], true));
        _decisionReadService.CountPerHostAsync(s_userId, null, null, Arg.Any<CancellationToken>())
            .Returns(new FeedImportHostCounts(4, [new("katfile.com", 2), new("1fichier.com", 1), new("www.katfile.biz", 1)], 0));
        IReadOnlyList<string>? filtered = null;
        _decisionReadService.CountPerStatusAsync(s_userId, Arg.Do<IReadOnlyList<string>?>(h => filtered = h), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<FeedImportDecisionStatus, int>());

        await _service.GetStatusCountsAsync("katfile", TestContext.Current.CancellationToken);

        filtered.Should().Equal("katfile.com", "www.katfile.biz");
    }

    [Fact]
    public async Task GetStatusCountsAsync_Should_FilterOnTheDomainsOfTheDebridLinkHost_WhenNoLinkUsesThem()
    {
        _hostOverviewHandler.Handle(Arg.Any<GetHostStatusOverviewQuery>(), Arg.Any<CancellationToken>())
            .Returns(new HostStatusOverview([new HostStatusRow("katfile", true, ["katfile.com", "katfile.biz"], null, false, 0)], [], true));
        _decisionReadService.CountPerHostAsync(s_userId, null, null, Arg.Any<CancellationToken>())
            .Returns(new FeedImportHostCounts(1, [new("1fichier.com", 1)], 0));
        IReadOnlyList<string>? filtered = null;
        _decisionReadService.CountPerStatusAsync(s_userId, Arg.Do<IReadOnlyList<string>?>(h => filtered = h), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<FeedImportDecisionStatus, int>());

        await _service.GetStatusCountsAsync("katfile", TestContext.Current.CancellationToken);

        filtered.Should().Equal("katfile.com", "katfile.biz");
    }

    [Fact]
    public async Task GetHostOptionsAsync_Should_CountTheDecisionsOfEachHost_InTheStatusChosen()
    {
        _decisionReadService.CountPerHostAsync(s_userId, FeedImportDecisionStatus.Failed, Arg.Any<Func<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(new FeedImportHostCounts(5, [new FeedImportHostCount("1fichier.com", 3)], 2));

        var result = await _service.GetHostOptionsAsync(FeedImportDecisionStatus.Failed, TestContext.Current.CancellationToken);

        result.Value!.Options.Select(o => o.Label).Should().Equal("All hosts · 5", "1fichier.com · 3", "No link · 2");
    }

    [Fact]
    public async Task GetHostOptionsAsync_Should_ReturnError_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        var result = await _service.GetHostOptionsAsync(null, TestContext.Current.CancellationToken);

        result.Error.Should().Be(UsersError.NotFound);
        await _decisionReadService.DidNotReceiveWithAnyArgs().CountPerHostAsync(default, default, default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ResolveArbitrationAsync_Should_ReturnError_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        var result = await _service.ResolveArbitrationAsync(Guid.CreateVersion7(), FeedImportArbitrationAction.NotDuplicate, null, TestContext.Current.CancellationToken);

        result.Error.Should().Be(UsersError.NotFound);
        await _resolveHandler.DidNotReceive().Handle(Arg.Any<ResolveFeedImportArbitrationCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetHostOptionsAsync_Should_GroupTheDomainsOfADebridLinkHost_WithItsState()
    {
        Func<string, string>? groupOf = null;
        _decisionReadService.CountPerHostAsync(s_userId, null, Arg.Do<Func<string, string>?>(g => groupOf = g), Arg.Any<CancellationToken>())
            .Returns(new FeedImportHostCounts(4, [new FeedImportHostCount("ddl", 3), new FeedImportHostCount("other.net", 1)], 0));
        _hostOverviewHandler.Handle(Arg.Any<GetHostStatusOverviewQuery>(), Arg.Any<CancellationToken>())
            .Returns(new HostStatusOverview([new HostStatusRow("ddl", false, ["ddl.to", "ddownload.com"], null, false, 0)], [], true));

        var result = await _service.GetHostOptionsAsync(null, TestContext.Current.CancellationToken);

        groupOf!("www.ddownload.com").Should().Be("ddl");
        groupOf("other.net").Should().Be("other.net");
        result.Value!.Options.Select(o => o.Label).Should().Equal("All hosts · 4", "ddl · 3", "other.net · 1");
        result.Value.Options[1].IsUp.Should().BeFalse();
        result.Value.Options[1].StateDisplay.Should().Be("Down");
        result.Value.Options[2].IsUp.Should().BeNull();
    }

    [Fact]
    public async Task CountRetryableAsync_Should_ReturnTheCount_OrZeroOnFailure()
    {
        _countRetryableHandler.Handle(new CountRetryableFeedImportDecisionsQuery(s_userId), Arg.Any<CancellationToken>()).Returns(2);

        (await _service.CountRetryableAsync(TestContext.Current.CancellationToken)).Should().Be(2);

        _countRetryableHandler.Handle(new CountRetryableFeedImportDecisionsQuery(s_userId), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<int>(FeedImportError.BadRequest));
        (await _service.CountRetryableAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    [Fact]
    public async Task CountRetryableAsync_Should_ReturnZero_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        (await _service.CountRetryableAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    [Fact]
    public async Task RetryWaitingAsync_Should_DownloadEachRetriedDecision_AndSyncOnceForThePendingOnes()
    {
        _retryWaitingHandler.Handle(new RetryWaitingFeedImportDecisionsCommand(s_userId, FeedImportDecidedBy.User), Arg.Any<CancellationToken>())
            .Returns(Result.Success<IReadOnlyList<RetriedFeedImportDecision>>(
            [
                new RetriedFeedImportDecision(Guid.CreateVersion7(), FeedImportDecisionStatus.LinksExtracted),
                new RetriedFeedImportDecision(Guid.CreateVersion7(), FeedImportDecisionStatus.Pending),
                new RetriedFeedImportDecision(Guid.CreateVersion7(), FeedImportDecisionStatus.Pending),
                new RetriedFeedImportDecision(Guid.CreateVersion7(), FeedImportDecisionStatus.SkippedDuplicate)
            ]));

        var result = await _service.RetryWaitingAsync(TestContext.Current.CancellationToken);

        result.Value.Should().Be(4);
        _backgroundJobClient.Received(1).Create(Arg.Is<Job>(j => j.Type == typeof(FeedImportDownloadJob)), Arg.Any<IState>());
        _backgroundJobClient.Received(1).Create(Arg.Is<Job>(j => j.Type == typeof(FeedImportSyncJob)), Arg.Any<IState>());
    }

    [Fact]
    public async Task RetryWaitingAsync_Should_ReturnTheError_WhenTheRetryFails()
    {
        _retryWaitingHandler.Handle(Arg.Any<RetryWaitingFeedImportDecisionsCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<IReadOnlyList<RetriedFeedImportDecision>>(FeedImportError.BadRequest));

        var result = await _service.RetryWaitingAsync(TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.BadRequest);
        _backgroundJobClient.DidNotReceiveWithAnyArgs().Create(default!, default!);
    }

    [Fact]
    public async Task RetryWaitingAsync_Should_ReturnError_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        var result = await _service.RetryWaitingAsync(TestContext.Current.CancellationToken);

        result.Error.Should().Be(UsersError.NotFound);
    }

    [Fact]
    public async Task CountDownloadedAfterAutoRetryAsync_Should_CountTheLast30Days()
    {
        _decisionReadService.CountDownloadedAfterAutoRetryAsync(s_userId, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(4);

        var count = await _service.CountDownloadedAfterAutoRetryAsync(TestContext.Current.CancellationToken);

        count.Should().Be(4);
        await _decisionReadService.Received(1).CountDownloadedAfterAutoRetryAsync(
            s_userId, Arg.Is<DateTime>(d => DateTime.UtcNow - d > TimeSpan.FromDays(29) && DateTime.UtcNow - d < TimeSpan.FromDays(31)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CountDownloadedAfterAutoRetryAsync_Should_ReturnZero_WhenUserNotResolved()
    {
        _currentUserService.GetCurrentUserIdAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<Guid>(UsersError.NotFound));

        (await _service.CountDownloadedAfterAutoRetryAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }
}
