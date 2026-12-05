namespace Application.FeedImports.List;

public static class FeedImportHostFilter
{
    // A blank filter is no filter.
    public static string? Normalize(string? host) =>
        string.IsNullOrWhiteSpace(host) ? null : host.Trim();

    // The hosts trimmed, blanks left out; no host left is no filter.
    public static IReadOnlyList<string>? Normalize(IReadOnlyList<string>? hosts)
    {
        var normalized = hosts?.Select(Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        return normalized is { Count: > 0 } ? normalized : null;
    }
}
