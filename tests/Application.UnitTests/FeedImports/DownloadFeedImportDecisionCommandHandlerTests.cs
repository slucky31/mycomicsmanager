using Application.Abstractions.Messaging;
using Application.FeedImports;
using Application.FeedImports.Download;
using Application.ImportJobs;
using Application.ImportJobs.Create;
using Application.Interfaces;
using Application.Libraries;
using Application.Libraries.Create;
using Domain.Errors;
using Domain.FeedImports;
using Domain.ImportJobs;
using Domain.Libraries;
using Domain.Primitives;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Application.UnitTests.FeedImports;

public class DownloadFeedImportDecisionCommandHandlerTests
{
    private const string FichierUrl = "https://1fichier.com/?abc";
    private const string RapidgatorUrl = "https://rapidgator.net/file/x/Blacksad T03.cbz.html";
    private const string DailyUploadsUrl = "https://dailyuploads.net/r4o2q99kc0bp/Blacksad T03.cbz";
    private const string TempPath = "/data/temp/feed-imports/file.download";
    private const string TargetPath = "/data/import/A TRIER/Blacksad T03.cbz";

    private static readonly Guid s_userId = Guid.CreateVersion7();
    private static readonly Uri s_downloadUrl = new("https://srv1.debrid.link/dl/abc/Blacksad T03.cbz");
    private static readonly Uri s_freeDownloadUrl = new("https://d900.files-cdn.com/d/xyz/Blacksad T03.cbz");

    private readonly IFeedImportDecisionRepository _repository = Substitute.For<IFeedImportDecisionRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IDebridLinkClient _debridLink = Substitute.For<IDebridLinkClient>();
    private readonly IFeedImportFileDownloader _downloader = Substitute.For<IFeedImportFileDownloader>();
    private readonly IFreeDownloadClient _freeDownload = Substitute.For<IFreeDownloadClient>();
    private readonly IFreeDownloadQueue _freeQueue = Substitute.For<IFreeDownloadQueue>();
    private readonly ILibraryReadService _libraryReadService = Substitute.For<ILibraryReadService>();
    private readonly ICommandHandler<CreateLibraryCommand, Library> _createLibrary = Substitute.For<ICommandHandler<CreateLibraryCommand, Library>>();
    private readonly IImportDirectoryStorage _storage = Substitute.For<IImportDirectoryStorage>();
    private readonly ICommandHandler<CreateImportJobCommand, ImportJob> _createImportJob = Substitute.For<ICommandHandler<CreateImportJobCommand, ImportJob>>();
    private readonly IImportJobEnqueuer _enqueuer = Substitute.For<IImportJobEnqueuer>();
    private readonly IAutoRetryDownloadRepository _autoRetryDownloads = Substitute.For<IAutoRetryDownloadRepository>();
    private readonly FeedImportSettings _feedImportSettings = new()
    {
        AllowedDownloadHosts = ["1fichier.com", "rapidgator.net"]
    };
    private readonly DebridLinkSettings _debridLinkSettings = new()
    {
        ApiKey = "key",
        HosterPriority = ["1fichier.com", "rapidgator.net"],
        DownloadHosts = ["debrid.link"]
    };
    private readonly ImportSettings _importSettings = new() { MaxFileSizeMb = 10 };
    private readonly FreeDownloadSettings _freeDownloadSettings = new() { Hosts = ["dailyuploads.net"], DownloadHosts = ["files-cdn.com"] };
    private readonly Library _library = Library.Create("Imported", "#5C6BC0", "CollectionsBookmark", LibraryBookType.Digital, s_userId).Value!;
    private readonly ImportJob _importJob;
    private readonly DownloadFeedImportDecisionCommandHandler _handler;

