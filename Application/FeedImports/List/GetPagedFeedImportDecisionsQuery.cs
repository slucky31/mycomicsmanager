using Application.Abstractions.Messaging;
using Domain.FeedImports;

namespace Application.FeedImports.List;

public record GetPagedFeedImportDecisionsQuery(
    Guid UserId,
    FeedImportDecisionStatus? Status,
    // The hosts of the links (a decision on any of them), [FeedImportConstants.NoHost] for the decisions without link,
    // null for all.
    IReadOnlyList<string>? Hosts,
    string? SearchTerm,
    int Page,
    int PageSize) : IQuery<FeedImportDecisionPage>;
