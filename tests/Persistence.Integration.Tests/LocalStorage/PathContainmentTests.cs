using Persistence.LocalStorage;

namespace Persistence.Tests.LocalStorage;

public sealed class PathContainmentTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("path-containment-tests-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, true);
        }
    }

    [Fact]
    public void GoesThroughLink_Should_BeFalse_WhenOnlyTheRootIsALink()
    {
        // The import root itself may be a link (a mounted volume): only the folders below it are checked.
        var target = Directory.CreateDirectory(Path.Combine(_temp, "volume")).FullName;
        var root = Path.Combine(_temp, "import");
        Directory.CreateSymbolicLink(root, target);

        PathContainment.GoesThroughLink(root, Path.Combine(root, "LIB_1", "comic.cbz")).Should().BeFalse();
    }
}
