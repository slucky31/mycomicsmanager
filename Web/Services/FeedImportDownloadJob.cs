using Application.Abstractions.Messaging;
using Application.FeedImports.Download;
using Hangfire;

namespace Web.Services;

// One Hangfire job per decision: a failure only affects its own book. The downloads have their own queues and
// Hangfire servers (one worker each), so a long or stuck download never blocks the sync or the imports, and a free
// download (countdown, pause between two downloads, slow) never holds up the Debrid-Link ones.
public class FeedImportDownloadJob(ICommandHandler<DownloadFeedImportDecisionCommand> handler, ILogger<FeedImportDownloadJob> logger)
{
    public const string Queue = "feed_download";
    public const string FreeQueue = "feed_download_free";

    [Queue(Queue)]
    [AutomaticRetry(Attempts = 0)]
    [JobDisplayName("Feed import download {0}")]
    public Task DownloadAsync(Guid decisionId, CancellationToken cancellationToken = default) =>
        HandleAsync(new DownloadFeedImportDecisionCommand(decisionId), cancellationToken);

    [Queue(FreeQueue)]
    [AutomaticRetry(Attempts = 0)]
    [JobDisplayName("Feed import free download {0}")]
    public Task FreeDownloadAsync(Guid decisionId, CancellationToken cancellationToken = default) =>
        HandleAsync(new DownloadFeedImportDecisionCommand(decisionId, FreeDownload: true), cancellationToken);

    private async Task HandleAsync(DownloadFeedImportDecisionCommand command, CancellationToken cancellationToken)
    {
        var decisionId = command.DecisionId;
        var result = await handler.Handle(command, cancellationToken);
        if (result.IsFailure)
        {
            logger.LogError("Feed import download of decision {DecisionId} failed: [{Code}] {Description}",
                decisionId, result.Error!.Code, result.Error.Description);
        }
    }
}
