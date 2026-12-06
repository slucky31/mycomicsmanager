using Application.Interfaces;
using Domain.FeedImports;

namespace Application.FeedImports.Retry;

// The failed decisions waiting for a host or the quota that can be retried now, with the host states and the latest
// quota reset used to decide.
internal static class WaitingFeedImportDecisions
{
    public static async Task<(IReadOnlyList<FeedImportDecision> Due, Func<string, bool> IsHostUp, DateTime? LastQuotaResetUtc)> GetDueAsync(
        IFeedImportDecisionRepository decisionRepository,
        IDebridLinkClient debridLinkClient,
        TimeProvider timeProvider,
        Guid userId,
        FeedImportDecidedBy decidedBy,
        CancellationToken cancellationToken)
    {
        var failed = await decisionRepository.GetByStatusAsync(userId, FeedImportDecisionStatus.Failed, cancellationToken);
        var waiting = failed.Where(d => d.RetryKind != FeedImportRetryKind.None).ToList();
        if (waiting.Count == 0)
        {
            return ([], _ => false, null);
        }

        // Read only when needed: the Debrid-Link status page is called once per run.
        var statuses = waiting.Exists(d => d.RetryKind == FeedImportRetryKind.HostDown)
            ? await debridLinkClient.GetHostStatusesAsync(cancellationToken)
            : DebridLinkHostStatuses.Unknown;
        Func<string, bool> isHostUp = statuses.IsKnownUp;
        var utcNow = timeProvider.GetUtcNow().UtcDateTime;

        // Same for the quotas: unavailable, a quota failure waits FeedImportConstants.QuotaRetryDelay instead.
        var limits = waiting.Exists(d => d.RetryKind == FeedImportRetryKind.Quota)
            ? await debridLinkClient.GetLimitsAsync(cancellationToken)
            : null;
        var lastQuotaResetUtc = limits is { IsSuccess: true } ? limits.Value!.LastResetUtc(utcNow) : null;

        var due = waiting
            .Where(d => decidedBy == FeedImportDecidedBy.Auto
                ? d.CanRetryAutomatically(isHostUp, utcNow, lastQuotaResetUtc)
                : d.IsRetryDue(isHostUp, utcNow, lastQuotaResetUtc))
            .ToList();
        return (due, isHostUp, lastQuotaResetUtc);
    }
}
