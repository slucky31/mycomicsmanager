using Persistence.Services;

namespace Persistence.Tests.Services;

public class BoundedCopyTests
{
    // More than the 80 KB buffer: the bytes of several reads are added up.
    private const int SourceLength = 100_000;

    [Fact]
    public void TryCopy_Should_CopyEverything_WhenTheSourceFitsTheLimitExactly()
    {
        using var source = new MemoryStream(new byte[SourceLength]);
        using var destination = new MemoryStream();

        var complete = BoundedCopy.TryCopy(source, destination, SourceLength, out var copiedBytes);

        complete.Should().BeTrue();
        copiedBytes.Should().Be(SourceLength);
        destination.Length.Should().Be(SourceLength);
    }

    [Fact]
    public void TryCopy_Should_StopBeforeTheLimit_WhenTheSourceHasMore()
    {
        using var source = new MemoryStream(new byte[SourceLength]);
        using var destination = new MemoryStream();

        var complete = BoundedCopy.TryCopy(source, destination, SourceLength - 1, out var copiedBytes);

        complete.Should().BeFalse();
        copiedBytes.Should().BeLessThan(SourceLength);
        destination.Length.Should().Be(copiedBytes);
    }
}
