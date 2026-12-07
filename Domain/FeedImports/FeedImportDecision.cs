using System.Globalization;
using System.Text.Json;
using Domain.Primitives;

namespace Domain.FeedImports;

#pragma warning disable CA1054, CA1056 // URL stored as string in database

public class FeedImportDecision : Entity<Guid>
{
    public const string CreatedReason = "Article saved from Miniflux.";

    public Guid UserId { get; private set; }

    public long MinifluxEntryId { get; private set; }

    // 0 for the decision created from the Miniflux entry; 1..n for the other books found in the same article.
    public int ItemIndex { get; private set; }

    public string EntryTitle { get; private set; } = string.Empty;

    public string EntryUrl { get; private set; } = string.Empty;

    public DateTime? PublishedAt { get; private set; }

    public string? ParsedSerie { get; private set; }

    public string? ParsedTitle { get; private set; }

    public int? ParsedVolume { get; private set; }

    public string? Links { get; private set; }

    // The hosts of the links (every mirror of every candidate; a host comes from Uri.Host, so in lower case), each once
    // and sorted: the Feeds page filters on them.
    public IReadOnlyList<string> Hosts { get; private set; } = [];

    public string? ChosenMirror { get; private set; }

    public Guid? MatchedBookId { get; private set; }

    public Guid? ImportJobId { get; private set; }

    public FeedImportDecisionStatus Status { get; private set; }

    public FeedImportArbitrationKind ArbitrationKind { get; private set; }

    public string Reason { get; private set; } = string.Empty;

    public FeedImportDecidedBy DecidedBy { get; private set; }

    public string? ErrorMessage { get; private set; }

    public string? ErrorStep { get; private set; }

