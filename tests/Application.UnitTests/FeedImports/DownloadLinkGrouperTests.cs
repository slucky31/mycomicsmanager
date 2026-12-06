using Application.FeedImports.Analysis;
using Domain.FeedImports;

namespace Application.UnitTests.FeedImports;

public class DownloadLinkGrouperTests
{
    private const string ArticleTitle = "Blacksad - Tome 3";

    private static ExtractedLink Link(string url, string host, string? fileName = null, long? size = null, string? groupKey = null) =>
        new(url, host, host, fileName, size, groupKey);

    [Fact]
    public void Group_Should_ReturnOneCandidateWithMirrors_WhenUnnamedLinksAreOnDistinctHosts()
    {
        var result = DownloadLinkGrouper.Group(
            [Link("https://1fichier.com/?a", "1fichier.com", size: 100), Link("https://rapidgator.net/file/b", "rapidgator.net")],
            ArticleTitle);

        result.IsAmbiguous.Should().BeFalse();
        var candidate = result.Candidates.Should().ContainSingle().Subject;
        candidate.Label.Should().Be(ArticleTitle);
        candidate.SizeBytes.Should().Be(100);
        candidate.Mirrors.Select(m => m.Host).Should().Equal("1fichier.com", "rapidgator.net");
    }

    [Fact]
    public void Group_Should_BeAmbiguous_WhenUnnamedLinksShareAHost()
    {
        var result = DownloadLinkGrouper.Group(
            [Link("https://1fichier.com/?a", "1fichier.com"), Link("https://1fichier.com/?b", "1fichier.com")],
            ArticleTitle);

        result.IsAmbiguous.Should().BeTrue();
        result.AmbiguityReason.Should().Contain("same host");
        result.Candidates.Select(c => c.Label).Should().Equal("Blacksad - Tome 3 (1fichier.com)", "Blacksad - Tome 3 (1fichier.com)");
    }

    [Fact]
    public void Group_Should_ReturnOneCandidatePerFile_WhenLinksAreNamed()
    {
        var result = DownloadLinkGrouper.Group(
            [
                Link("https://1fichier.com/?a", "1fichier.com", "Blacksad_T01.cbz"),
                Link("https://rapidgator.net/file/a/Blacksad_T01.cbz.html", "rapidgator.net", "Blacksad T01.cbz"),
                Link("https://1fichier.com/?b", "1fichier.com", "Blacksad_T02.cbz")
            ],
            "Blacksad - Tomes 1 à 2");

        result.IsAmbiguous.Should().BeFalse();
        result.Candidates.Should().HaveCount(2);
        result.Candidates[0].Label.Should().Be("Blacksad_T01");
        result.Candidates[0].Mirrors.Should().HaveCount(2);
        result.Candidates[1].FileName.Should().Be("Blacksad_T02.cbz");
    }

    [Fact]
    public void Group_Should_AttachUnnamedMirrors_WhenSingleNamedFileAndHostsAreDistinct()
    {
        var result = DownloadLinkGrouper.Group(
            [Link("https://rapidgator.net/file/a/Blacksad_T03.cbz.html", "rapidgator.net", "Blacksad_T03.cbz"), Link("https://1fichier.com/?a", "1fichier.com")],
            ArticleTitle);

        result.IsAmbiguous.Should().BeFalse();
        result.Candidates.Should().ContainSingle().Which.Mirrors.Should().HaveCount(2);
    }

    [Fact]
    public void Group_Should_BeAmbiguous_WhenNamedAndUnnamedLinksCannotBePaired()
    {
        var result = DownloadLinkGrouper.Group(
            [
                Link("https://1fichier.com/?a", "1fichier.com", "Blacksad_T01.cbz"),
                Link("https://1fichier.com/?b", "1fichier.com", "Blacksad_T02.cbz"),
                Link("https://rapidgator.net/file/c", "rapidgator.net")
            ],
            ArticleTitle);

        result.IsAmbiguous.Should().BeTrue();
        result.AmbiguityReason.Should().Be("Ambiguous grouping: named and unnamed links mixed.");
        result.Candidates.Should().HaveCount(3);
    }

