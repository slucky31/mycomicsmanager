using AwesomeAssertions;
using Domain.FeedImports;
using Web.Models;
using Xunit;

namespace Web.Tests.Models;

public sealed class FeedImportDecisionViewModelTests
{
    [Fact]
    public void From_Should_PrecomputeDisplayValues_WhenDecisionIsPending()
    {
        var publishedAt = new DateTime(2026, 9, 30, 18, 0, 0, DateTimeKind.Utc);
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad T3", "https://planete-bd.org/12", publishedAt).Value!;

        var viewModel = FeedImportDecisionViewModel.From(decision);

        viewModel.Id.Should().Be(decision.Id);
        viewModel.EntryTitle.Should().Be("Blacksad T3");
        viewModel.EntryUrl.Should().Be("https://planete-bd.org/12");
        viewModel.PublishedAt.Should().Be(publishedAt);
        viewModel.Status.Should().Be(FeedImportDecisionStatus.Pending);
        viewModel.StatusDisplay.Should().Be("Pending");
        viewModel.StatusCssClass.Should().Be("feed-status-neutral");
        viewModel.SubtitleDisplay.Should().BeNull();
        viewModel.SummaryDisplay.Should().Be(FeedImportDecision.CreatedReason);
        viewModel.Reason.Should().Be(FeedImportDecision.CreatedReason);
        viewModel.DecidedByDisplay.Should().Be("Automatic");
        viewModel.ParsedDisplay.Should().BeNull();
        viewModel.ErrorDisplay.Should().BeNull();
        var evt = viewModel.Events.Should().ContainSingle().Subject;
        evt.StatusDisplay.Should().Be("Pending");
        evt.Description.Should().Be(FeedImportDecision.CreatedReason);
    }

    private static readonly DownloadCandidate s_threeHosts = new("Blacksad T3", null, null,
    [
        new DownloadMirror("https://1fichier.com/?abc", "1fichier.com"),
        new DownloadMirror("https://turbobit.net/abc.html", "turbobit.net"),
        new DownloadMirror("https://rapidgator.net/file/abc", "rapidgator.net"),
    ]);

