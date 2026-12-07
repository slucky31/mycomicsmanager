using Domain.FeedImports;

namespace Domain.UnitTests.FeedImports;

public class FeedImportDecisionTransitionTests
{
    private static readonly Guid s_userId = Guid.CreateVersion7();
    private static readonly Guid s_bookId = Guid.CreateVersion7();
    private static readonly ParsedComicTitle s_parsed = new("Blacksad", "Âme rouge", 3);

    private static readonly DownloadCandidate s_candidate = new(
        "Blacksad T03", "Blacksad T03.cbz", 50_000_000,
        [new DownloadMirror("https://1fichier.com/?abc", "1fichier.com"), new DownloadMirror("https://rapidgator.net/file/x/Blacksad T03.cbz.html", "rapidgator.net")]);

    private static FeedImportDecision CreatePending() =>
        FeedImportDecision.Create(s_userId, 42, "Blacksad - Tome 3", "https://planete-bd.org/blacksad-3", null).Value!;

    private static FeedImportDecision CreateAwaiting(FeedImportArbitrationKind kind, Guid? matchedBookId = null)
    {
        var decision = CreatePending();
        decision.RequestArbitration(kind, [s_candidate], s_parsed, matchedBookId, "À arbitrer", FeedImportDecidedBy.Auto);
        return decision;
    }

