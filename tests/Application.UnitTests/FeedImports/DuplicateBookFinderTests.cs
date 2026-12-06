using Application.Books;
using Application.FeedImports.Analysis;
using Domain.FeedImports;

namespace Application.UnitTests.FeedImports;

public class DuplicateBookFinderTests
{
    private static readonly BookIdentityDto s_blacksad3 = new(Guid.CreateVersion7(), "Blacksad", "Âme rouge", 3, "9782205055819", "BD");
    private static readonly BookIdentityDto s_spirou12 = new(Guid.CreateVersion7(), "Spirou et Fantasio", "Le Nid des Marsupilamis", 12, null, "BD numériques");
    private static readonly BookIdentityDto[] s_books = [s_blacksad3, s_spirou12];

    [Fact]
    public void Find_Should_ReturnCertain_WhenIsbnMatches()
    {
        var match = DuplicateBookFinder.Find(new ParsedComicTitle("Autre", null, 9, "978-2-205-05581-9"), s_books);

        match.Kind.Should().Be(DuplicateMatchKind.Certain);
        match.Book.Should().Be(s_blacksad3);
    }

    [Fact]
    public void Find_Should_ReturnCertain_WhenSameNormalizedSerieAndVolume()
    {
        var match = DuplicateBookFinder.Find(new ParsedComicTitle("BLACKSAD", null, 3), s_books);

        match.Kind.Should().Be(DuplicateMatchKind.Certain);
        match.Book.Should().Be(s_blacksad3);
    }

    [Fact]
    public void Find_Should_ReturnProbable_WhenSerieIsCloseAndVolumeIsTheSame()
    {
        var match = DuplicateBookFinder.Find(new ParsedComicTitle("Spirou et Fantazio", null, 12), s_books);

        match.Kind.Should().Be(DuplicateMatchKind.Probable);
        match.Book.Should().Be(s_spirou12);
    }

    [Fact]
    public void Find_Should_ReturnProbable_WhenSerieIsTheSameButVolumeIsUnknown()
    {
        var match = DuplicateBookFinder.Find(new ParsedComicTitle("Blacksad", "Intégrale", null), s_books);

        match.Kind.Should().Be(DuplicateMatchKind.Probable);
        match.Book.Should().Be(s_blacksad3);
    }

    [Fact]
    public void Find_Should_LookForTheSerie_WhenNoBookHasTheIsbn()
    {
        var match = DuplicateBookFinder.Find(new ParsedComicTitle("Blacksad", null, 3, "9782800112343"), s_books);

        match.Kind.Should().Be(DuplicateMatchKind.Certain);
        match.Book.Should().Be(s_blacksad3);
    }

    [Fact]
    public void Find_Should_IgnoreTheIsbn_WhenItIsNeitherAnIsbn10NorAnIsbn13()
    {
        BookIdentityDto[] books = [new(Guid.CreateVersion7(), "Blacksad", "Âme rouge", 3, "12345", "BD")];

        DuplicateBookFinder.Find(new ParsedComicTitle("Largo Winch", null, 9, "12345"), books).Should().Be(DuplicateMatch.None);
    }

    [Fact]
    public void Find_Should_KeepTheFirstBook_WhenSeveralAreAsClose()
    {
        var blacksad4 = s_blacksad3 with { Id = Guid.CreateVersion7(), VolumeNumber = 4 };

        var match = DuplicateBookFinder.Find(new ParsedComicTitle("Blacksad", "Intégrale", null), [s_blacksad3, blacksad4]);

        match.Book.Should().Be(s_blacksad3);
    }

    [Fact]
    public void Find_Should_ReturnProbable_WhenTheSimilarityIsExactlyTheThreshold()
    {
        // 3 letters out of 20 differ: 1 - 3/20 = 0.85.
        BookIdentityDto[] books = [new(Guid.CreateVersion7(), "Abcdefghijklmnopqrst", "T", 2, null, "BD")];

        var match = DuplicateBookFinder.Find(new ParsedComicTitle("Abcdefghijklmnopqxyz", null, 2), books);

        match.Kind.Should().Be(DuplicateMatchKind.Probable);
    }

    [Fact]
    public void Find_Should_Throw_WhenAnArgumentIsNull()
    {
        var withoutTitle = () => DuplicateBookFinder.Find(null!, s_books);
        var withoutBooks = () => DuplicateBookFinder.Find(new ParsedComicTitle("Blacksad", null, 3), null!);

        withoutTitle.Should().Throw<ArgumentNullException>().WithParameterName("parsed");
        withoutBooks.Should().Throw<ArgumentNullException>().WithParameterName("books");
    }

    [Theory]
    [InlineData("Blacksad", 4)]
    [InlineData("Largo Winch", 3)]
    [InlineData(null, 3)]
    public void Find_Should_ReturnNone_WhenNoBookMatches(string? serie, int volume)
    {
        DuplicateBookFinder.Find(new ParsedComicTitle(serie, null, volume), s_books).Should().Be(DuplicateMatch.None);
    }
}
