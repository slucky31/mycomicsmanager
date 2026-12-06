using Domain.Primitives;

namespace Application.FeedImports;

#pragma warning disable CA1054 // URL comes from the decision links (JSON)
public interface IDebridLinkClient
{
    // Domains Debrid-Link can unlock (GET /downloader/domains).
    Task<Result<IReadOnlyList<string>>> GetSupportedDomainsAsync(CancellationToken cancellationToken = default);

    // Hosts with their state on the Debrid-Link status page (GET /downloader/hosts, cached for a few minutes).
    Task<Result<IReadOnlyList<DebridLinkHost>>> GetHostsAsync(CancellationToken cancellationToken = default);

    // Same, read now whatever the cache holds; the cache keeps the new states.
    Task<Result<IReadOnlyList<DebridLinkHost>>> RefreshHostsAsync(CancellationToken cancellationToken = default);

    // Daily quotas of the account, per host, and the time left until they are reset (GET /downloader/limits/all).
    Task<Result<DebridLinkLimits>> GetLimitsAsync(CancellationToken cancellationToken = default);

    // Validates the API key and the API availability (GET /account/infos).
    Task<Result> CheckAccountAsync(CancellationToken cancellationToken = default);

    // Unlocks a hoster link (POST /downloader/add) and returns the direct download link.
    Task<Result<DebridLinkFile>> UnlockAsync(string url, CancellationToken cancellationToken = default);
}
#pragma warning restore CA1054