    [Fact]
    public void RecordLinks_Should_StoreCandidatesAndParsedTitle_WhenPending()
    {
        var decision = CreatePending();

        var result = decision.RecordLinks([s_candidate], s_parsed, "2 miroirs trouvés", FeedImportDecidedBy.Auto);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.LinksExtracted);
        decision.Reason.Should().Be("2 miroirs trouvés");
        decision.ParsedSerie.Should().Be("Blacksad");
        decision.ParsedTitle.Should().Be("Âme rouge");
        decision.ParsedVolume.Should().Be(3);
        decision.GetCandidates().Should().ContainSingle().Which.Should().BeEquivalentTo(s_candidate);
        var lastEvent = decision.Events[^1];
        lastEvent.PreviousStatus.Should().Be(FeedImportDecisionStatus.Pending);
        lastEvent.Status.Should().Be(FeedImportDecisionStatus.LinksExtracted);
    }

    [Fact]
    public void RecordLinks_Should_KeepEachHostOfTheLinksOnce_InOrder()
    {
        var decision = CreatePending();
        var other = new DownloadCandidate("Blacksad T04", null, null,
            [new DownloadMirror("https://1fichier.com/?def", " 1Fichier.com "), new DownloadMirror("https://turbobit.net/x.html", "turbobit.net")]);

        decision.RecordLinks([s_candidate, other], s_parsed, "2 livres", FeedImportDecidedBy.Auto);

        decision.Hosts.Should().Equal("1fichier.com", "rapidgator.net", "turbobit.net");
    }

    [Fact]
    public void RecordLinks_Should_ReturnBadRequest_WhenNoCandidateOrCandidateWithoutMirror()
    {
        var decision = CreatePending();

        decision.RecordLinks([], s_parsed, "r", FeedImportDecidedBy.Auto).Error.Should().Be(FeedImportError.BadRequest);
        decision.RecordLinks([s_candidate with { Mirrors = [] }], s_parsed, "r", FeedImportDecidedBy.Auto).Error.Should().Be(FeedImportError.BadRequest);
        decision.Status.Should().Be(FeedImportDecisionStatus.Pending);
    }

    [Fact]
    public void RecordLinks_Should_ReturnInvalidTransition_WhenAlreadyExtracted()
    {
        var decision = CreatePending();
        decision.RecordLinks([s_candidate], s_parsed, "r", FeedImportDecidedBy.Auto);

        var result = decision.RecordLinks([s_candidate], s_parsed, "r", FeedImportDecidedBy.Auto);

        result.Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void RequestArbitration_Should_SetKindAndMatchedBook_WhenPending()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.ProbableDuplicate, s_bookId);

        decision.Status.Should().Be(FeedImportDecisionStatus.AwaitingArbitration);
        decision.ArbitrationKind.Should().Be(FeedImportArbitrationKind.ProbableDuplicate);
        decision.MatchedBookId.Should().Be(s_bookId);
        decision.ParsedSerie.Should().Be("Blacksad");
        decision.GetCandidates().Should().ContainSingle();
    }

    [Fact]
    public void RequestArbitration_Should_ReturnBadRequest_WhenKindIsNone()
    {
        var result = CreatePending().RequestArbitration(FeedImportArbitrationKind.None, [s_candidate], s_parsed, null, "r", FeedImportDecidedBy.Auto);

        result.Error.Should().Be(FeedImportError.BadRequest);
    }

    [Fact]
    public void MarkDuplicate_Should_SkipDecision_WhenUserResolvesAmbiguousLinks()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.AmbiguousLinks);

        var result = decision.MarkDuplicate([s_candidate], s_parsed, s_bookId, "Doublon", FeedImportDecidedBy.User);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.SkippedDuplicate);
        decision.MatchedBookId.Should().Be(s_bookId);
        decision.ArbitrationKind.Should().Be(FeedImportArbitrationKind.None);
        decision.DecidedBy.Should().Be(FeedImportDecidedBy.User);
    }

    [Fact]
    public void MarkDuplicate_Should_ReturnBadRequest_WhenBookIdIsEmpty()
    {
        CreatePending().MarkDuplicate([s_candidate], s_parsed, Guid.Empty, "r", FeedImportDecidedBy.Auto)
            .Error.Should().Be(FeedImportError.BadRequest);
    }

    [Fact]
    public void ConfirmNotDuplicate_Should_ClearMatchAndExtractLinks_WhenProbableDuplicate()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.ProbableDuplicate, s_bookId);

        var result = decision.ConfirmNotDuplicate();

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.LinksExtracted);
        decision.MatchedBookId.Should().BeNull();
        decision.DecidedBy.Should().Be(FeedImportDecidedBy.User);
        decision.Reason.Should().Be("Not a duplicate (confirmed by the user).");
    }

    [Fact]
    public void ConfirmDuplicate_Should_SkipDecision_WhenProbableDuplicate()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.ProbableDuplicate, s_bookId);

        var result = decision.ConfirmDuplicate();

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.SkippedDuplicate);
        decision.MatchedBookId.Should().Be(s_bookId);
        decision.Reason.Should().Be("Duplicate confirmed by the user.");
    }

    [Fact]
    public void ConfirmDuplicate_Should_ReturnInvalidTransition_WhenArbitrationIsAboutLinks()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.AmbiguousLinks, s_bookId);

        decision.ConfirmDuplicate().Error.Should().Be(FeedImportError.InvalidStatusTransition);
        decision.ConfirmNotDuplicate().Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void Fail_Should_RecordStepAndMessage_WhenPending()
    {
        var decision = CreatePending();

        var result = decision.Fail("Source", "Domaine source non autorisé.");

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be("Source");
        decision.ErrorMessage.Should().Be("Domaine source non autorisé.");
        decision.Reason.Should().Be("Domaine source non autorisé.");
    }

    [Fact]
    public void Fail_Should_ReturnInvalidTransition_WhenDecisionIsFinal()
    {
        var decision = CreatePending();
        decision.Fail("Source", "x");

        decision.Fail("Source", "y").Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void FailWithLinks_Should_KeepCandidatesAndParsedTitle_WhenPending()
    {
        var decision = CreatePending();

        var result = decision.FailWithLinks([s_candidate], s_parsed, "Link extraction", "Host not supported: fileq.net.");

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Failed);
        decision.ErrorStep.Should().Be("Link extraction");
        decision.ErrorMessage.Should().Be("Host not supported: fileq.net.");
        decision.ParsedVolume.Should().Be(3);
        decision.GetCandidates().Should().ContainSingle().Which.Should().BeEquivalentTo(s_candidate);
        decision.Hosts.Should().Equal("1fichier.com", "rapidgator.net");
    }

    [Fact]
    public void FailWithLinks_Should_ReturnBadRequestAndKeepPending_WhenCandidateHasNoMirror()
    {
        var decision = CreatePending();

        var result = decision.FailWithLinks([s_candidate with { Mirrors = [] }], s_parsed, "Link extraction", "x");

        result.Error.Should().Be(FeedImportError.BadRequest);
        decision.Status.Should().Be(FeedImportDecisionStatus.Pending);
        decision.Links.Should().BeNull();
    }

    [Fact]
    public void CreateSibling_Should_CopyEntryWithNextItemIndex_WhenPending()
    {
        var decision = CreatePending();

        var result = decision.CreateSibling(2);

        result.IsSuccess.Should().BeTrue();
        var sibling = result.Value!;
        sibling.Id.Should().NotBe(decision.Id);
        sibling.ItemIndex.Should().Be(2);
        sibling.MinifluxEntryId.Should().Be(decision.MinifluxEntryId);
        sibling.UserId.Should().Be(decision.UserId);
        sibling.EntryUrl.Should().Be(decision.EntryUrl);
        sibling.CreatedAt.Should().Be(decision.CreatedAt);
        sibling.Status.Should().Be(FeedImportDecisionStatus.Pending);
        sibling.Reason.Should().Be("Book 3 found in the article.");
        sibling.Events.Should().ContainSingle();
    }

    [Fact]
    public void CreateSibling_Should_Fail_WhenIndexIsInvalidOrDecisionAlreadyAnalyzed()
    {
        var decision = CreatePending();
        decision.CreateSibling(0).Error.Should().Be(FeedImportError.BadRequest);
        decision.CreateSibling(1).Value!.CreateSibling(2).Error.Should().Be(FeedImportError.BadRequest);

        decision.RecordLinks([s_candidate], s_parsed, "r", FeedImportDecidedBy.Auto);
        decision.CreateSibling(1).Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void RecordLinks_Should_KeepManualMirrorsOutOfTheHosts()
    {
        var decision = CreatePending();
        var candidate = s_candidate with { ManualMirrors = [new DownloadMirror("https://fileq.net/abc.html", "fileq.net")] };

        decision.RecordLinks([candidate], s_parsed, "r", FeedImportDecidedBy.Auto);

        decision.GetCandidates().Should().ContainSingle().Which.ManualMirrors.Should().ContainSingle().Which.Host.Should().Be("fileq.net");
        decision.Hosts.Should().Equal("1fichier.com", "rapidgator.net");
    }

    [Fact]
    public void GetCandidates_Should_ReturnEmpty_WhenNoLinksRecorded()
    {
        CreatePending().GetCandidates().Should().BeEmpty();
    }

    private static FeedImportDecision CreateDownloading()
    {
        var decision = CreatePending();
        decision.RecordLinks([s_candidate], s_parsed, "r", FeedImportDecidedBy.Auto);
        decision.StartDownload();
        return decision;
    }

    [Fact]
    public void StartDownload_Should_MoveToDownloading_WhenLinksExtracted()
    {
        var decision = CreatePending();
        decision.RecordLinks([s_candidate], s_parsed, "r", FeedImportDecidedBy.Auto);

        var result = decision.StartDownload();

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloading);
        decision.Reason.Should().Be("Downloading through Debrid-Link.");
        decision.Events[^1].PreviousStatus.Should().Be(FeedImportDecisionStatus.LinksExtracted);
    }

    [Fact]
    public void StartDownload_Should_ReturnInvalidTransition_WhenAwaitingArbitration()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.AmbiguousLinks);

        decision.StartDownload().Error.Should().Be(FeedImportError.InvalidStatusTransition);
        decision.Status.Should().Be(FeedImportDecisionStatus.AwaitingArbitration);
    }

    [Fact]
    public void NoteMirrorFailure_Should_AddEventWithoutChangingStatus_WhenDownloading()
    {
        var decision = CreateDownloading();
        var eventCount = decision.Events.Count;

        var result = decision.NoteMirrorFailure("1fichier.com", "Fichier indisponible");

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloading);
        decision.Events.Should().HaveCount(eventCount + 1);
        decision.Events[^1].Description.Should().Be("Mirror 1fichier.com failed: Fichier indisponible");
    }

    [Fact]
    public void NoteMirrorFailure_Should_Fail_WhenNotDownloadingOrArgumentsMissing()
    {
        CreatePending().NoteMirrorFailure("1fichier.com", "err").Error.Should().Be(FeedImportError.InvalidStatusTransition);
        CreateDownloading().NoteMirrorFailure(" ", "err").Error.Should().Be(FeedImportError.BadRequest);
    }

    [Fact]
    public void NoteFreeDownloadQueued_Should_AddEventWithoutChangingStatus_WhenDownloading()
    {
        var decision = CreateDownloading();

        var result = decision.NoteFreeDownloadQueued(["dailyuploads.net"]);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloading);
        decision.Events[^1].Description.Should().Be("Free download queued (dailyuploads.net).");
    }

    [Fact]
    public void NoteFreeDownloadQueued_Should_Fail_WhenNotDownloadingOrNoHost()
    {
        CreatePending().NoteFreeDownloadQueued(["dailyuploads.net"]).Error.Should().Be(FeedImportError.InvalidStatusTransition);
        CreateDownloading().NoteFreeDownloadQueued([]).Error.Should().Be(FeedImportError.BadRequest);
        CreateDownloading().NoteFreeDownloadQueued(null!).Error.Should().Be(FeedImportError.BadRequest);
    }

    [Fact]
    public void MarkDownloaded_Should_LinkImportJobAndMirror_WhenDownloading()
    {
        var decision = CreateDownloading();
        var jobId = Guid.CreateVersion7();

        var result = decision.MarkDownloaded("https://1fichier.com/?abc", jobId, "À trier");

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
        decision.ImportJobId.Should().Be(jobId);
        decision.ChosenMirror.Should().Be("https://1fichier.com/?abc");
        decision.Reason.Should().Contain("\"À trier\"");
    }

    [Fact]
    public void MarkDownloaded_Should_Fail_WhenArgumentsMissingOrNotDownloading()
    {
        CreateDownloading().MarkDownloaded("https://1fichier.com/?abc", Guid.Empty, "À trier").Error.Should().Be(FeedImportError.BadRequest);
        CreatePending().MarkDownloaded("https://1fichier.com/?abc", Guid.CreateVersion7(), "À trier").Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void Fail_Should_ReturnInvalidTransition_WhenDecisionIsDownloaded()
    {
        var decision = CreateDownloading();
        decision.MarkDownloaded("https://1fichier.com/?abc", Guid.CreateVersion7(), "À trier");

        decision.Fail("Import", "err").Error.Should().Be(FeedImportError.InvalidStatusTransition);
        decision.Status.Should().Be(FeedImportDecisionStatus.Downloaded);
    }

    // ── Manual actions ───────────────────────────────────────────────────────

    private static FeedImportDecision CreateSkippedDuplicate()
    {
        var decision = CreatePending();
        decision.MarkDuplicate([s_candidate], s_parsed, s_bookId, "Doublon", FeedImportDecidedBy.Auto);
        return decision;
    }

    [Fact]
    public void Ignore_Should_MoveToIgnoredByUser_WhenDecisionIsActive()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.AmbiguousLinks);

        var result = decision.Ignore();

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Ignored);
        decision.Reason.Should().Be("Ignored by the user.");
        decision.DecidedBy.Should().Be(FeedImportDecidedBy.User);
        decision.ArbitrationKind.Should().Be(FeedImportArbitrationKind.None);
    }

    [Fact]
    public void Ignore_Should_ReturnInvalidTransition_WhenDownloading()
    {
        CreateDownloading().Ignore().Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void ForceDownload_Should_ExtractLinksAndClearMatch_WhenSkippedAsDuplicate()
    {
        var decision = CreateSkippedDuplicate();

        var result = decision.ForceDownload();

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.LinksExtracted);
        decision.MatchedBookId.Should().BeNull();
        decision.DecidedBy.Should().Be(FeedImportDecidedBy.User);
        decision.Reason.Should().Be("Download forced by the user (duplicate ignored).");
    }

    [Fact]
    public void ForceDownload_Should_ExtractLinks_WhenAwaitingAProbableDuplicate()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.ProbableDuplicate, s_bookId);

        decision.ForceDownload().IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.LinksExtracted);
    }

    [Fact]
    public void ForceDownload_Should_ReturnInvalidTransition_WhenLinksAreAmbiguous()
    {
        CreateAwaiting(FeedImportArbitrationKind.AmbiguousLinks).ForceDownload().Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void Retry_Should_ReopenAndClearError_WhenFailed()
    {
        var decision = CreateDownloading();
        decision.Fail("Téléchargement", "Quota atteint");

        var result = decision.Retry(DateTime.UtcNow);

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Pending);
        decision.ErrorStep.Should().BeNull();
        decision.ErrorMessage.Should().BeNull();
        decision.GetCandidates().Should().ContainSingle();
        decision.Reason.Should().Be("Retried by the user.");
    }

    [Fact]
    public void Retry_Should_AcceptInterruptedDownloadOnlyAfterStaleDelay()
    {
        var decision = CreateDownloading();

        decision.Retry(DateTime.UtcNow).Error.Should().Be(FeedImportError.InvalidStatusTransition);
        decision.Retry(DateTime.UtcNow + FeedImportConstants.StaleDownloadDelay).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void CanDelete_Should_RejectRunningDownloadUntilStaleDelay()
    {
        var decision = CreateDownloading();

        decision.CanDelete(DateTime.UtcNow).Should().BeFalse();
        decision.CanDelete(DateTime.UtcNow + FeedImportConstants.StaleDownloadDelay).Should().BeTrue();
    }

    [Fact]
    public void CanDelete_Should_BeTrue_WhenDecisionIsNotDownloading()
    {
        var decision = CreatePending();

        decision.CanDelete(DateTime.UtcNow).Should().BeTrue();
    }

    [Fact]
    public void Retry_Should_ReturnInvalidTransition_WhenDecisionIsDownloaded()
    {
        var decision = CreateDownloading();
        decision.MarkDownloaded("https://1fichier.com/?abc", Guid.CreateVersion7(), "À trier");

        decision.Retry(DateTime.UtcNow.AddDays(1)).Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void Correct_Should_StoreParsedTitleAndReopen_WhenSkippedAsDuplicate()
    {
        var decision = CreateSkippedDuplicate();

        var result = decision.Correct(new ParsedComicTitle("Blacksad", "L'enfer, le silence", 4));

        result.IsSuccess.Should().BeTrue();
        decision.Status.Should().Be(FeedImportDecisionStatus.Pending);
        decision.ParsedVolume.Should().Be(4);
        decision.ParsedTitle.Should().Be("L'enfer, le silence");
        decision.MatchedBookId.Should().BeNull();
        decision.Reason.Should().Be("Corrected by the user: Blacksad T4 · L'enfer, le silence.");
    }

    [Fact]
    public void Correct_Should_Fail_WhenSerieIsMissingOrLinksAreAmbiguous()
    {
        CreateSkippedDuplicate().Correct(new ParsedComicTitle(" ", null, 4)).Error.Should().Be(FeedImportError.BadRequest);
        var ambiguous = CreatePending();
        ambiguous.RequestArbitration(FeedImportArbitrationKind.AmbiguousLinks, [s_candidate, s_candidate with { FileName = "Autre.cbz" }],
            s_parsed, null, "Ambigu", FeedImportDecidedBy.Auto);

        ambiguous.Correct(s_parsed).Error.Should().Be(FeedImportError.InvalidStatusTransition);
    }

    [Fact]
    public void ConfirmDuplicate_Should_ReturnInvalidTransition_WhenNoBookIsMatched()
    {
        var decision = CreateAwaiting(FeedImportArbitrationKind.ProbableDuplicate);

        decision.ConfirmDuplicate().Error.Should().Be(FeedImportError.InvalidStatusTransition);
        decision.Status.Should().Be(FeedImportDecisionStatus.AwaitingArbitration);
    }

    [Fact]
    public void RequestArbitration_Should_ReturnBadRequest_WhenOneOfTheCandidatesHasNoMirror()
    {
        IReadOnlyList<DownloadCandidate> candidates = [s_candidate, s_candidate with { FileName = "Autre.cbz", Mirrors = [] }];
        var decision = CreatePending();

        decision.RequestArbitration(FeedImportArbitrationKind.AmbiguousLinks, candidates, s_parsed, null, "r", FeedImportDecidedBy.Auto)
            .Error.Should().Be(FeedImportError.BadRequest);
        decision.MarkDuplicate(candidates, s_parsed, s_bookId, "r", FeedImportDecidedBy.Auto).Error.Should().Be(FeedImportError.BadRequest);
        decision.Status.Should().Be(FeedImportDecisionStatus.Pending);
        decision.Links.Should().BeNull();
    }

    [Fact]
    public void RecordLinks_Should_LeaveTheBlankHostsOut()
    {
        var decision = CreatePending();
        var candidate = s_candidate with { Mirrors = [new DownloadMirror("https://1fichier.com/?abc", "1fichier.com"), new DownloadMirror("https://x.net/y", "  ")] };

        decision.RecordLinks([candidate], s_parsed, "r", FeedImportDecidedBy.Auto);

        decision.Hosts.Should().Equal("1fichier.com");
    }

    [Theory]
    [InlineData(" ", "Quota atteint")]
    [InlineData("Téléchargement", " ")]
    public void Fail_Should_ReturnBadRequest_WhenTheStepOrTheMessageIsBlank(string step, string errorMessage)
    {
        var decision = CreatePending();

        decision.Fail(step, errorMessage).Error.Should().Be(FeedImportError.BadRequest);
        decision.FailWithLinks([s_candidate], s_parsed, step, errorMessage).Error.Should().Be(FeedImportError.BadRequest);
        decision.Status.Should().Be(FeedImportDecisionStatus.Pending);
        decision.Links.Should().BeNull();
        decision.ParsedSerie.Should().BeNull();
    }

    [Fact]
    public void Fail_Should_TruncateTheStepTheMessageAndTheReason()
    {
        var decision = CreatePending();

        decision.Fail(new string('s', FeedImportConstants.MaxErrorStepLength + 1), new string('m', FeedImportConstants.MaxErrorMessageLength + 1));

        decision.ErrorStep.Should().HaveLength(FeedImportConstants.MaxErrorStepLength);
        decision.ErrorMessage.Should().HaveLength(FeedImportConstants.MaxErrorMessageLength);
        decision.Reason.Should().HaveLength(FeedImportConstants.MaxReasonLength);
    }

    [Fact]
    public void CanDelete_Should_AcceptTheDownload_FromTheExactEndOfTheStaleDelay()
    {
        var decision = CreateDownloading();
        var staleAt = decision.UpdatedAt + FeedImportConstants.StaleDownloadDelay;

        decision.CanDelete(staleAt.AddTicks(-1)).Should().BeFalse();
        decision.CanDelete(staleAt).Should().BeTrue();
    }

    [Fact]
    public void Correct_Should_LeaveTheVolumeAndTheTitleOutOfTheReason_WhenTheyAreUnknown()
    {
        var decision = CreateSkippedDuplicate();

        decision.Correct(new ParsedComicTitle("Blacksad", " ", null)).IsSuccess.Should().BeTrue();

        decision.ParsedTitle.Should().BeNull();
        decision.ParsedVolume.Should().BeNull();
        decision.Reason.Should().Be("Corrected by the user: Blacksad.");
    }
}