    private static FeedImportDecision WithLinks(params DownloadCandidate[] candidates)
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad T3", "https://planete-bd.org/12", null).Value!;
        decision.RecordLinks(candidates, new ParsedComicTitle("Blacksad", null, 3), "Links found", FeedImportDecidedBy.Auto);
        return decision;
    }

    [Fact]
    public void HostDisplay_Should_BeEmpty_WhenTheDecisionHasNoLink()
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad T3", "https://planete-bd.org/12", null).Value!;

        FeedImportDecisionViewModel.From(decision).HostDisplay.Should().BeNull();
    }

    [Fact]
    public void HostDisplay_Should_ShowTheHost_WhenTheLinksHaveOnlyOne()
    {
        var decision = WithLinks(s_threeHosts with { Mirrors = [s_threeHosts.Mirrors[1]] });

        FeedImportDecisionViewModel.From(decision).HostDisplay.Should().Be("turbobit.net");
    }

    [Fact]
    public void HostDisplay_Should_ShowTheFirstHostAndHowManyOthers_BeforeTheDownload()
    {
        FeedImportDecisionViewModel.From(WithLinks(s_threeHosts)).HostDisplay.Should().Be("1fichier.com +2");
    }

    [Fact]
    public void HostDisplay_Should_ShowTheHostUsed_WhenTheFileWasDownloaded()
    {
        var decision = WithLinks(s_threeHosts);
        decision.StartDownload();
        decision.MarkDownloaded("https://turbobit.net/abc.html", Guid.CreateVersion7(), "Imported");

        FeedImportDecisionViewModel.From(decision).HostDisplay.Should().Be("turbobit.net +2");
    }

    [Fact]
    public void SummaryDisplay_Should_ShowTheError_WhenDecisionFailed()
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad T3", "https://planete-bd.org/12", null).Value!;
        decision.Fail("Download", "File unavailable on the host (dead or deleted link).");

        var viewModel = FeedImportDecisionViewModel.From(decision);

        viewModel.StatusCssClass.Should().Be("feed-status-failed");
        viewModel.SummaryDisplay.Should().Be("Download: File unavailable on the host (dead or deleted link).");
    }

    [Fact]
    public void StatusCssClass_Should_BeRunning_WhenLinksAreExtracted()
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad T3", "https://planete-bd.org/12", null).Value!;
        decision.RecordLinks(
            [new DownloadCandidate("Blacksad T03", null, null, [new DownloadMirror("https://1fichier.com/?a", "1fichier.com")])],
            ParsedComicTitle.Empty, "1 lien", FeedImportDecidedBy.Auto);

        FeedImportDecisionViewModel.From(decision).StatusCssClass.Should().Be("feed-status-running");
    }

    [Fact]
    public void GetStatusDisplay_Should_ReturnLabel_ForEveryStatus()
    {
        FeedImportDecisionViewModel.FilterableStatuses.Should().NotContain(FeedImportDecisionStatus.Imported);
        Enum.GetValues<FeedImportDecisionStatus>()
            .Select(FeedImportDecisionViewModel.GetStatusDisplay)
            .Should().OnlyHaveUniqueItems().And.NotContain(label => string.IsNullOrWhiteSpace(label));
    }

    [Fact]
    public void From_Should_ExposeCandidatesAndArbitrationActions_WhenLinksAreAmbiguous()
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad - Tome 3", "https://planete-bd.org/12", null).Value!;
        var candidate = new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", 52_428_800,
            [new DownloadMirror("https://1fichier.com/?a", "1fichier.com")]);
        decision.RequestArbitration(FeedImportArbitrationKind.AmbiguousLinks, [candidate, candidate with { Label = "Autre" }],
            new ParsedComicTitle("Blacksad", null, 3), null, "Ambigu", FeedImportDecidedBy.Auto);

        var viewModel = FeedImportDecisionViewModel.From(decision);

        viewModel.CanChooseCandidate.Should().BeTrue();
        viewModel.CanResolveDuplicate.Should().BeFalse();
        viewModel.StatusCssClass.Should().Be("feed-status-decide");
        viewModel.StatusDisplay.Should().Be("To decide");
        viewModel.SubtitleDisplay.Should().Be("Blacksad · T3");
        viewModel.ParsedDisplay.Should().Be("Blacksad · T3");
        viewModel.Candidates.Should().HaveCount(2);
        viewModel.Candidates[0].Index.Should().Be(0);
        viewModel.Candidates[0].SizeDisplay.Should().Be("50.0 MB");
        viewModel.Candidates[0].Mirrors.Should().ContainSingle().Which.Host.Should().Be("1fichier.com");
        viewModel.Candidates[1].Index.Should().Be(1);
    }

    [Fact]
    public void From_Should_FlagDuplicateResolutionAndItemIndex_WhenSiblingIsProbableDuplicate()
    {
        var original = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad - Tomes 1 à 2", "https://planete-bd.org/12", null).Value!;
        var sibling = original.CreateSibling(1).Value!;
        var bookId = Guid.CreateVersion7();
        sibling.RequestArbitration(FeedImportArbitrationKind.ProbableDuplicate,
            [new DownloadCandidate("Blacksad_T02", "Blacksad_T02.cbz", null, [new DownloadMirror("https://1fichier.com/?b", "1fichier.com")])],
            new ParsedComicTitle("Blacksad", null, 2), bookId, "Doublon probable", FeedImportDecidedBy.Auto);

        var viewModel = FeedImportDecisionViewModel.From(sibling);

        viewModel.CanResolveDuplicate.Should().BeTrue();
        viewModel.CanChooseCandidate.Should().BeFalse();
        viewModel.MatchedBookId.Should().Be(bookId);
        viewModel.ItemDisplay.Should().Be("Book 2 of the article");
        viewModel.Candidates.Should().ContainSingle().Which.SizeDisplay.Should().BeNull();
    }

    [Fact]
    public void From_Should_LabelFirstBookAndFormatDates_WhenArticleHoldsSeveralBooks()
    {
        var publishedAt = new DateTime(2026, 10, 3, 17, 23, 0, DateTimeKind.Utc);
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 12, "Blacksad - Tomes 1 à 2", "https://planete-bd.org/12", publishedAt).Value!;

        var viewModel = FeedImportDecisionViewModel.From(decision, isPartOfMultiBookArticle: true);

        viewModel.ItemDisplay.Should().Be("Book 1 of the article");
        viewModel.PublishedAtDisplay.Should().Be(publishedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        viewModel.PublishedAtDisplay.Should().MatchRegex(@"^03/10/2026 \d{2}:\d{2}$");
        viewModel.CreatedAtDisplay.Should().MatchRegex(@"^\d{2}/\d{2}/\d{4} \d{2}:\d{2}$");
        viewModel.Events.Should().ContainSingle().Which.OccurredAtDisplay.Should().Be(viewModel.CreatedAtDisplay);
        FeedImportDecisionViewModel.From(decision).ItemDisplay.Should().BeNull();
    }

    [Fact]
    public void From_Should_FlagChosenMirrorAndLinkImportPage_WhenDecisionIsDownloaded()
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 9, "Blacksad - Tome 3", "https://planete-bd.org/9", null).Value!;
        decision.RecordLinks(
            [new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", null,
                [new DownloadMirror("https://1fichier.com/?a", "1fichier.com"), new DownloadMirror("https://rapidgator.net/file/b", "rapidgator.net")])],
            ParsedComicTitle.Empty, "2 miroirs", FeedImportDecidedBy.Auto);
        decision.StartDownload();
        decision.MarkDownloaded("https://rapidgator.net/file/b", Guid.CreateVersion7(), "À trier");
        var libraryId = Guid.CreateVersion7();

        var viewModel = FeedImportDecisionViewModel.From(decision, importLibraryId: libraryId);

        viewModel.ImportPageUrl.Should().Be($"/import?libraryId={libraryId}");
        viewModel.StatusCssClass.Should().Be("feed-status-done");
        viewModel.Candidates[0].Mirrors.Select(m => m.IsChosen).Should().Equal(false, true);
    }

    [Fact]
    public void From_Should_ListManualMirrorsAfterTheOthers_WithoutHostStateNorHostDisplay()
    {
        var decision = WithLinks(s_threeHosts with
        {
            Mirrors = [s_threeHosts.Mirrors[0]],
            ManualMirrors = [new DownloadMirror("https://fileq.net/abc.html", "fileq.net")]
        });

        var viewModel = FeedImportDecisionViewModel.From(decision, hostState: _ => true);

        viewModel.Candidates[0].Mirrors.Select(m => (m.Host, m.IsManual, m.IsHostUp, m.CssClass)).Should().Equal(
            ("1fichier.com", false, true, "feed-mirror"),
            ("fileq.net", true, (bool?)null, "feed-mirror is-manual"));
        viewModel.Candidates[0].Mirrors[1].Tooltip.Should().Contain("by hand");
        viewModel.HostDisplay.Should().Be("1fichier.com");
    }

    [Theory]
    [InlineData(false, "feed-mirror", null)]
    [InlineData(true, "feed-mirror is-chosen", "Mirror used for the download")]
    public void Mirror_Should_ShowWhetherItWasUsed(bool isChosen, string cssClass, string? tooltip)
    {
        var mirror = new FeedImportMirrorViewModel("https://1fichier.com/?a", "1fichier.com", isChosen);

        (mirror.CssClass, mirror.Tooltip).Should().Be((cssClass, tooltip));
    }

    [Fact]
    public void From_Should_ExposeAvailableManualActionsAndParsedValues()
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 10, "Blacksad - Tome 3", "https://planete-bd.org/10", null).Value!;
        decision.MarkDuplicate(
            [new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", null, [new DownloadMirror("https://1fichier.com/?a", "1fichier.com")])],
            new ParsedComicTitle("Blacksad", "Âme rouge", 3), Guid.CreateVersion7(), "Doublon", FeedImportDecidedBy.Auto);

        var actions = FeedImportDecisionViewModel.From(decision).ManualActions;

        actions.Should().Be(new FeedImportDecisionActions(
            CanForceDownload: true, CanRetry: false, CanCorrect: true, CanIgnore: true, "Blacksad", "Âme rouge", 3));
        actions.Any.Should().BeTrue();
    }

    [Theory]
    [InlineData(512L, "512 B")]
    [InlineData(2_048L, "2 KB")]
    [InlineData(3_145_728L, "3.0 MB")]
    [InlineData(2_147_483_648L, "2.0 GB")]
    public void From_Should_DisplayCandidateSizeInEnglishUnits(long sizeBytes, string expected)
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 11, "Blacksad - Tome 3", "https://planete-bd.org/11", null).Value!;
        decision.RecordLinks(
            [new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", sizeBytes, [new DownloadMirror("https://1fichier.com/?a", "1fichier.com")])],
            ParsedComicTitle.Empty, "1 link", FeedImportDecidedBy.Auto);

        var viewModel = FeedImportDecisionViewModel.From(decision);

        viewModel.Candidates[0].SizeDisplay.Should().Be(expected);
    }
}
