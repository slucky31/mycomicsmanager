namespace Domain.FeedImports;

// One book (one file) and the links that serve it: several mirrors are the same file on different hosts.
public sealed record DownloadCandidate(string Label, string? FileName, long? SizeBytes, IReadOnlyList<DownloadMirror> Mirrors)
{
    // The same file on hosts outside FeedImport:AllowedDownloadHosts: never downloaded, shown so the user can fetch
    // it by hand. Empty in the decisions saved before they were kept.
    public IReadOnlyList<DownloadMirror> ManualMirrors { get; init; } = [];
}
