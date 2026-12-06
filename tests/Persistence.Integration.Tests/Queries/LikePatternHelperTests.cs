using Persistence.Queries.Helpers;

namespace Persistence.Tests.Queries;

public class LikePatternHelperTests
{
    [Theory]
    [InlineData("Spirou_et_Fantasio", @"Spirou\_et\_Fantasio")]
    [InlineData("100%", @"100\%")]
    [InlineData(@"a\b", @"a\\b")]
    [InlineData("Blacksad", "Blacksad")]
    public void EscapeLikeSpecialChars_Should_EscapeTheWildcardsAndTheEscapeCharacter(string value, string expected)
    {
        LikePatternHelper.EscapeLikeSpecialChars(value).Should().Be(expected);
    }
}
