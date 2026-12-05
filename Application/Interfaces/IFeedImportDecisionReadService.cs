using Application.FeedImports.List;
using Domain.FeedImports;

namespace Application.Interfaces;

public interface IFeedImportDecisionReadService
{
    Task<IPagedList<FeedImportDecision>> GetPagedAsync(
        Guid userId,
        FeedImportDecisionStatus? status,
        IReadOnlyList<string>? hosts,
        string? searchTerm,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default);

    // Entries split into several books (at least one sibling decision exists).
    Task<IReadOnlySet<long>> GetMultiBookEntryIdsAsync(
        Guid userId,
        IReadOnlyCollection<long> minifluxEntryIds,
        CancellationToken cancellationToken = default);

    Task<int> CountByStatusAsync(Guid userId, FeedImportDecisionStatus status, CancellationToken cancellationToken = default);

    // Feeds downloaded since the date after at least one automatic retry (#1318), even when their decision
    // was deleted from the Feeds page since.
    Task<int> CountDownloadedAfterAutoRetryAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default);

    // The number of decisions of the user in each status, on any of the hosts when given; a status without decision is left out.
    Task<IReadOnlyDictionary<FeedImportDecisionStatus, int>> CountPerStatusAsync(Guid userId, IReadOnlyList<string>? hosts, CancellationToken cancellationToken = default);

    // The number of decisions of the user on each host, in a status when one is given. groupOf: the key a host is
    // counted under (the Debrid-Link host of a domain, so katfile.com and katfile.biz count once), the host itself when null.
    Task<FeedImportHostCounts> CountPerHostAsync(
        Guid userId,
        FeedImportDecisionStatus? status,
        Func<string, string>? groupOf = null,
        CancellationToken cancellationToken = default);
}
