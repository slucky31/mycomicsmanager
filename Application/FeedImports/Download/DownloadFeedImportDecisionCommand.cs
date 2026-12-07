using Application.Abstractions.Messaging;

namespace Application.FeedImports.Download;

// FreeDownload: job of the free download queue, for a decision Debrid-Link refused (left Downloading).
public record DownloadFeedImportDecisionCommand(Guid DecisionId, bool FreeDownload = false) : ICommand;