    [Fact]
    public void Group_Should_UseGroupKeys_WhenSiteExtractorProvidesThem()
    {
        var result = DownloadLinkGrouper.Group(
            [
                Link("https://1fichier.com/?a", "1fichier.com", groupKey: "T1"),
                Link("https://1fichier.com/?b", "1fichier.com", groupKey: "T2"),
                Link("https://rapidgator.net/file/a", "rapidgator.net", groupKey: "T1")
            ],
            ArticleTitle);

        result.IsAmbiguous.Should().BeFalse();
        result.Candidates.Should().HaveCount(2);
        result.Candidates[0].Mirrors.Should().HaveCount(2);
    }

    [Fact]
    public void Group_Should_GroupByFileAndHost_WhenOnlySomeLinksHaveAGroupKey()
    {
        var result = DownloadLinkGrouper.Group(
            [Link("https://1fichier.com/?a", "1fichier.com", groupKey: "T1"), Link("https://rapidgator.net/file/b", "rapidgator.net")],
            ArticleTitle);

        result.Candidates.Should().ContainSingle().Which.Mirrors.Should().HaveCount(2);
    }

    [Fact]
    public void Group_Should_ReturnNoCandidate_WhenNoLink()
    {
        var result = DownloadLinkGrouper.Group([], ArticleTitle);

        result.Candidates.Should().BeEmpty();
        result.IsAmbiguous.Should().BeFalse();
    }

    [Fact]
    public void Group_Should_Throw_WhenTheLinksAreNull()
    {
        var act = () => DownloadLinkGrouper.Group(null!, ArticleTitle);

        act.Should().Throw<ArgumentNullException>().WithParameterName("links");
    }

    [Fact]
    public void AttachManualMirrors_Should_GiveEachCandidateTheOtherLinksOfItsFile()
    {
        var candidates = DownloadLinkGrouper.Group(
            [Link("https://1fichier.com/?a", "1fichier.com", "Blacksad_T01.cbz"), Link("https://1fichier.com/?b", "1fichier.com", "Blacksad_T02.cbz")],
            ArticleTitle).Candidates;

        var result = DownloadLinkGrouper.AttachManualMirrors(candidates,
        [
            Link("https://fileq.net/a.html", "fileq.net", "Blacksad.T01.cbz"),
            Link("https://fileq.net/a.html", "fileq.net", "Blacksad.T01.cbz"),
            Link("https://mega.nz/file/a", "mega.nz", "Blacksad T01.cbz"),
            Link("https://fileq.net/c.html", "fileq.net", "Blacksad.T03.cbz"),
        ]);

        result.Select(c => c.ManualMirrors.Select(m => m.Url)).Should().BeEquivalentTo(
            [["https://fileq.net/a.html", "https://mega.nz/file/a"], Array.Empty<string>()], o => o.WithStrictOrdering());
        result[0].Mirrors.Should().Equal(candidates[0].Mirrors);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    public void AttachManualMirrors_Should_GiveTheOtherLinksToAnUnnamedCandidate_OnlyWhenItIsAlone(int candidateCount, int expected)
    {
        var candidates = Enumerable.Range(0, candidateCount)
            .Select(i => new DownloadCandidate(ArticleTitle, null, null, [new DownloadMirror($"https://1fichier.com/?{i}", "1fichier.com")]))
            .ToList();

        var result = DownloadLinkGrouper.AttachManualMirrors(candidates, [Link("https://fileq.net/a.html", "fileq.net", "Blacksad.T03.cbz")]);

        result.Should().AllSatisfy(c => c.ManualMirrors.Should().HaveCount(expected));
    }

    [Fact]
    public void AttachManualMirrors_Should_ReturnTheCandidates_WhenThereIsNoOtherLink()
    {
        IReadOnlyList<DownloadCandidate> candidates = [new DownloadCandidate(ArticleTitle, null, null, [])];

        DownloadLinkGrouper.AttachManualMirrors(candidates, []).Should().BeSameAs(candidates);
    }
}