    // Retries made by the sync since the last user action (FeedImportConstants.MaxAutoRetries).
    public int AutoRetryCount { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime UpdatedAt { get; private set; }

    private readonly List<FeedImportDecisionEvent> _events = [];
    public IReadOnlyList<FeedImportDecisionEvent> Events => _events.AsReadOnly();

    private static readonly JsonSerializerOptions s_linksJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly FeedImportDecisionStatus[] s_analyzableStatuses =
        [FeedImportDecisionStatus.Pending, FeedImportDecisionStatus.AwaitingArbitration];

    private static readonly FeedImportDecisionStatus[] s_finalStatuses =
        [FeedImportDecisionStatus.SkippedDuplicate, FeedImportDecisionStatus.Downloaded, FeedImportDecisionStatus.Imported, FeedImportDecisionStatus.Ignored, FeedImportDecisionStatus.Failed];

    protected FeedImportDecision() { }

    public static Result<FeedImportDecision> Create(
        Guid userId,
        long minifluxEntryId,
        string entryTitle,
        string entryUrl,
        DateTime? publishedAt,
        TimeProvider? timeProvider = null)
    {
        if (userId == Guid.Empty ||
            minifluxEntryId <= 0 ||
            string.IsNullOrWhiteSpace(entryUrl) ||
            entryUrl.Length > FeedImportConstants.MaxEntryUrlLength ||
            !Uri.TryCreate(entryUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return FeedImportError.BadRequest;
        }

        // The title is informational only: fall back to the URL and truncate rather than reject the entry.
        var title = string.IsNullOrWhiteSpace(entryTitle) ? entryUrl : entryTitle.Trim();
        if (title.Length > FeedImportConstants.MaxEntryTitleLength)
        {
            title = title[..FeedImportConstants.MaxEntryTitleLength];
        }

        var now = Clock.UtcNow(timeProvider);
        var decision = new FeedImportDecision
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            MinifluxEntryId = minifluxEntryId,
            EntryTitle = title,
            EntryUrl = entryUrl,
            PublishedAt = publishedAt,
            Status = FeedImportDecisionStatus.Pending,
            Reason = CreatedReason,
            DecidedBy = FeedImportDecidedBy.Auto,
            CreatedAt = now,
            UpdatedAt = now
        };

        decision._events.Add(FeedImportDecisionEvent.Create(
            decision.Id, now, previousStatus: null, FeedImportDecisionStatus.Pending, FeedImportDecidedBy.Auto, CreatedReason));

        return decision;
    }

    public IReadOnlyList<DownloadCandidate> GetCandidates()
    {
        if (string.IsNullOrWhiteSpace(Links))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<DownloadCandidate>>(Links, s_linksJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // Another book found in the same article gets its own decision (same entry, next ItemIndex).
    public Result<FeedImportDecision> CreateSibling(int itemIndex, TimeProvider? timeProvider = null)
    {
        if (itemIndex <= 0 || ItemIndex != 0)
        {
            return FeedImportError.BadRequest;
        }

        if (Status != FeedImportDecisionStatus.Pending)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        var now = Clock.UtcNow(timeProvider);
        var reason = $"Book {itemIndex + 1} found in the article.";
        var sibling = new FeedImportDecision
        {
            Id = Guid.CreateVersion7(),
            UserId = UserId,
            MinifluxEntryId = MinifluxEntryId,
            ItemIndex = itemIndex,
            EntryTitle = EntryTitle,
            EntryUrl = EntryUrl,
            PublishedAt = PublishedAt,
            Status = FeedImportDecisionStatus.Pending,
            Reason = reason,
            DecidedBy = FeedImportDecidedBy.Auto,
            // Same registration date as the article, so the books of an article stay together in the list.
            CreatedAt = CreatedAt,
            UpdatedAt = now
        };
        sibling._events.Add(FeedImportDecisionEvent.Create(
            sibling.Id, now, previousStatus: null, FeedImportDecisionStatus.Pending, FeedImportDecidedBy.Auto, reason));

        return sibling;
    }

    public Result RecordLinks(IReadOnlyList<DownloadCandidate> candidates, ParsedComicTitle parsed, string reason, FeedImportDecidedBy decidedBy, TimeProvider? timeProvider = null)
    {
        var check = EnsureCanAnalyze(candidates, parsed);
        if (check.IsFailure)
        {
            return check;
        }

        SetAnalysis(candidates, parsed);
        MatchedBookId = null;
        ArbitrationKind = FeedImportArbitrationKind.None;
        Transition(FeedImportDecisionStatus.LinksExtracted, reason, decidedBy, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    public Result RequestArbitration(
        FeedImportArbitrationKind kind,
        IReadOnlyList<DownloadCandidate> candidates,
        ParsedComicTitle parsed,
        Guid? matchedBookId,
        string reason,
        FeedImportDecidedBy decidedBy,
        TimeProvider? timeProvider = null)
    {
        if (kind == FeedImportArbitrationKind.None || !Enum.IsDefined(kind))
        {
            return FeedImportError.BadRequest;
        }

        var check = EnsureCanAnalyze(candidates, parsed);
        if (check.IsFailure)
        {
            return check;
        }

        SetAnalysis(candidates, parsed);
        MatchedBookId = matchedBookId;
        ArbitrationKind = kind;
        Transition(FeedImportDecisionStatus.AwaitingArbitration, reason, decidedBy, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    public Result MarkDuplicate(
        IReadOnlyList<DownloadCandidate> candidates,
        ParsedComicTitle parsed,
        Guid matchedBookId,
        string reason,
        FeedImportDecidedBy decidedBy,
        TimeProvider? timeProvider = null)
    {
        if (matchedBookId == Guid.Empty)
        {
            return FeedImportError.BadRequest;
        }

        var check = EnsureCanAnalyze(candidates, parsed);
        if (check.IsFailure)
        {
            return check;
        }

        SetAnalysis(candidates, parsed);
        MatchedBookId = matchedBookId;
        ArbitrationKind = FeedImportArbitrationKind.None;
        Transition(FeedImportDecisionStatus.SkippedDuplicate, reason, decidedBy, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    public Result ConfirmNotDuplicate(TimeProvider? timeProvider = null)
    {
        if (Status != FeedImportDecisionStatus.AwaitingArbitration || ArbitrationKind != FeedImportArbitrationKind.ProbableDuplicate)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        MatchedBookId = null;
        ArbitrationKind = FeedImportArbitrationKind.None;
        Transition(FeedImportDecisionStatus.LinksExtracted, "Not a duplicate (confirmed by the user).", FeedImportDecidedBy.User, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    public Result ConfirmDuplicate(TimeProvider? timeProvider = null)
    {
        if (Status != FeedImportDecisionStatus.AwaitingArbitration ||
            ArbitrationKind != FeedImportArbitrationKind.ProbableDuplicate ||
            MatchedBookId is null)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        ArbitrationKind = FeedImportArbitrationKind.None;
        Transition(FeedImportDecisionStatus.SkippedDuplicate, "Duplicate confirmed by the user.", FeedImportDecidedBy.User, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    public Result StartDownload(TimeProvider? timeProvider = null)
    {
        if (Status != FeedImportDecisionStatus.LinksExtracted)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        Transition(FeedImportDecisionStatus.Downloading, "Downloading through Debrid-Link.", FeedImportDecidedBy.Auto, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    // A mirror failed but others may still work: traced in the history, the status does not change.
    public Result NoteMirrorFailure(string host, string error, TimeProvider? timeProvider = null)
    {
        if (Status != FeedImportDecisionStatus.Downloading || string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(error))
        {
            return Status == FeedImportDecisionStatus.Downloading ? FeedImportError.BadRequest : FeedImportError.InvalidStatusTransition;
        }

        var now = Clock.UtcNow(timeProvider);
        UpdatedAt = now;
        _events.Add(FeedImportDecisionEvent.Create(
            Id, now, Status, Status, FeedImportDecidedBy.Auto,
            Truncate($"Mirror {host} failed: {error}", FeedImportConstants.MaxEventDescriptionLength)));
        return Result.Success();
    }

    // Debrid-Link refused the links of these hosts: the free download queue takes over, the status does not change.
    public Result NoteFreeDownloadQueued(IReadOnlyList<string> hosts, TimeProvider? timeProvider = null)
    {
        if (Status != FeedImportDecisionStatus.Downloading)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        if (hosts is null || hosts.Count == 0)
        {
            return FeedImportError.BadRequest;
        }

        var now = Clock.UtcNow(timeProvider);
        UpdatedAt = now;
        _events.Add(FeedImportDecisionEvent.Create(
            Id, now, Status, Status, FeedImportDecidedBy.Auto,
            Truncate($"Free download queued ({string.Join(", ", hosts)}).", FeedImportConstants.MaxEventDescriptionLength)));
        return Result.Success();
    }

    public Result MarkDownloaded(string chosenMirror, Guid importJobId, string targetLibraryName, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(chosenMirror) || importJobId == Guid.Empty || string.IsNullOrWhiteSpace(targetLibraryName))
        {
            return FeedImportError.BadRequest;
        }

        if (Status != FeedImportDecisionStatus.Downloading)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        ChosenMirror = Truncate(chosenMirror, FeedImportConstants.MaxChosenMirrorLength);
        ImportJobId = importJobId;
        // Final state for the feed import: the import itself is followed on the Import page.
        Transition(FeedImportDecisionStatus.Downloaded, $"File deposited in \"{targetLibraryName}\": follow the import on the Import page.", FeedImportDecidedBy.Auto, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    // ── Manual actions ───────────────────────────────────────────────────────

    private static readonly FeedImportDecisionStatus[] s_ignorableStatuses =
    [
        FeedImportDecisionStatus.Pending, FeedImportDecisionStatus.LinksExtracted, FeedImportDecisionStatus.AwaitingArbitration,
        FeedImportDecisionStatus.SkippedDuplicate, FeedImportDecisionStatus.Failed
    ];

    private static readonly FeedImportDecisionStatus[] s_correctableStatuses =
    [
        FeedImportDecisionStatus.LinksExtracted, FeedImportDecisionStatus.AwaitingArbitration,
        FeedImportDecisionStatus.SkippedDuplicate, FeedImportDecisionStatus.Failed, FeedImportDecisionStatus.Ignored
    ];

    public bool CanIgnore => s_ignorableStatuses.Contains(Status);

    // Download despite a (probable) duplicate.
    public bool CanForceDownload =>
        HasSingleCandidate &&
        (Status == FeedImportDecisionStatus.SkippedDuplicate ||
         (Status == FeedImportDecisionStatus.AwaitingArbitration && ArbitrationKind == FeedImportArbitrationKind.ProbableDuplicate));

    // Serie / title / volume describe a single book: not available while the links still have to be grouped.
    public bool CanCorrect => HasSingleCandidate && s_correctableStatuses.Contains(Status);

    public bool CanRetry(DateTime utcNow) =>
        Status is FeedImportDecisionStatus.Failed or FeedImportDecisionStatus.Ignored ||
        (Status == FeedImportDecisionStatus.Downloading && !IsDownloadInProgress(utcNow));

    // Any decision but a running download (an interrupted one can be deleted once stale).
    // The import job of a downloaded decision is checked by the caller.
    public bool CanDelete(DateTime utcNow) => !IsDownloadInProgress(utcNow);

    private bool IsDownloadInProgress(DateTime utcNow) =>
        Status == FeedImportDecisionStatus.Downloading && utcNow - UpdatedAt < FeedImportConstants.StaleDownloadDelay;

    private bool HasSingleCandidate => GetCandidates().Count == 1;

    public Result Ignore(TimeProvider? timeProvider = null)
    {
        if (!CanIgnore)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        ArbitrationKind = FeedImportArbitrationKind.None;
        Transition(FeedImportDecisionStatus.Ignored, "Ignored by the user.", FeedImportDecidedBy.User, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    public Result ForceDownload(TimeProvider? timeProvider = null)
    {
        if (!CanForceDownload)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        MatchedBookId = null;
        ArbitrationKind = FeedImportArbitrationKind.None;
        Transition(FeedImportDecisionStatus.LinksExtracted, "Download forced by the user (duplicate ignored).", FeedImportDecidedBy.User, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    // Back to Pending, links kept: the caller re-runs the duplicate check (or the analysis when there is no link yet).
    public Result Retry(DateTime utcNow)
    {
        if (!CanRetry(utcNow))
        {
            return FeedImportError.InvalidStatusTransition;
        }

        Reopen("Retried by the user.", FeedImportDecidedBy.User, utcNow);
        return Result.Success();
    }

    // Why the sync may retry this failure on its own. Also recognizes the failures saved before the
    // HostDown step existed, by their message (Download step).
    public FeedImportRetryKind RetryKind => Status == FeedImportDecisionStatus.Failed ? ClassifyFailure(ErrorStep, ErrorMessage) : FeedImportRetryKind.None;

    private static FeedImportRetryKind ClassifyFailure(string? step, string? message)
    {
        if (step == FeedImportConstants.HostDownStep)
        {
            return FeedImportRetryKind.HostDown;
        }

        if (step != FeedImportConstants.DownloadStep || string.IsNullOrWhiteSpace(message))
        {
            return FeedImportRetryKind.None;
        }

        if (StartsWith(message, FeedImportError.DebridLinkHostNotSupported) || StartsWith(message, FeedImportError.DebridLinkUnavailable))
        {
            return FeedImportRetryKind.HostDown;
        }

        return StartsWith(message, FeedImportError.DebridLinkQuotaReached) || StartsWith(message, FeedImportError.DebridLinkHostQuotaReached)
               || StartsWith(message, FeedImportError.FreeDownloadLimit)
            ? FeedImportRetryKind.Quota
            : FeedImportRetryKind.None;
    }

    private static bool StartsWith(string message, TError error) =>
        message.StartsWith(error.Description!, StringComparison.Ordinal);

    // isHostUp: whether Debrid-Link reports the host (a value of Hosts) as up.
    // lastQuotaResetUtc: the latest daily reset of the Debrid-Link quotas. A quota failure is due once a reset
    // followed it; when the reset time is unknown, once FeedImportConstants.QuotaRetryDelay is over.
    public bool IsRetryDue(Func<string, bool> isHostUp, DateTime utcNow, DateTime? lastQuotaResetUtc = null)
    {
        ArgumentNullException.ThrowIfNull(isHostUp);
        return RetryKind switch
        {
            FeedImportRetryKind.HostDown => Hosts.Any(isHostUp),
            FeedImportRetryKind.Quota => lastQuotaResetUtc is { } reset
                ? UpdatedAt < reset
                : utcNow - UpdatedAt >= FeedImportConstants.QuotaRetryDelay,
            _ => false
        };
    }

    public bool CanRetryAutomatically(Func<string, bool> isHostUp, DateTime utcNow, DateTime? lastQuotaResetUtc = null) =>
        AutoRetryCount < FeedImportConstants.MaxAutoRetries && IsRetryDue(isHostUp, utcNow, lastQuotaResetUtc);

    // Back to Pending like a manual retry, decided by the sync.
    public Result RetryAutomatically(Func<string, bool> isHostUp, TimeProvider? timeProvider = null, DateTime? lastQuotaResetUtc = null)
    {
        var now = Clock.UtcNow(timeProvider);
        var kind = RetryKind;
        if (!CanRetryAutomatically(isHostUp, now, lastQuotaResetUtc))
        {
            return FeedImportError.InvalidStatusTransition;
        }

        AutoRetryCount++;
        var cause = kind == FeedImportRetryKind.HostDown ? "Host back up on Debrid-Link" : "Debrid-Link quota period over";
        Reopen(string.Create(CultureInfo.InvariantCulture, $"{cause}: retried automatically ({AutoRetryCount}/{FeedImportConstants.MaxAutoRetries})."),
            FeedImportDecidedBy.Auto, now);
        return Result.Success();
    }

    public Result Correct(ParsedComicTitle parsed, TimeProvider? timeProvider = null)
    {
        if (parsed is null || !parsed.HasSerie)
        {
            return FeedImportError.BadRequest;
        }

        if (!CanCorrect)
        {
            return FeedImportError.InvalidStatusTransition;
        }

        ParsedSerie = TruncateOrNull(parsed.Serie, FeedImportConstants.MaxParsedSerieLength);
        ParsedTitle = TruncateOrNull(parsed.Title, FeedImportConstants.MaxParsedTitleLength);
        ParsedVolume = parsed.Volume;
        var volume = parsed.Volume is { } v ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" T{v}") : string.Empty;
        Reopen($"Corrected by the user: {ParsedSerie}{volume}{(ParsedTitle is null ? string.Empty : $" · {ParsedTitle}")}.", FeedImportDecidedBy.User, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    private void Reopen(string reason, FeedImportDecidedBy decidedBy, DateTime now)
    {
        if (decidedBy == FeedImportDecidedBy.User)
        {
            AutoRetryCount = 0;
        }

        MatchedBookId = null;
        ArbitrationKind = FeedImportArbitrationKind.None;
        ErrorStep = null;
        ErrorMessage = null;
        Transition(FeedImportDecisionStatus.Pending, reason, decidedBy, now);
    }

    public Result Fail(string step, string errorMessage, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(step) || string.IsNullOrWhiteSpace(errorMessage))
        {
            return FeedImportError.BadRequest;
        }

        if (s_finalStatuses.Contains(Status))
        {
            return FeedImportError.InvalidStatusTransition;
        }

        ErrorStep = Truncate(step, FeedImportConstants.MaxErrorStepLength);
        ErrorMessage = Truncate(errorMessage, FeedImportConstants.MaxErrorMessageLength);
        ArbitrationKind = FeedImportArbitrationKind.None;
        Transition(FeedImportDecisionStatus.Failed, errorMessage, FeedImportDecidedBy.Auto, Clock.UtcNow(timeProvider));
        return Result.Success();
    }

    // Links found but not downloadable automatically (e.g. host not supported): kept so the user can download the file by hand.
    public Result FailWithLinks(IReadOnlyList<DownloadCandidate> candidates, ParsedComicTitle parsed, string step, string errorMessage, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(step) || string.IsNullOrWhiteSpace(errorMessage))
        {
            return FeedImportError.BadRequest;
        }

        var check = EnsureCanAnalyze(candidates, parsed);
        if (check.IsFailure)
        {
            return check;
        }

        SetAnalysis(candidates, parsed);
        MatchedBookId = null;
        return Fail(step, errorMessage, timeProvider);
    }

    private Result EnsureCanAnalyze(IReadOnlyList<DownloadCandidate> candidates, ParsedComicTitle parsed)
    {
        if (candidates is null || candidates.Count == 0 || candidates.Any(c => c.Mirrors.Count == 0) || parsed is null)
        {
            return FeedImportError.BadRequest;
        }

        return s_analyzableStatuses.Contains(Status) ? Result.Success() : FeedImportError.InvalidStatusTransition;
    }

    private void SetAnalysis(IReadOnlyList<DownloadCandidate> candidates, ParsedComicTitle parsed)
    {
        Links = JsonSerializer.Serialize(candidates, s_linksJsonOptions);
        Hosts = HostsOf(candidates);
        ParsedSerie = TruncateOrNull(parsed.Serie, FeedImportConstants.MaxParsedSerieLength);
        ParsedTitle = TruncateOrNull(parsed.Title, FeedImportConstants.MaxParsedTitleLength);
        ParsedVolume = parsed.Volume;
    }

    private static string[] HostsOf(IReadOnlyList<DownloadCandidate> candidates) =>
        [.. candidates
            .SelectMany(c => c.Mirrors)
            .Select(m => m.Host.Trim())
            .Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];

    private void Transition(FeedImportDecisionStatus newStatus, string reason, FeedImportDecidedBy decidedBy, DateTime now)
    {
        var previousStatus = Status;
        Status = newStatus;
        Reason = Truncate(reason, FeedImportConstants.MaxReasonLength);
        DecidedBy = decidedBy;
        UpdatedAt = now;
        _events.Add(FeedImportDecisionEvent.Create(Id, now, previousStatus, newStatus, decidedBy, Reason));
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length > maxLength ? value[..maxLength] : value;

    private static string? TruncateOrNull(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : Truncate(value.Trim(), maxLength);
}
#pragma warning restore CA1054, CA1056
