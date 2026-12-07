namespace Application.FeedImports;

// Hangfire queue of the free downloads (one worker), apart from the Debrid-Link downloads.
public interface IFreeDownloadQueue
{
    void Enqueue(Guid decisionId);
}