    public DownloadFeedImportDecisionCommandHandlerTests()
    {
        _importJob = ImportJob.Create("Blacksad T03.cbz", TargetPath, 1_000, _library.Id).Value!;
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(Result.Success<int>(1));
        _debridLink.GetSupportedDomainsAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success<IReadOnlyList<string>>(["1fichier.com", "rapidgator.net", "dailyuploads.net"]));
        _debridLink.UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DebridLinkFile>(new DebridLinkFile("Blacksad T03.cbz", 1_000, s_downloadUrl)));
        GivenHosts(fichierUp: true, rapidgatorUp: true);
        GivenLimits();
        _downloader.DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DownloadedFile>(new DownloadedFile(TempPath, 1_000)));
        _libraryReadService.GetByNameAsync("Imported", s_userId, Arg.Any<CancellationToken>()).Returns(_library);
        _storage.EnsureExists(Arg.Any<string>()).Returns(Result.Success());
        _storage.GetAvailableFilePath(_library.ImportDirectoryName, "Blacksad T03.cbz").Returns(Result.Success<string>(TargetPath));
        _storage.DepositFile(TempPath, TargetPath).Returns(Result.Success());
        _createImportJob.Handle(Arg.Any<CreateImportJobCommand>(), Arg.Any<CancellationToken>()).Returns(_importJob);

        _handler = new DownloadFeedImportDecisionCommandHandler(
            _repository,
            _unitOfWork,
            new FeedImportDownloadServices(_debridLink, _downloader, _freeDownload, _freeQueue),
            new FeedImportDepositServices(_libraryReadService, _createLibrary, _storage, _createImportJob, _enqueuer, _autoRetryDownloads),
            new FeedImportDownloadOptions(Options.Create(_feedImportSettings), Options.Create(_debridLinkSettings), Options.Create(_importSettings), Options.Create(_freeDownloadSettings)),
            NullLogger<DownloadFeedImportDecisionCommandHandler>.Instance, TimeProvider.System);
    }

    private FeedImportDecision GivenDecision()
    {
        var decision = FeedImportDecision.Create(s_userId, 7, "Blacksad - Tome 3", "https://planete-bd.org/blacksad-3", null).Value!;
        var candidate = new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", 1_000,
            [new DownloadMirror(RapidgatorUrl, "rapidgator.net"), new DownloadMirror(FichierUrl, "1fichier.com")]);
        decision.RecordLinks([candidate], new ParsedComicTitle("Blacksad", null, 3), "2 miroirs", FeedImportDecidedBy.Auto);
        _repository.GetByIdAsync(decision.Id, Arg.Any<CancellationToken>()).Returns(decision);
        return decision;
    }

    private void GivenHosts(bool fichierUp, bool rapidgatorUp) =>
        _debridLink.GetHostsAsync(Arg.Any<CancellationToken>()).Returns(Result.Success<IReadOnlyList<DebridLinkHost>>(
        [
            new DebridLinkHost("1fichier", fichierUp, ["1fichier.com"]),
            new DebridLinkHost("rapidgator", rapidgatorUp, ["rg.to", "rapidgator.net"])
        ]));

    private void GivenLimits(bool accountReached = false, bool fichierReached = false, bool rapidgatorReached = false) =>
        _debridLink.GetLimitsAsync(Arg.Any<CancellationToken>()).Returns(Result.Success(new DebridLinkLimits(accountReached, TimeSpan.FromHours(3),
        [
            new DebridLinkHostLimit("1fichier", fichierReached ? 50 : 3, 50, 0, 0),
            new DebridLinkHostLimit("rapidgator", 0, 0, rapidgatorReached ? 5_000 : 10, 5_000)
        ])));

    [Fact]
    public async Task Handle_Should_SkipTheMirrorOfAHostOverQuota_WhenItsDailyQuotaIsUsedUp()
    {
        GivenLimits(fichierReached: true);
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.ChosenMirror.Should().Be(RapidgatorUrl);
        await _debridLink.DidNotReceive().UnlockAsync(FichierUrl, Arg.Any<CancellationToken>());
        decision.Events.Should().Contain(e => e.Description == "Mirror 1fichier.com failed: Debrid-Link quota reached for this host.");
    }

    [Fact]
    public async Task Handle_Should_WaitForTheQuotaReset_WhenEveryHostIsOverQuota()
    {
        GivenLimits(fichierReached: true, rapidgatorReached: true);
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.DownloadStep);
        decision.ErrorMessage.Should().Be("Debrid-Link quota reached for this host. (1fichier.com, rapidgator.net)");
        decision.RetryKind.Should().Be(FeedImportRetryKind.Quota);
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_TryNoMirror_WhenTheAccountQuotaIsReached()
    {
        GivenLimits(accountReached: true);
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.ErrorMessage.Should().Be("Debrid-Link quota reached.");
        decision.RetryKind.Should().Be(FeedImportRetryKind.Quota);
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_TryThePreferredMirror_WhenTheQuotasAreUnavailable()
    {
        _debridLink.GetLimitsAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DebridLinkLimits>(FeedImportError.DebridLinkUnavailable));
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.ChosenMirror.Should().Be(FichierUrl);
    }

    [Fact]
    public async Task Handle_Should_SkipTheMirrorOfAHostDown_WhenDebridLinkReportsIt()
    {
        GivenHosts(fichierUp: false, rapidgatorUp: true);
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.ChosenMirror.Should().Be(RapidgatorUrl);
        await _debridLink.DidNotReceive().UnlockAsync(FichierUrl, Arg.Any<CancellationToken>());
        decision.Events.Should().Contain(e => e.Description == "Mirror 1fichier.com failed: Host down on Debrid-Link.");
    }

    [Fact]
    public async Task Handle_Should_WaitForAHost_WhenEveryMirrorIsOnAHostDown()
    {
        GivenHosts(fichierUp: false, rapidgatorUp: false);
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.HostDownStep);
        decision.ErrorMessage.Should().Be("Host down on Debrid-Link. (1fichier.com, rapidgator.net)");
        decision.RetryKind.Should().Be(FeedImportRetryKind.HostDown);
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_TryEveryMirror_WhenTheHostStatesAreUnavailable()
    {
        _debridLink.GetHostsAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Failure<IReadOnlyList<DebridLinkHost>>(FeedImportError.DebridLinkUnavailable));
        _debridLink.UnlockAsync(FichierUrl, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DebridLinkFile>(FeedImportError.DebridLinkFileUnavailable));
        var decision = GivenDecision();

        await HandleAsync(decision);

        await _debridLink.Received(1).UnlockAsync(FichierUrl, Arg.Any<CancellationToken>());
        await _debridLink.Received(1).UnlockAsync(RapidgatorUrl, Arg.Any<CancellationToken>());
    }

    private Task<Result> HandleAsync(FeedImportDecision decision) =>
        _handler.Handle(new DownloadFeedImportDecisionCommand(decision.Id), TestContext.Current.CancellationToken);

    private FeedImportDecision GivenSingleMirrorDecision(string url, string host)
    {
        var decision = FeedImportDecision.Create(s_userId, 8, "Blacksad - Tome 3", "https://zone-ebook.com/blacksad-3", null).Value!;
        decision.RecordLinks([new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", 1_000, [new DownloadMirror(url, host)])],
            new ParsedComicTitle("Blacksad", null, 3), "1 miroir", FeedImportDecidedBy.Auto);
        _repository.GetByIdAsync(decision.Id, Arg.Any<CancellationToken>()).Returns(decision);
        return decision;
    }

    private void GivenDebridLinkRefuses(string url) =>
        _debridLink.UnlockAsync(url, Arg.Any<CancellationToken>()).Returns(Result.Failure<DebridLinkFile>(
            new TError(FeedImportError.DebridLinkHostNotSupported.Code, $"{FeedImportError.DebridLinkHostNotSupported.Description} (notDebrid)")));

    private Task<Result> HandleFreeDownloadAsync(FeedImportDecision decision) =>
        _handler.Handle(new DownloadFeedImportDecisionCommand(decision.Id, FreeDownload: true), TestContext.Current.CancellationToken);

    // A decision Debrid-Link refused, left Downloading for the free download queue.
    private async Task<FeedImportDecision> GivenQueuedFreeDownloadAsync(string url = DailyUploadsUrl)
    {
        GivenDebridLinkRefuses(url);
        var decision = GivenSingleMirrorDecision(url, "dailyuploads.net");
        await HandleAsync(decision);
        return decision;
    }

    private void GivenFreeLink(Result<DebridLinkFile> link) =>
        _freeDownload.ResolveAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(link);

    [Fact]
    public async Task Handle_Should_QueueTheFreeDownload_WhenDebridLinkRefusesAFreeDownloadHostLink()
    {
        var decision = await GivenQueuedFreeDownloadAsync();

        decision.Status.Should().Be(FeedImportDecisionStatus.Downloading);
        decision.Events.Should().Contain(e => e.Description == "Free download queued (dailyuploads.net).");
        _freeQueue.Received(1).Enqueue(decision.Id);
        await _freeDownload.DidNotReceive().ResolveAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ReturnTheSaveError_AndNotQueue_WhenTheHandOverCannotBeSaved()
    {
        GivenDebridLinkRefuses(DailyUploadsUrl);
        var decision = GivenSingleMirrorDecision(DailyUploadsUrl, "dailyuploads.net");
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success<int>(1), Result.Success<int>(1), Result.Failure<int>(PersistenceError.ConcurrencyConflict));

        var result = await HandleAsync(decision);

        result.Error.Should().Be(PersistenceError.ConcurrencyConflict);
        _freeQueue.DidNotReceiveWithAnyArgs().Enqueue(default);
    }

    [Fact]
    public async Task Handle_Should_DownloadThroughTheFreeDownloadPage_WhenRunFromTheFreeDownloadQueue()
    {
        var decision = await GivenQueuedFreeDownloadAsync();
        GivenFreeLink(Result.Success(new DebridLinkFile("Blacksad T03.cbz", null, s_freeDownloadUrl)));

        var result = await HandleFreeDownloadAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        decision.ChosenMirror.Should().Be(DailyUploadsUrl);
        await _downloader.Received(1).DownloadAsync(s_freeDownloadUrl, 10L * 1024 * 1024, Arg.Any<CancellationToken>());
        _freeDownload.Received(1).NoteDownloadEnded(new Uri(DailyUploadsUrl));
    }

    [Fact]
    public async Task Handle_Should_FailWithoutWaitingForTheHost_WhenTheFreeDownloadPageAsksForACaptcha()
    {
        var decision = await GivenQueuedFreeDownloadAsync();
        GivenFreeLink(Result.Failure<DebridLinkFile>(FeedImportError.FreeDownloadCaptcha));

        await HandleFreeDownloadAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorMessage.Should().Be(FeedImportError.FreeDownloadCaptcha.Description);
        decision.RetryKind.Should().Be(FeedImportRetryKind.None);
        await _downloader.DidNotReceive().DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
        _freeDownload.DidNotReceiveWithAnyArgs().NoteDownloadEnded(default!);
    }

    [Fact]
    public async Task Handle_Should_WaitForTheQuotaReset_WhenTheFreeDownloadLimitIsReached()
    {
        var decision = await GivenQueuedFreeDownloadAsync();
        GivenFreeLink(Result.Failure<DebridLinkFile>(FeedImportError.FreeDownloadLimit));

        await HandleFreeDownloadAsync(decision);

        decision.RetryKind.Should().Be(FeedImportRetryKind.Quota);
    }

    [Fact]
    public async Task Handle_Should_DoNothing_WhenTheQueuedDecisionIsNoLongerDownloading()
    {
        var decision = await GivenQueuedFreeDownloadAsync();
        decision.Fail(DownloadFeedImportDecisionCommandHandler.DownloadStep, "Interrupted.");

        var result = await HandleFreeDownloadAsync(decision);

        result.IsSuccess.Should().BeTrue();
        await _freeDownload.DidNotReceive().ResolveAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenTheQueuedDecisionDoesNotExist()
    {
        var result = await _handler.Handle(new DownloadFeedImportDecisionCommand(Guid.CreateVersion7(), FreeDownload: true), TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.NotFound);
    }

    [Fact]
    public async Task Handle_Should_FailTheQueuedDecision_WhenItHasNoFreeDownloadLink()
    {
        var decision = await GivenQueuedFreeDownloadAsync();
        _freeDownloadSettings.Hosts = [];

        await HandleFreeDownloadAsync(decision);

        decision.ErrorMessage.Should().Be("The free download page of the host could not be followed. (no free download link)");
    }

    [Fact]
    public async Task Handle_Should_FailTheQueuedDecision_WhenTheTargetLibraryIsPhysical()
    {
        var decision = await GivenQueuedFreeDownloadAsync();
        var physical = Library.Create("Imported", "#5C6BC0", "CollectionsBookmark", LibraryBookType.Physical, s_userId).Value!;
        _libraryReadService.GetByNameAsync("Imported", s_userId, Arg.Any<CancellationToken>()).Returns(physical);

        await HandleFreeDownloadAsync(decision);

        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.LibraryStep);
        await _freeDownload.DidNotReceive().ResolveAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_FailTheQueuedDecision_WhenTheMirrorUrlIsNotAbsolute()
    {
        var decision = await GivenQueuedFreeDownloadAsync("dailyuploads.net/r4o2q99kc0bp");

        await HandleFreeDownloadAsync(decision);

        decision.ErrorMessage.Should().Be(FeedImportError.FreeDownloadFailed.Description);
    }

    [Fact]
    public async Task Handle_Should_DepositFileAndLinkImportJob_WhenPreferredMirrorWorks()
    {
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        decision.ImportJobId.Should().Be(_importJob.Id);
        decision.ChosenMirror.Should().Be(FichierUrl);
        await _debridLink.Received(1).UnlockAsync(FichierUrl, Arg.Any<CancellationToken>());
        await _debridLink.DidNotReceive().UnlockAsync(RapidgatorUrl, Arg.Any<CancellationToken>());
        await _createImportJob.Received(1).Handle(
            new CreateImportJobCommand("Blacksad T03.cbz", TargetPath, 1_000, _library.Id, s_userId), Arg.Any<CancellationToken>());
        _storage.Received(1).DepositFile(TempPath, TargetPath);
        _enqueuer.Received(1).Enqueue(_importJob.Id);
        _autoRetryDownloads.DidNotReceiveWithAnyArgs().Add(default!);
    }

    [Fact]
    public async Task Handle_Should_RecordTheDownload_WhenTheDecisionWasRetriedAutomatically()
    {
        GivenHosts(fichierUp: false, rapidgatorUp: false);
        var decision = GivenDecision();
        await HandleAsync(decision);
        decision.RetryAutomatically(_ => true).IsSuccess.Should().BeTrue();
        decision.RecordLinks([new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", 1_000, [new DownloadMirror(FichierUrl, "1fichier.com")])], new ParsedComicTitle("Blacksad", null, 3), "2 miroirs", FeedImportDecidedBy.Auto);
        GivenHosts(fichierUp: true, rapidgatorUp: true);

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        _autoRetryDownloads.Received(1).Add(Arg.Is<AutoRetryDownload>(d =>
            d.DecisionId == decision.Id && d.UserId == s_userId && d.AutoRetryCount == 1));
    }

    [Fact]
    public async Task Handle_Should_CreateImportJobBeforeDepositingFile_WhenDownloadSucceeds()
    {
        var decision = GivenDecision();

        await HandleAsync(decision);

        Received.InOrder(() =>
        {
            _createImportJob.Handle(Arg.Any<CreateImportJobCommand>(), Arg.Any<CancellationToken>());
            _storage.DepositFile(TempPath, TargetPath);
            _enqueuer.Enqueue(_importJob.Id);
        });
    }

    [Fact]
    public async Task Handle_Should_ReturnUnauthorizedWithoutLoading_WhenApiKeyIsMissing()
    {
        _debridLinkSettings.ApiKey = " ";
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.Error.Should().Be(FeedImportError.DebridLinkUnauthorized);
        decision.Status.Should().Be(FeedImportDecisionStatus.LinksExtracted);
        await _repository.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_DoNothing_WhenDecisionIsNotLinksExtracted()
    {
        var decision = FeedImportDecision.Create(s_userId, 8, "Pending", "https://planete-bd.org/8", null).Value!;
        _repository.GetByIdAsync(decision.Id, Arg.Any<CancellationToken>()).Returns(decision);

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Pending);
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _unitOfWork.DidNotReceive().SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_CreateDigitalTargetLibrary_WhenItDoesNotExist()
    {
        _libraryReadService.GetByNameAsync("Imported", s_userId, Arg.Any<CancellationToken>()).Returns((Library?)null);
        _createLibrary.Handle(Arg.Any<CreateLibraryCommand>(), Arg.Any<CancellationToken>()).Returns(_library);
        var decision = GivenDecision();

        await HandleAsync(decision);

        await _createLibrary.Received(1).Handle(
            Arg.Is<CreateLibraryCommand>(c => c.Name == "Imported" && c.BookType == LibraryBookType.Digital && c.UserId == s_userId),
            Arg.Any<CancellationToken>());
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
    }

    [Fact]
    public async Task Handle_Should_FailBeforeDownloading_WhenTargetLibraryIsPhysical()
    {
        var physical = Library.Create("Imported", "#5C6BC0", "CollectionsBookmark", LibraryBookType.Physical, s_userId).Value!;
        _libraryReadService.GetByNameAsync("Imported", s_userId, Arg.Any<CancellationToken>()).Returns(physical);
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.LibraryStep);
        decision.ErrorMessage.Should().Be(FeedImportError.TargetLibraryInvalid.Description);
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_TryNextMirrorAndTraceFailure_WhenFirstMirrorIsUnavailable()
    {
        _debridLink.UnlockAsync(FichierUrl, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DebridLinkFile>(FeedImportError.DebridLinkFileUnavailable));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        decision.ChosenMirror.Should().Be(RapidgatorUrl);
        decision.Events.Should().Contain(e => e.Description == $"Mirror 1fichier.com failed: {FeedImportError.DebridLinkFileUnavailable.Description}");
    }

    [Fact]
    public async Task Handle_Should_SaveMirrorFailureBeforeTryingNextMirror_WhenFirstMirrorFails()
    {
        _debridLink.UnlockAsync(FichierUrl, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DebridLinkFile>(FeedImportError.DebridLinkFileUnavailable));
        var decision = GivenDecision();

        await HandleAsync(decision);

        Received.InOrder(() =>
        {
            _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()); // StartDownload
            _debridLink.UnlockAsync(FichierUrl, Arg.Any<CancellationToken>());
            _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()); // mirror failure
            _debridLink.UnlockAsync(RapidgatorUrl, Arg.Any<CancellationToken>());
            _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()); // MarkDownloaded
        });
    }

    [Fact]
    public async Task Handle_Should_StillTryNextMirror_WhenMirrorFailureCannotBeSaved()
    {
        _debridLink.UnlockAsync(FichierUrl, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DebridLinkFile>(FeedImportError.DebridLinkFileUnavailable));
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success<int>(1), Result.Failure<int>(new TError("DB500", "down")), Result.Success<int>(1));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        decision.ChosenMirror.Should().Be(RapidgatorUrl);
    }

    [Fact]
    public async Task Handle_Should_StopWithoutTryingOtherMirrors_WhenQuotaIsReached()
    {
        _debridLink.UnlockAsync(FichierUrl, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DebridLinkFile>(FeedImportError.DebridLinkQuotaReached));
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.DownloadStep);
        decision.ErrorMessage.Should().Be(FeedImportError.DebridLinkQuotaReached.Description);
        await _debridLink.DidNotReceive().UnlockAsync(RapidgatorUrl, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_SkipMirrorsDebridLinkDoesNotSupport_WhenDomainListIsAvailable()
    {
        _debridLink.GetSupportedDomainsAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success<IReadOnlyList<string>>(["rapidgator.net"]));
        var decision = GivenDecision();

        await HandleAsync(decision);

        await _debridLink.DidNotReceive().UnlockAsync(FichierUrl, Arg.Any<CancellationToken>());
        decision.ChosenMirror.Should().Be(RapidgatorUrl);
        decision.Events.Select(e => e.Description).Where(d => d.StartsWith("Mirror ", StringComparison.Ordinal))
            .Should().Equal($"Mirror 1fichier.com failed: {FeedImportError.DebridLinkHostNotSupported.Description}");
    }

    [Fact]
    public async Task Handle_Should_NotDownload_WhenDownloadUrlHostIsNotAllowed()
    {
        _debridLink.UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DebridLinkFile>(new DebridLinkFile("Blacksad T03.cbz", 1_000, new Uri("https://evil.example/file.cbz"))));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorMessage.Should().Contain("evil.example");
        await _downloader.DidNotReceive().DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_FailWithoutDownloading_WhenFileTypeIsNotSupported()
    {
        _debridLink.UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DebridLinkFile>(new DebridLinkFile("Blacksad T03.exe", 1_000, s_downloadUrl)));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorMessage.Should().Contain("Blacksad T03.exe");
        await _debridLink.Received(1).UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _downloader.DidNotReceive().DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_FailWithoutDownloading_WhenAnnouncedSizeExceedsLimit()
    {
        _debridLink.UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DebridLinkFile>(new DebridLinkFile("Blacksad T03.cbz", 11L * 1024 * 1024, s_downloadUrl)));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.ErrorMessage.Should().Be(FeedImportError.FileTooLarge.Description);
        await _downloader.DidNotReceive().DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_DiscardTempFileWithoutDeposit_WhenImportJobCannotBeCreated()
    {
        _createImportJob.Handle(Arg.Any<CreateImportJobCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<ImportJob>(ImportJobError.AlreadyQueued));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.ImportStep);
        _downloader.Received(1).Discard(TempPath);
        _storage.DidNotReceiveWithAnyArgs().DepositFile(default!, default!);
        _enqueuer.DidNotReceiveWithAnyArgs().Enqueue(default);
    }

    [Fact]
    public async Task Handle_Should_FailImportJobAndDecision_WhenDepositFails()
    {
        _storage.DepositFile(TempPath, TargetPath).Returns(Result.Failure(ImportDirectoryStorageError.DepositFailed));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorMessage.Should().Be(ImportDirectoryStorageError.DepositFailed.Description);
        _importJob.Status.Should().Be(ImportJobStatus.Failed);
        _importJob.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.ImportStep);
        _importJob.ErrorMessage.Should().Be(ImportDirectoryStorageError.DepositFailed.Description);
        _downloader.Received(1).Discard(TempPath);
        _enqueuer.DidNotReceiveWithAnyArgs().Enqueue(default);
    }

    [Fact]
    public void OrderByPriority_Should_SortByConfiguredHostsAndKeepPageOrderForOthers()
    {
        IReadOnlyList<DownloadMirror> mirrors =
        [
            new("https://katfile.biz/a", "katfile.biz"),
            new("https://fileq.net/b", "fileq.net"),
            new("https://www.rapidgator.net/c", "www.rapidgator.net"),
            new("https://1fichier.com/d", "1fichier.com")
        ];

        var ordered = DownloadFeedImportDecisionCommandHandler.OrderByPriority(mirrors, ["1fichier.com", "rapidgator.net"]);

        ordered.Select(m => m.Host).Should().Equal("1fichier.com", "www.rapidgator.net", "katfile.biz", "fileq.net");
    }

    [Fact]
    public void OrderByPriority_Should_Throw_WhenAnArgumentIsNull()
    {
        var withoutMirrors = () => DownloadFeedImportDecisionCommandHandler.OrderByPriority(null!, []);
        var withoutPriority = () => DownloadFeedImportDecisionCommandHandler.OrderByPriority([], null!);

        withoutMirrors.Should().Throw<ArgumentNullException>();
        withoutPriority.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task Handle_Should_Throw_WhenTheCommandIsNull()
    {
        var act = () => _handler.Handle(null!, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task Handle_Should_ReturnBadRequest_WhenTheDecisionIdIsEmpty()
    {
        var result = await _handler.Handle(new DownloadFeedImportDecisionCommand(Guid.Empty), TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.BadRequest);
        await _repository.DidNotReceiveWithAnyArgs().GetByIdAsync(default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenTheDecisionDoesNotExist()
    {
        var result = await _handler.Handle(new DownloadFeedImportDecisionCommand(Guid.CreateVersion7()), TestContext.Current.CancellationToken);

        result.Error.Should().Be(FeedImportError.NotFound);
    }

    [Fact]
    public async Task Handle_Should_FailTheDecision_WhenTheTargetLibraryCannotBeCreated()
    {
        _libraryReadService.GetByNameAsync("Imported", s_userId, Arg.Any<CancellationToken>()).Returns((Library?)null);
        _createLibrary.Handle(Arg.Any<CreateLibraryCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<Library>(new TError("LIB500", "Library not created")));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.LibraryStep);
        decision.ErrorMessage.Should().Be("Library not created");
    }

    [Fact]
    public async Task Handle_Should_FailTheDecision_WhenTheImportDirectoryOfTheLibraryCannotBeCreated()
    {
        _storage.EnsureExists(_library.ImportDirectoryName).Returns(Result.Failure(new TError("DIR500", "Directory not created")));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.LibraryStep);
        decision.ErrorMessage.Should().Be("Directory not created");
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ReturnTheSaveError_WhenTheStartOfTheDownloadCannotBeSaved()
    {
        var error = new TError("DB500", "down");
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<int>(error));
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.Error.Should().Be(error);
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_FailTheDecision_WhenDebridLinkSupportsNoMirror()
    {
        _debridLink.GetSupportedDomainsAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success<IReadOnlyList<string>>(["katfile.biz"]));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.DownloadStep);
        decision.ErrorMessage.Should().Be(FeedImportError.DebridLinkHostNotSupported.Description);
        await _debridLink.DidNotReceive().UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_TryTheMirrorsByPriority_WhenTheDomainListIsUnavailable()
    {
        _debridLink.GetSupportedDomainsAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Failure<IReadOnlyList<string>>(new TError("DL500", "down")));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        decision.ChosenMirror.Should().Be(FichierUrl);
    }

    [Fact]
    public async Task Handle_Should_UseTheFileNameOfTheLink_WhenDebridLinkGivesNone()
    {
        _debridLink.UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DebridLinkFile>(new DebridLinkFile(" ", 1_000, s_downloadUrl)));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        _storage.Received(1).GetAvailableFilePath(_library.ImportDirectoryName, "Blacksad T03.cbz");
    }

    [Fact]
    public async Task Handle_Should_Download_WhenTheSizeIsExactlyTheLimit()
    {
        _debridLink.UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DebridLinkFile>(new DebridLinkFile("Blacksad T03.cbz", 10L * 1024 * 1024, s_downloadUrl)));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        await _downloader.Received(1).DownloadAsync(s_downloadUrl, 10L * 1024 * 1024, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_NotDownload_WhenTheDownloadUrlIsNotHttps()
    {
        _debridLink.UnlockAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<DebridLinkFile>(new DebridLinkFile("Blacksad T03.cbz", 1_000, new Uri("http://srv1.debrid.link/dl/abc/Blacksad T03.cbz"))));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        await _downloader.DidNotReceive().DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_FailTheDecision_WhenEveryDownloadFails()
    {
        _downloader.DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DownloadedFile>(new TError("DL502", "Connection lost")));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.DownloadStep);
        decision.ErrorMessage.Should().Be("Connection lost");
        await _downloader.Received(2).DownloadAsync(Arg.Any<Uri>(), Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_DiscardTheFile_WhenNoNameIsFreeInTheImportDirectory()
    {
        _storage.GetAvailableFilePath(_library.ImportDirectoryName, "Blacksad T03.cbz")
            .Returns(Result.Failure<string>(new TError("DIR409", "No free name")));
        var decision = GivenDecision();

        await HandleAsync(decision);

        decision.ErrorStep.Should().Be(DownloadFeedImportDecisionCommandHandler.ImportStep);
        decision.ErrorMessage.Should().Be("No free name");
        _downloader.Received(1).Discard(TempPath);
        await _createImportJob.DidNotReceiveWithAnyArgs().Handle(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Handle_Should_ReturnTheSaveError_AndNotEnqueue_WhenTheDownloadedDecisionCannotBeSaved()
    {
        var error = new TError("DB500", "down");
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(Result.Success<int>(1), Result.Failure<int>(error));
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.Error.Should().Be(error);
        _enqueuer.DidNotReceiveWithAnyArgs().Enqueue(default);
    }

    [Fact]
    public async Task Handle_Should_ReturnTheSaveError_WhenTheFailureCannotBeSaved()
    {
        var error = new TError("DB500", "down");
        var physical = Library.Create("Imported", "#5C6BC0", "CollectionsBookmark", LibraryBookType.Physical, s_userId).Value!;
        _libraryReadService.GetByNameAsync("Imported", s_userId, Arg.Any<CancellationToken>()).Returns(physical);
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>()).Returns(Result.Failure<int>(error));
        var decision = GivenDecision();

        var result = await HandleAsync(decision);

        result.Error.Should().Be(error);
    }
}
