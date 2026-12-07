using Application.Abstractions.Messaging;
using Application.ImportJobs.Create;
using Application.Interfaces;
using Application.Libraries.Create;
using Domain.Extensions;
using Domain.FeedImports;
using Domain.Libraries;
using Domain.Primitives;
using Microsoft.Extensions.Logging;

namespace Application.FeedImports.Download;

// LinksExtracted decision -> unlock a mirror with Debrid-Link -> stream the file into the temp directory
// -> ImportJob created -> file deposited in the import directory of the target library -> Downloaded.
// The ImportJob is created before the file reaches the watched directory, so the FileWatcher finds an
// active job for that path and never creates a second one.
// When Debrid-Link refuses the link of a FreeDownload:Hosts mirror and no other mirror works, the decision stays
// Downloading and goes to the free download queue (IFreeDownloadQueue): that job (command.FreeDownload) follows the
// free download page of the host, so its countdown and pauses never hold up the Debrid-Link downloads.
public sealed class DownloadFeedImportDecisionCommandHandler(
    IFeedImportDecisionRepository decisionRepository,
    IUnitOfWork unitOfWork,
    FeedImportDownloadServices downloadServices,
    FeedImportDepositServices depositServices,
    FeedImportDownloadOptions options,
    ILogger<DownloadFeedImportDecisionCommandHandler> logger,
    TimeProvider timeProvider) : ICommandHandler<DownloadFeedImportDecisionCommand>
{
    public const string LibraryStep = "Library";
    public const string DownloadStep = FeedImportConstants.DownloadStep;
    public const string HostDownStep = FeedImportConstants.HostDownStep;
    public const string ImportStep = "Import";

    public const string TargetLibraryColor = "#5C6BC0";
    public const string TargetLibraryIcon = "CollectionsBookmark";

    // These failures would be the same on every mirror: trying the next one would only burn the quota.
    private static readonly HashSet<string> s_stopCodes = new(StringComparer.Ordinal)
    {
        FeedImportError.DebridLinkUnauthorized.Code,
        FeedImportError.DebridLinkQuotaReached.Code,
        FeedImportError.FileTooLarge.Code,
        FeedImportError.UnsupportedFileType.Code
    };

    public async Task<Result> Handle(DownloadFeedImportDecisionCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.DecisionId == Guid.Empty)
        {
            return FeedImportError.BadRequest;
        }

        if (command.FreeDownload)
        {
            return await HandleFreeDownloadAsync(command.DecisionId, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(options.DebridLink.Value.ApiKey))
        {
            return FeedImportError.DebridLinkUnauthorized;
        }

        var decision = await decisionRepository.GetByIdAsync(command.DecisionId, cancellationToken);
        if (decision is null)
        {
            return FeedImportError.NotFound;
        }

        // Already downloaded, waiting for the user, ignored...: nothing to do.
        if (decision.Status != FeedImportDecisionStatus.LinksExtracted)
        {
            return Result.Success();
        }

        var candidates = decision.GetCandidates();
        var candidate = candidates.Count > 0 ? candidates[0] : null;
        if (candidate is null || candidate.Mirrors.Count == 0)
        {
            return await FailAsync(decision, DownloadStep, "No download link saved.", cancellationToken);
        }

        var library = await GetOrCreateTargetLibraryAsync(decision.UserId, cancellationToken);
        if (library.IsFailure)
        {
            return await FailAsync(decision, LibraryStep, library.Error!.Description ?? library.Error.Code, cancellationToken);
        }

        var started = decision.StartDownload(timeProvider);
        if (started.IsFailure)
        {
            return started;
        }

        var saved = await unitOfWork.SaveChangesAsync(cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error!;
        }

        return await DownloadAndDepositAsync(decision, candidate, library.Value!, cancellationToken);
    }

    private async Task<Result> DownloadAndDepositAsync(
        FeedImportDecision decision, DownloadCandidate candidate, Library library, CancellationToken cancellationToken)
    {
        var refusedFreeMirrors = new List<DownloadMirror>();
        var download = await DownloadFromMirrorsAsync(decision, candidate, refusedFreeMirrors, cancellationToken);
        if (download.IsSuccess)
        {
            return await DepositAsync(decision, library, download.Value!, cancellationToken);
        }

        if (refusedFreeMirrors.Count > 0)
        {
            return await QueueFreeDownloadAsync(decision, refusedFreeMirrors, cancellationToken);
        }

        // Every mirror on a host down: the sync retries the decision once one is back up (FeedImportRetryKind.HostDown).
        var step = download.Error!.Code == FeedImportError.DebridLinkHostDown.Code ? HostDownStep : DownloadStep;
        return await FailAsync(decision, step, download.Error.Description ?? download.Error.Code, cancellationToken);
    }

    // Job of the free download queue: the decision was left Downloading by the Debrid-Link job.
    private async Task<Result> HandleFreeDownloadAsync(Guid decisionId, CancellationToken cancellationToken)
    {
        var decision = await decisionRepository.GetByIdAsync(decisionId, cancellationToken);
        if (decision is null)
        {
            return FeedImportError.NotFound;
        }

        // Retried, deleted or downloaded meanwhile: nothing to do.
        if (decision.Status != FeedImportDecisionStatus.Downloading)
        {
            return Result.Success();
        }

        var candidates = decision.GetCandidates();
        var candidate = candidates.Count > 0 ? candidates[0] : null;
        var mirrors = candidate?.Mirrors.Where(m => IsFreeDownloadHost(m.Host)).ToList() ?? [];
        if (candidate is null || mirrors.Count == 0)
        {
            return await FailAsync(decision, DownloadStep, $"{FeedImportError.FreeDownloadFailed.Description} (no free download link)", cancellationToken);
        }

        var library = await GetOrCreateTargetLibraryAsync(decision.UserId, cancellationToken);
        if (library.IsFailure)
        {
            return await FailAsync(decision, LibraryStep, library.Error!.Description ?? library.Error.Code, cancellationToken);
        }

        var download = await TryMirrorsAsync(decision, mirrors, m => DownloadFreeMirrorAsync(m, candidate, cancellationToken), cancellationToken);
        return download.IsSuccess
            ? await DepositAsync(decision, library.Value!, download.Value!, cancellationToken)
            : await FailAsync(decision, DownloadStep, download.Error!.Description ?? download.Error.Code, cancellationToken);
    }

    private async Task<Result> QueueFreeDownloadAsync(
        FeedImportDecision decision, IReadOnlyList<DownloadMirror> mirrors, CancellationToken cancellationToken)
    {
        var hosts = mirrors.Select(m => m.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var noted = decision.NoteFreeDownloadQueued(hosts, timeProvider);
        if (noted.IsFailure)
        {
            return noted;
        }

        var saved = await unitOfWork.SaveChangesAsync(cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error!;
        }

        downloadServices.FreeDownloadQueue.Enqueue(decision.Id);
        logger.LogInformation("Feed import: Debrid-Link refused decision {DecisionId}, free download of {Hosts} queued",
            decision.Id, string.Join(", ", hosts));
        return Result.Success();
    }

    private bool IsFreeDownloadHost(string host) => host.IsSameOrSubdomainOf(options.FreeDownload.Value.Hosts);

    private async Task<Result<Library>> GetOrCreateTargetLibraryAsync(Guid userId, CancellationToken cancellationToken)
    {
        const string name = LibraryConstants.ImportedName;
        var library = await depositServices.LibraryReadService.GetByNameAsync(name, userId, cancellationToken);
        if (library is null)
        {
            var created = await depositServices.CreateLibraryHandler.Handle(
                new CreateLibraryCommand(name, TargetLibraryColor, TargetLibraryIcon, LibraryBookType.Digital, userId), cancellationToken);
            if (created.IsFailure)
            {
                return created.Error!;
            }

            logger.LogInformation("Feed import: digital library {LibraryName} created for the downloads", name);
            return created.Value!;
        }

        if (library.BookType != LibraryBookType.Digital)
        {
            return FeedImportError.TargetLibraryInvalid;
        }

        // Created before the import directories existed, or deleted by hand.
        var ensured = depositServices.ImportDirectoryStorage.EnsureExists(library.ImportDirectoryName);
        return ensured.IsFailure ? ensured.Error! : library;
    }

    // refusedFreeMirrors receives the FreeDownload:Hosts mirrors whose link Debrid-Link refused (FEED422D).
    private async Task<Result<MirrorDownload>> DownloadFromMirrorsAsync(
        FeedImportDecision decision, DownloadCandidate candidate, List<DownloadMirror> refusedFreeMirrors, CancellationToken cancellationToken)
    {
        var supported = await GetUsableMirrorsAsync(decision, candidate.Mirrors, cancellationToken);
        if (supported.Count == 0)
        {
            return FeedImportError.DebridLinkHostNotSupported;
        }

        // Mirrors on a host down on the Debrid-Link status page would fail (and may burn the quota): skipped.
        // If the states are unavailable, none is skipped.
        var statuses = await downloadServices.DebridLinkClient.GetHostStatusesAsync(cancellationToken);
        var up = Skip(decision, supported, m => statuses.IsKnownDown(m.Host), FeedImportError.DebridLinkHostDown);
        if (up.Count == 0)
        {
            return WithHosts(FeedImportError.DebridLinkHostDown, supported);
        }

        // Mirrors on a host whose daily quota is used up would fail too: skipped, and the decision waits for the
        // reset (FeedImportRetryKind.Quota). If the quotas are unavailable, none is skipped.
        var limits = await downloadServices.DebridLinkClient.GetLimitsAsync(cancellationToken);
        if (limits.IsFailure)
        {
            logger.LogWarning("Feed import: Debrid-Link quotas unavailable for decision {DecisionId}: [{Code}] {Description}",
                decision.Id, limits.Error!.Code, limits.Error.Description);
        }
        else if (limits.Value!.IsAccountQuotaReached)
        {
            return FeedImportError.DebridLinkQuotaReached;
        }

        var mirrors = limits.IsSuccess
            ? Skip(decision, up, m => IsOverQuota(m, statuses, limits.Value!), FeedImportError.DebridLinkHostQuotaReached)
            : up;
        if (mirrors.Count == 0)
        {
            return WithHosts(FeedImportError.DebridLinkHostQuotaReached, up);
        }

        return await TryMirrorsAsync(decision, mirrors, async mirror =>
        {
            var result = await DownloadMirrorAsync(mirror, candidate, cancellationToken);
            if (result.IsFailure && result.Error!.Code == FeedImportError.DebridLinkHostNotSupported.Code && IsFreeDownloadHost(mirror.Host))
            {
                refusedFreeMirrors.Add(mirror);
            }

            return result;
        }, cancellationToken);
    }

    // Each mirror in turn until one works; a failure that would be the same on every mirror stops the loop.
    private async Task<Result<MirrorDownload>> TryMirrorsAsync(FeedImportDecision decision, IReadOnlyList<DownloadMirror> mirrors,
        Func<DownloadMirror, Task<Result<MirrorDownload>>> download, CancellationToken cancellationToken)
    {
        var lastError = FeedImportError.DownloadFailed;
        foreach (var mirror in mirrors)
        {
            var result = await download(mirror);
            if (result.IsSuccess)
            {
                return result;
            }

            lastError = result.Error!;
            logger.LogWarning("Feed import: mirror {Host} of decision {DecisionId} failed: [{Code}] {Description}",
                mirror.Host, decision.Id, lastError.Code, lastError.Description);
            if (s_stopCodes.Contains(lastError.Code))
            {
                return lastError;
            }

            decision.NoteMirrorFailure(mirror.Host, lastError.Description ?? lastError.Code, timeProvider);
            await SaveMirrorFailureAsync(decision, cancellationToken);
        }

        return lastError;
    }

    // Saved before the next mirror: UpdatedAt tells a running download from an interrupted one
    // (FeedImportConstants.StaleDownloadDelay), and the history shows the failure while the next mirror downloads.
    private async Task SaveMirrorFailureAsync(FeedImportDecision decision, CancellationToken cancellationToken)
    {
        var saved = await unitOfWork.SaveChangesAsync(cancellationToken);
        if (saved.IsFailure)
        {
            logger.LogWarning("Feed import: mirror failure of decision {DecisionId} not saved: [{Code}] {Description}",
                decision.Id, saved.Error!.Code, saved.Error.Description);
        }
    }

    // Mirrors Debrid-Link can unlock, by FeedImport priority. If the domain list is unavailable, all are tried.
    private async Task<IReadOnlyList<DownloadMirror>> GetUsableMirrorsAsync(
        FeedImportDecision decision, IReadOnlyList<DownloadMirror> mirrors, CancellationToken cancellationToken)
    {
        var ordered = OrderByPriority(mirrors, options.DebridLink.Value.HosterPriority);
        var supported = await downloadServices.DebridLinkClient.GetSupportedDomainsAsync(cancellationToken);
        if (supported.IsFailure)
        {
            return ordered;
        }

        var usable = ordered.Where(m => m.Host.IsSameOrSubdomainOf(supported.Value!)).ToList();
        foreach (var skipped in ordered.Except(usable))
        {
            decision.NoteMirrorFailure(skipped.Host, FeedImportError.DebridLinkHostNotSupported.Description!, timeProvider);
        }

        return usable;
    }

    // The mirrors kept, each skipped one noted on the decision with the reason.
    private List<DownloadMirror> Skip(
        FeedImportDecision decision, IReadOnlyList<DownloadMirror> mirrors, Func<DownloadMirror, bool> isUnusable, TError reason)
    {
        var usable = new List<DownloadMirror>(mirrors.Count);
        foreach (var mirror in mirrors)
        {
            if (isUnusable(mirror))
            {
                decision.NoteMirrorFailure(mirror.Host, reason.Description!, timeProvider);
            }
            else
            {
                usable.Add(mirror);
            }
        }

        return usable;
    }

    private static bool IsOverQuota(DownloadMirror mirror, DebridLinkHostStatuses statuses, DebridLinkLimits limits) =>
        statuses.NameOf(mirror.Host) is { } name && limits.Find(name)?.IsReached == true;

    // "Host down on Debrid-Link. (1fichier.com, rapidgator.net)"
    private static TError WithHosts(TError error, IReadOnlyList<DownloadMirror> mirrors)
    {
        var hosts = string.Join(", ", mirrors.Select(m => m.Host).Distinct(StringComparer.OrdinalIgnoreCase));
        return new TError(error.Code, $"{error.Description} ({hosts})");
    }

    public static IReadOnlyList<DownloadMirror> OrderByPriority(IReadOnlyList<DownloadMirror> mirrors, IReadOnlyList<string> hosterPriority)
    {
        ArgumentNullException.ThrowIfNull(mirrors);
        ArgumentNullException.ThrowIfNull(hosterPriority);

        int Rank(DownloadMirror mirror)
        {
            for (var i = 0; i < hosterPriority.Count; i++)
            {
                if (mirror.Host.IsSameOrSubdomainOf([hosterPriority[i]]))
                {
                    return i;
                }
            }

            return hosterPriority.Count;
        }

        // OrderBy is stable: mirrors with the same rank keep the page order.
        return mirrors.OrderBy(Rank).ToList();
    }

    private async Task<Result<MirrorDownload>> DownloadMirrorAsync(
        DownloadMirror mirror, DownloadCandidate candidate, CancellationToken cancellationToken)
    {
        var unlocked = await downloadServices.DebridLinkClient.UnlockAsync(mirror.Url, cancellationToken);
        if (unlocked.IsFailure)
        {
            return unlocked.Error!;
        }

        return await DownloadUnlockedAsync(mirror, candidate, unlocked.Value!, cancellationToken);
    }

    private async Task<Result<MirrorDownload>> DownloadFreeMirrorAsync(
        DownloadMirror mirror, DownloadCandidate candidate, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(mirror.Url, UriKind.Absolute, out var page))
        {
            return FeedImportError.FreeDownloadFailed;
        }

        var link = await downloadServices.FreeDownloadClient.ResolveAsync(page, cancellationToken);
        if (link.IsFailure)
        {
            return link.Error!;
        }

        try
        {
            return await DownloadUnlockedAsync(mirror, candidate, link.Value!, cancellationToken);
        }
        finally
        {
            downloadServices.FreeDownloadClient.NoteDownloadEnded(page);
        }
    }

    private async Task<Result<MirrorDownload>> DownloadUnlockedAsync(
        DownloadMirror mirror, DownloadCandidate candidate, DebridLinkFile file, CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(string.IsNullOrWhiteSpace(file.Name) ? candidate.FileName ?? string.Empty : file.Name);
        var importSettings = options.Import.Value;
        if (!importSettings.SupportedExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase))
        {
            return new TError(FeedImportError.UnsupportedFileType.Code, $"{FeedImportError.UnsupportedFileType.Description} ({fileName})");
        }

        var maxBytes = importSettings.MaxFileSizeMb * 1024L * 1024L;
        if (file.SizeBytes > maxBytes)
        {
            return FeedImportError.FileTooLarge;
        }

        if (!IsAllowedDownloadUrl(file.DownloadUrl))
        {
            return new TError(FeedImportError.DownloadHostNotAllowed.Code, $"{FeedImportError.DownloadHostNotAllowed.Description} ({file.DownloadUrl.Host})");
        }

        var downloaded = await downloadServices.FileDownloader.DownloadAsync(file.DownloadUrl, maxBytes, cancellationToken);
        if (downloaded.IsFailure)
        {
            return downloaded.Error!;
        }

        return new MirrorDownload(mirror, fileName, downloaded.Value!);
    }

    private bool IsAllowedDownloadUrl(Uri downloadUrl)
    {
        var hosts = options.FeedImport.Value.AllowedDownloadHosts
            .Concat(options.DebridLink.Value.DownloadHosts)
            .Concat(options.FreeDownload.Value.DownloadHosts);
        return downloadUrl.IsAbsoluteUri
               && downloadUrl.Scheme == Uri.UriSchemeHttps
               && downloadUrl.Host.IsSameOrSubdomainOf(hosts);
    }

    private async Task<Result> DepositAsync(
        FeedImportDecision decision, Library library, MirrorDownload download, CancellationToken cancellationToken)
    {
        var storage = depositServices.ImportDirectoryStorage;
        var path = storage.GetAvailableFilePath(library.ImportDirectoryName, download.FileName);
        if (path.IsFailure)
        {
            return await DiscardAndFailAsync(decision, download, path.Error!, cancellationToken);
        }

        var job = await depositServices.CreateImportJobHandler.Handle(
            new CreateImportJobCommand(Path.GetFileName(path.Value!), path.Value!, download.File.SizeBytes, library.Id, decision.UserId),
            cancellationToken);
        if (job.IsFailure)
        {
            return await DiscardAndFailAsync(decision, download, job.Error!, cancellationToken);
        }

        var deposited = storage.DepositFile(download.File.TempFilePath, path.Value!);
        if (deposited.IsFailure)
        {
            job.Value!.Fail(ImportStep, deposited.Error!.Description ?? deposited.Error.Code);
            return await DiscardAndFailAsync(decision, download, deposited.Error, cancellationToken);
        }

        var marked = decision.MarkDownloaded(download.Mirror.Url, job.Value!.Id, library.Name, timeProvider);
        if (marked.IsFailure)
        {
            return marked;
        }

        var autoRetryDownload = AutoRetryDownload.From(decision, timeProvider);
        if (autoRetryDownload is not null)
        {
            depositServices.AutoRetryDownloads.Add(autoRetryDownload);
        }

        var saved = await unitOfWork.SaveChangesAsync(cancellationToken);
        if (saved.IsFailure)
        {
            return saved.Error!;
        }

        depositServices.ImportJobEnqueuer.Enqueue(job.Value.Id);
        logger.LogInformation("Feed import: decision {DecisionId} downloaded from {Host} into {Path}, import job {ImportJobId}",
            decision.Id, download.Mirror.Host, path.Value, job.Value.Id);
        return Result.Success();
    }

    private async Task<Result> DiscardAndFailAsync(
        FeedImportDecision decision, MirrorDownload download, TError error, CancellationToken cancellationToken)
    {
        downloadServices.FileDownloader.Discard(download.File.TempFilePath);
        return await FailAsync(decision, ImportStep, error.Description ?? error.Code, cancellationToken);
    }

    // The failure is recorded on the decision: the command itself succeeded.
    private async Task<Result> FailAsync(FeedImportDecision decision, string step, string message, CancellationToken cancellationToken)
    {
        var failed = decision.Fail(step, message, timeProvider);
        if (failed.IsFailure)
        {
            return failed;
        }

        var saved = await unitOfWork.SaveChangesAsync(cancellationToken);
        return saved.IsFailure ? saved.Error! : Result.Success();
    }

    private sealed record MirrorDownload(DownloadMirror Mirror, string FileName, DownloadedFile File);
}
