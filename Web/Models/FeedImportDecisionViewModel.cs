using System.Globalization;
using Domain.FeedImports;
using Domain.Primitives;

namespace Web.Models;

public sealed record FeedImportDecisionEventViewModel(
    DateTime OccurredAt,
    string OccurredAtDisplay,
    string StatusDisplay,
    string DecidedByDisplay,
    string Description);

#pragma warning disable CA1054, CA1056 // URL displayed as a link, validated by the domain
// IsHostUp: state of the host on Debrid-Link, null when unknown.
// IsManual: a host MCM does not download from (outside FeedImport:AllowedDownloadHosts), for the user to fetch by hand.
public sealed record FeedImportMirrorViewModel(string Url, string Host, bool IsChosen = false, bool? IsHostUp = null, bool IsManual = false)
{
    public string CssClass
    {
        get
        {
            if (IsManual)
            {
                return "feed-mirror is-manual";
            }

            return IsChosen ? "feed-mirror is-chosen" : "feed-mirror";
        }
    }

    public string? Tooltip
    {
        get
        {
            if (IsManual)
            {
                return "MCM does not download from this host: download the file by hand";
            }

            return IsChosen ? "Mirror used for the download" : null;
        }
    }
}

public sealed record FeedImportCandidateViewModel(int Index, string Label, string? FileName, string? SizeDisplay, IReadOnlyList<FeedImportMirrorViewModel> Mirrors)
{
    public string DisplayName => FileName ?? Label;
}

// Manual actions available on a decision (computed by the domain), with the values to prefill the correction form.
public sealed record FeedImportDecisionActions(
    bool CanForceDownload,
    bool CanRetry,
    bool CanCorrect,
    bool CanIgnore,
    string? Serie,
    string? Title,
    int? Volume)
{
    public static FeedImportDecisionActions None { get; } = new(false, false, false, false, null, null, null);

    public bool Any => CanForceDownload || CanRetry || CanCorrect || CanIgnore;
}

public sealed record FeedImportDecisionViewModel(
    Guid Id,
    string EntryTitle,
    string EntryUrl,
    DateTime? PublishedAt,
    DateTime CreatedAt,
    FeedImportDecisionStatus Status,
    string StatusDisplay,
    string StatusCssClass,
    string Reason,
    string DecidedByDisplay,
    string? ParsedDisplay,
    string? ErrorDisplay,
    IReadOnlyList<FeedImportDecisionEventViewModel> Events,
    string? ItemDisplay,
    FeedImportArbitrationKind ArbitrationKind,
    Guid? MatchedBookId,
    IReadOnlyList<FeedImportCandidateViewModel> Candidates,
    string? ImportPageUrl = null,
    FeedImportDecisionActions? Actions = null,
    bool CanDelete = false,
    // "1fichier.com +2": the host used (else the first one) and how many others the links offer.
    string? HostDisplay = null)
