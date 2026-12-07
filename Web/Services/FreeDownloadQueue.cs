using Application.FeedImports;
using Hangfire;

namespace Web.Services;

internal sealed class FreeDownloadQueue(IBackgroundJobClient backgroundJobClient) : IFreeDownloadQueue
{
    public void Enqueue(Guid decisionId) =>
        backgroundJobClient.Enqueue<FeedImportDownloadJob>(job => job.FreeDownloadAsync(decisionId, CancellationToken.None));
}
