using Application.Abstractions.Messaging;
using Application.Interfaces;
using Domain.FeedImports;
using Domain.Primitives;

namespace Application.FeedImports.List;

public sealed class GetPagedFeedImportDecisionsQueryHandler(IFeedImportDecisionReadService readService)
    : IQueryHandler<GetPagedFeedImportDecisionsQuery, FeedImportDecisionPage>
{
    public const int MaxPageSize = 100;

    public async Task<Result<FeedImportDecisionPage>> Handle(GetPagedFeedImportDecisionsQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (query.UserId == Guid.Empty ||
            query.Page < 1 ||
            query.PageSize < 1 ||
            query.PageSize > MaxPageSize ||
            (query.Status.HasValue && !Enum.IsDefined(query.Status.Value)) ||
            (query.Hosts is { } hosts && hosts.Any(h => h is null || h.Length > FeedImportConstants.MaxHostLength)))
        {
            return FeedImportError.BadRequest;
        }

        var decisions = await readService.GetPagedAsync(
            query.UserId, query.Status, FeedImportHostFilter.Normalize(query.Hosts), query.SearchTerm?.Trim(), query.Page, query.PageSize, cancellationToken);

        var entryIds = (decisions.Items ?? []).Select(d => d.MinifluxEntryId).Distinct().ToList();
        var multiBookEntryIds = await readService.GetMultiBookEntryIdsAsync(query.UserId, entryIds, cancellationToken);

        return new FeedImportDecisionPage(decisions, multiBookEntryIds);
    }
}
