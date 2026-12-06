using Domain.Primitives;

namespace Application.FeedImports;

public interface IFreeDownloadClient
{
    // Follows the free download page of a FreeDownload:Hosts link (Free Download, countdown waited in full,
    // Create Download Link) and returns the direct link. Fails with FeedImportError.FreeDownloadCaptcha
    // when the host asks for a captcha: MCM never answers one, the file is downloaded by hand.
    // Waits first until FreeDownload:MinInterval has passed since the previous free download of the host.
    Task<Result<DebridLinkFile>> ResolveAsync(Uri pageUrl, CancellationToken cancellationToken = default);

    // The file of a resolved link was downloaded, or its download failed: the next free download of the host
    // waits FreeDownload:MinInterval from now.
    void NoteDownloadEnded(Uri pageUrl);
}
