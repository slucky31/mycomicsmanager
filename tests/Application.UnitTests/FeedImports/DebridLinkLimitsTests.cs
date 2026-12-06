using Application.FeedImports;

namespace Application.UnitTests.FeedImports;

public class DebridLinkLimitsTests
{
    [Theory]
    [InlineData(49, 50, 0, 0, false)]
    [InlineData(50, 50, 0, 0, true)]
    [InlineData(0, 0, 10, 10, true)]
    [InlineData(0, 0, 9, 10, false)]
    [InlineData(3, 0, 3, 0, false)]
    public void IsReached_Should_CompareTheFilesAndTheBytesUsedToTheAllowedOnes(
        long filesUsed, long filesAllowed, long bytesUsed, long bytesAllowed, bool expected)
    {
        new DebridLinkHostLimit("katfile", filesUsed, filesAllowed, bytesUsed, bytesAllowed).IsReached.Should().Be(expected);
    }

    [Fact]
    public void Find_Should_MatchTheHostName_IgnoringTheCase()
    {
        var katfile = new DebridLinkHostLimit("katfile", 0, 50, 0, 0);
        var limits = new DebridLinkLimits(false, null, [katfile]);

        limits.Find("Katfile").Should().BeSameAs(katfile);
        limits.Find("ddl").Should().BeNull();
    }

    [Fact]
    public void LastResetUtc_Should_BeADayBeforeTheNextReset_WhenItIsKnown()
    {
        var now = new DateTime(2026, 12, 6, 0, 10, 0, DateTimeKind.Utc);

        new DebridLinkLimits(false, TimeSpan.FromHours(22), []).LastResetUtc(now).Should().Be(now.AddHours(-2));
        new DebridLinkLimits(false, null, []).LastResetUtc(now).Should().BeNull();
    }
}
