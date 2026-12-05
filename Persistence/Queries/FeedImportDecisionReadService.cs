using Application.FeedImports.List;
using Application.Interfaces;
using Domain.FeedImports;
using Microsoft.EntityFrameworkCore;
using Persistence.Queries.Helpers;

namespace Persistence.Queries;

public class FeedImportDecisionReadService(ApplicationDbContext context) : IFeedImportDecisionReadService
{
    public async Task<IPagedList<FeedImportDecision>> GetPagedAsync(
        Guid userId,
        FeedImportDecisionStatus? status,
        IReadOnlyList<string>? hosts,
        string? searchTerm,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var query = context.FeedImportDecisions
            .AsNoTracking()
            .Include(d => d.Events.OrderBy(e => e.OccurredAt).ThenBy(e => e.Id))
            .AsSplitQuery()
            .Where(d => d.UserId == userId);

        query = OnHosts(query, hosts);
        if (status.HasValue)
        {
            query = query.Where(d => d.Status == status.Value);
        }

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            var pattern = $"%{LikePatternHelper.EscapeLikeSpecialChars(searchTerm)}%";
            query = query.Where(d =>
                EF.Functions.ILike(d.EntryTitle, pattern, @"\") ||
                EF.Functions.ILike(d.Reason, pattern, @"\") ||
                (d.ParsedSerie != null && EF.Functions.ILike(d.ParsedSerie, pattern, @"\")));
        }

        // Newest articles first, the books of an article together and in order.
        query = query
            .OrderByDescending(d => d.CreatedAt)
            .ThenByDescending(d => d.MinifluxEntryId)
            .ThenBy(d => d.ItemIndex)
            .ThenBy(d => d.Id);

        return await new PagedList<FeedImportDecision>(query).ExecuteQueryAsync(page, pageSize, cancellationToken);
    }

    public async Task<IReadOnlySet<long>> GetMultiBookEntryIdsAsync(
        Guid userId,
        IReadOnlyCollection<long> minifluxEntryIds,
        CancellationToken cancellationToken = default)
    {
        if (minifluxEntryIds.Count == 0)
        {
            return new HashSet<long>();
        }

        var ids = await context.FeedImportDecisions
            .AsNoTracking()
            .Where(d => d.UserId == userId && d.ItemIndex > 0 && minifluxEntryIds.Contains(d.MinifluxEntryId))
            .Select(d => d.MinifluxEntryId)
            .Distinct()
            .ToListAsync(cancellationToken);
        return ids.ToHashSet();
    }

    public async Task<int> CountByStatusAsync(Guid userId, FeedImportDecisionStatus status, CancellationToken cancellationToken = default)
        => await context.FeedImportDecisions
            .AsNoTracking()
            .CountAsync(d => d.UserId == userId && d.Status == status, cancellationToken);

    public async Task<int> CountDownloadedAfterAutoRetryAsync(Guid userId, DateTime since, CancellationToken cancellationToken = default)
        => await context.AutoRetryDownloads
            .AsNoTracking()
            .CountAsync(d => d.UserId == userId && d.DownloadedAt >= since, cancellationToken);

    public async Task<IReadOnlyDictionary<FeedImportDecisionStatus, int>> CountPerStatusAsync(Guid userId, IReadOnlyList<string>? hosts, CancellationToken cancellationToken = default)
        => await OnHosts(context.FeedImportDecisions.AsNoTracking().Where(d => d.UserId == userId), hosts)
            .GroupBy(d => d.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Status, g => g.Count, cancellationToken);

    public async Task<FeedImportHostCounts> CountPerHostAsync(
        Guid userId,
        FeedImportDecisionStatus? status,
        Func<string, string>? groupOf = null,
        CancellationToken cancellationToken = default)
    {
        var decisions = context.FeedImportDecisions.AsNoTracking().Where(d => d.UserId == userId);
        if (status.HasValue)
        {
            decisions = decisions.Where(d => d.Status == status.Value);
        }

        // Grouped in memory: a decision counts once under each key, even with several hosts of the same group.
        var hostsOfDecisions = await decisions
            .Where(d => d.Hosts.Count > 0)
            .Select(d => d.Hosts)
            .ToListAsync(cancellationToken);
        var keyOf = groupOf ?? (h => h);
        var hosts = hostsOfDecisions
            .SelectMany(h => h.Select(keyOf).Distinct(StringComparer.Ordinal))
            .GroupBy(k => k, StringComparer.Ordinal)
            .Select(g => new FeedImportHostCount(g.Key, g.Count()));
        var noHost = await decisions.CountAsync(d => d.Hosts.Count == 0, cancellationToken);
        var all = await decisions.CountAsync(cancellationToken);

        return new FeedImportHostCounts(all, [.. hosts.OrderByDescending(h => h.Count).ThenBy(h => h.Host, StringComparer.Ordinal)], noHost);
    }

    // A link on any of the hosts, or the decisions without link ([FeedImportConstants.NoHost]); all of them without hosts.
    private static IQueryable<FeedImportDecision> OnHosts(IQueryable<FeedImportDecision> query, IReadOnlyList<string>? hosts) => hosts switch
    {
        null or [] => query,
        [FeedImportConstants.NoHost] => query.Where(d => d.Hosts.Count == 0),
        _ => query.Where(d => d.Hosts.Any(h => hosts.Contains(h))),
    };
}
