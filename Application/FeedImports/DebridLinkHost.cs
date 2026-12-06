using Domain.Extensions;

namespace Application.FeedImports;

// A host as listed by Debrid-Link (GET /downloader/hosts): the state shown on its status page.
public sealed record DebridLinkHost(string Name, bool IsUp, IReadOnlyList<string> Domains);

// The state of the hosts on Debrid-Link; empty when it could not be read, so nothing is reported down.
public sealed class DebridLinkHostStatuses(IReadOnlyList<DebridLinkHost> hosts)
{
    public static DebridLinkHostStatuses Unknown { get; } = new([]);

    // null: Debrid-Link does not list this host, or its state could not be read.
    public bool? IsUp(string host) => Find(host)?.IsUp;

    // The Debrid-Link name of the host of this domain (katfile for katfile.cloud), as its quotas are listed.
    public string? NameOf(string host) => Find(host)?.Name;

    public bool IsKnownUp(string host) => IsUp(host) == true;

    public bool IsKnownDown(string host) => IsUp(host) == false;

    // The allowed hosts and every other domain of their Debrid-Link host: katfile.biz stands for katfile.com,
    // katfile.cloud... as hosts move from one domain to another. Only the allowed hosts when the states are unknown.
    public IReadOnlyList<string> WithSameHostDomains(IReadOnlyList<string> allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        return allowedHosts
            .Concat(hosts.Where(h => allowedHosts.Any(allowed => allowed.IsSameOrSubdomainOf(h.Domains))).SelectMany(h => h.Domains))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private DebridLinkHost? Find(string host) => hosts.FirstOrDefault(h => host.IsSameOrSubdomainOf(h.Domains));
}

public static class DebridLinkClientExtensions
{
    public static async Task<DebridLinkHostStatuses> GetHostStatusesAsync(this IDebridLinkClient client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        var hosts = await client.GetHostsAsync(cancellationToken);
        return hosts.IsSuccess ? new DebridLinkHostStatuses(hosts.Value!) : DebridLinkHostStatuses.Unknown;
    }
}
