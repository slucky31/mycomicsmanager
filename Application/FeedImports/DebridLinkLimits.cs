namespace Application.FeedImports;

// The daily quota of the Debrid-Link account for one host (GET /downloader/limits/all): files and bytes used out of
// the allowed ones. A limit of 0 or less is read as no limit.
public sealed record DebridLinkHostLimit(string Name, long FilesUsed, long FilesAllowed, long BytesUsed, long BytesAllowed)
{
    public bool IsReached => (FilesAllowed > 0 && FilesUsed >= FilesAllowed) || (BytesAllowed > 0 && BytesUsed >= BytesAllowed);
}

// The daily quotas of the Debrid-Link account. Debrid-Link resets them every day (at midnight, Paris time); NextReset
// is the time left until the next reset, null when it was not given.
public sealed record DebridLinkLimits(bool IsAccountQuotaReached, TimeSpan? NextReset, IReadOnlyList<DebridLinkHostLimit> Hosts)
{
    // null: Debrid-Link lists no quota of its own for this host (name as on the status page, GET /downloader/hosts).
    public DebridLinkHostLimit? Find(string name) =>
        Hosts.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));

    // The latest reset before utcNow, null when the next one is unknown.
    public DateTime? LastResetUtc(DateTime utcNow) => NextReset is { } next ? utcNow + next - TimeSpan.FromDays(1) : null;
}