#pragma warning restore CA1054, CA1056
{
    public const string WaitingForHostDisplay = "Waiting for host";

    public string CreatedAtDisplay => FormatDate(CreatedAt);

    public FeedImportDecisionActions ManualActions => Actions ?? FeedImportDecisionActions.None;

    // "Book 2 of the article · Catwoman Selina Kyle · T2"
    public string? SubtitleDisplay => BookText.Join(ItemDisplay, ParsedDisplay);

    // The line under the status: what went wrong, else why the decision was taken.
    public string SummaryDisplay => ErrorDisplay ?? Reason;

    public string PublishedAtDisplay => PublishedAt.HasValue ? FormatDate(PublishedAt.Value) : "-";

    public bool CanChooseCandidate =>
        Status == FeedImportDecisionStatus.AwaitingArbitration && ArbitrationKind == FeedImportArbitrationKind.AmbiguousLinks;

    public bool CanResolveDuplicate =>
        Status == FeedImportDecisionStatus.AwaitingArbitration && ArbitrationKind == FeedImportArbitrationKind.ProbableDuplicate;

    // Imported is never set: once downloaded, the import is followed on the Import page.
    public static IReadOnlyList<FeedImportDecisionStatus> FilterableStatuses { get; } =
        Enum.GetValues<FeedImportDecisionStatus>().Where(s => s != FeedImportDecisionStatus.Imported).ToList();

    // isPartOfMultiBookArticle: the article was split into several books, so the first one is labelled too.
    // importLibraryId: library the downloads are deposited in, preselected on the Import page.
    // hostState: state of a host on Debrid-Link (null when unknown), shown on the mirrors.
    public static FeedImportDecisionViewModel From(
        FeedImportDecision decision,
        bool isPartOfMultiBookArticle = false,
        Guid? importLibraryId = null,
        TimeProvider? timeProvider = null,
        Func<string, bool?>? hostState = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var utcNow = Clock.UtcNow(timeProvider);

        return new(
            Id: decision.Id,
            EntryTitle: decision.EntryTitle,
            EntryUrl: decision.EntryUrl,
            PublishedAt: decision.PublishedAt,
            CreatedAt: decision.CreatedAt,
            Status: decision.Status,
            StatusDisplay: decision.RetryKind == FeedImportRetryKind.HostDown ? WaitingForHostDisplay : GetStatusDisplay(decision.Status),
            StatusCssClass: decision.RetryKind == FeedImportRetryKind.HostDown ? "feed-status-decide" : GetStatusCssClass(decision.Status),
            Reason: decision.Reason,
            DecidedByDisplay: GetDecidedByDisplay(decision.DecidedBy),
            ParsedDisplay: GetParsedDisplay(decision.ParsedSerie, decision.ParsedTitle, decision.ParsedVolume),
            ErrorDisplay: DescribeError(decision),
            Events: decision.Events
                .OrderBy(e => e.OccurredAt)
                .ThenBy(e => e.Id)
                .Select(e => new FeedImportDecisionEventViewModel(
                    e.OccurredAt, FormatDate(e.OccurredAt), GetStatusDisplay(e.Status), GetDecidedByDisplay(e.DecidedBy), e.Description))
                .ToList(),
            ItemDisplay: isPartOfMultiBookArticle || decision.ItemIndex > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Book {decision.ItemIndex + 1} of the article")
                : null,
            ArbitrationKind: decision.ArbitrationKind,
            MatchedBookId: decision.MatchedBookId,
            Candidates: decision.GetCandidates()
                .Select((c, i) => new FeedImportCandidateViewModel(
                    i,
                    c.Label,
                    c.FileName,
                    c.SizeBytes.HasValue ? FormatSize(c.SizeBytes.Value) : null,
                    [.. c.Mirrors.Select(m => new FeedImportMirrorViewModel(m.Url, m.Host, m.Url == decision.ChosenMirror, hostState?.Invoke(m.Host))),
                     .. c.ManualMirrors.Select(m => new FeedImportMirrorViewModel(m.Url, m.Host, IsManual: true))]))
                .ToList(),
            ImportPageUrl: GetImportPageUrl(decision.Status, importLibraryId),
            Actions: new FeedImportDecisionActions(
                decision.CanForceDownload,
                decision.CanRetry(utcNow),
                decision.CanCorrect,
                decision.CanIgnore,
                decision.ParsedSerie,
                decision.ParsedTitle,
                decision.ParsedVolume),
            CanDelete: decision.CanDelete(utcNow),
            HostDisplay: GetHostDisplay(decision));
    }

    private static string? GetHostDisplay(FeedImportDecision decision)
    {
        var hosts = decision.Hosts;
        if (hosts.Count == 0)
        {
            return null;
        }

        var chosen = decision.GetCandidates()
            .SelectMany(c => c.Mirrors)
            .FirstOrDefault(m => m.Url == decision.ChosenMirror)?.Host.Trim();
        var shown = hosts.FirstOrDefault(h => string.Equals(h, chosen, StringComparison.OrdinalIgnoreCase)) ?? hosts[0];
        return hosts.Count == 1 ? shown : string.Create(CultureInfo.InvariantCulture, $"{shown} +{hosts.Count - 1}");
    }

    private static string? GetImportPageUrl(FeedImportDecisionStatus status, Guid? importLibraryId)
    {
        if (status != FeedImportDecisionStatus.Downloaded)
        {
            return null;
        }

        return importLibraryId is { } libraryId
            ? $"/import?libraryId={libraryId}"
            : "/import";
    }

    // Fixed format: "03/10/2026 19:23" whatever the server culture (works in globalization-invariant mode).
    internal static string FormatDate(DateTime utc) =>
        utc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1_073_741_824 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_073_741_824.0:F1} GB"),
        >= 1_048_576 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_048_576.0:F1} MB"),
        >= 1_024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_024.0:F0} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
    };

    public static string GetStatusDisplay(FeedImportDecisionStatus status) => status switch
    {
        FeedImportDecisionStatus.Pending => "Pending",
        FeedImportDecisionStatus.LinksExtracted => "Links extracted",
        FeedImportDecisionStatus.AwaitingArbitration => "To decide",
        FeedImportDecisionStatus.SkippedDuplicate => "Duplicate",
        FeedImportDecisionStatus.Downloading => "Downloading...",
        FeedImportDecisionStatus.Downloaded => "Downloaded",
        FeedImportDecisionStatus.Imported => "Imported",
        FeedImportDecisionStatus.Ignored => "Ignored",
        FeedImportDecisionStatus.Failed => "Failed",
        _ => status.ToString()
    };

    private static string GetStatusCssClass(FeedImportDecisionStatus status) => status switch
    {
        FeedImportDecisionStatus.AwaitingArbitration => "feed-status-decide",
        FeedImportDecisionStatus.LinksExtracted or FeedImportDecisionStatus.Downloading => "feed-status-running",
        FeedImportDecisionStatus.Downloaded or FeedImportDecisionStatus.Imported => "feed-status-done",
        FeedImportDecisionStatus.Failed => "feed-status-failed",
        _ => "feed-status-neutral"
    };

    private static string GetDecidedByDisplay(FeedImportDecidedBy decidedBy) => decidedBy switch
    {
        FeedImportDecidedBy.User => "User",
        _ => "Automatic"
    };

    private static string? GetParsedDisplay(string? serie, string? title, int? volume)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(serie))
        {
            parts.Add(serie);
        }
        if (volume.HasValue)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"T{volume.Value}"));
        }
        if (!string.IsNullOrWhiteSpace(title))
        {
            parts.Add(title);
        }
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    // A failure the sync retries on its own says so (#1318).
    private static string? DescribeError(FeedImportDecision decision)
    {
        // "Host: Host down on Debrid-Link (ddl.to)." would repeat itself: the message says it all.
        var error = decision.ErrorStep == FeedImportConstants.HostDownStep
            ? GetErrorDisplay(null, decision.ErrorMessage)
            : GetErrorDisplay(decision.ErrorStep, decision.ErrorMessage);
        var kind = decision.RetryKind;
        if (error is null || kind == FeedImportRetryKind.None)
        {
            return error;
        }

        if (decision.AutoRetryCount >= FeedImportConstants.MaxAutoRetries)
        {
            return $"{error} Automatic retries used up: retry it by hand.";
        }

        var when = kind == FeedImportRetryKind.HostDown
            ? "once one of its hosts is back up on Debrid-Link"
            : "after the daily reset of the Debrid-Link quotas";
        return string.Create(CultureInfo.InvariantCulture,
            $"{error} Retried automatically {when} (attempt {decision.AutoRetryCount + 1} of {FeedImportConstants.MaxAutoRetries}).");
    }

    private static string? GetErrorDisplay(string? step, string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }
        return string.IsNullOrWhiteSpace(step) ? message : $"{step}: {message}";
    }
}
