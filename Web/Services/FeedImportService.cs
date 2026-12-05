using Application.FeedImports;
using Application.FeedImports.Arbitrate;
using Application.FeedImports.Delete;
using Application.FeedImports.HostStatus;
using Application.FeedImports.List;
using Application.FeedImports.Manage;
using Application.FeedImports.Retry;
using Application.Interfaces;
using Application.Libraries;
using Domain.FeedImports;
using Domain.Libraries;
using Domain.Primitives;
using Domain.Settings;
using Hangfire;
using Microsoft.Extensions.Options;
using Web.Models;

namespace Web.Services;

// Each handler runs in its own DI scope, so with a fresh DbContext: the circuit scope lives as long as the page,
// and its tracked decisions would go stale while the Hangfire jobs update them (#1307).
[System.Diagnostics.CodeAnalysis.SuppressMessage("Major Code Smell", "S107", Justification = "Distinct collaborators; the handlers are already grouped in FeedImportHandlers, bundling the rest would only hide them.")]
public class FeedImportService(
    IServiceScopeFactory scopeFactory,
    ICurrentUserService currentUserService,
    ILibraryReadService libraryReadService,
    IFeedImportDecisionReadService decisionReadService,
    IBackgroundJobClient backgroundJobClient,
    IFeatureToggles featureToggles,
    IOptions<DebridLinkSettings> debridLinkSettings,
    ILogger<FeedImportService> logger,
    TimeProvider timeProvider) : IFeedImportService
{
    public bool IsSyncEnabled => featureToggles.IsEnabled(FeatureToggle.FeedImport);

    public async Task<Result<FeedImportDecisionPageViewModel>> GetDecisionsAsync(
        FeedImportDecisionStatus? status,
        string? host,
        string? searchTerm,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        // The mirrors show the state of their host on Debrid-Link (none when it could not be read).
        var overview = await GetHostStatesAsync(cancellationToken);
        var hosts = await ResolveHostFilterAsync(userIdResult.Value, host, overview, cancellationToken);
        var query = new GetPagedFeedImportDecisionsQuery(userIdResult.Value, status, hosts, searchTerm, page, pageSize);
        var result = await RunAsync(h => h.GetDecisions.Handle(query, cancellationToken));
        if (result.IsFailure)
        {
            return result.Error!;
        }

        var decisionPage = result.Value!;
        var decisions = decisionPage.Decisions.Items ?? [];

        // Downloaded decisions link to the Import page, filtered on the library the files were deposited in.
        Guid? importLibraryId = null;
        if (decisions.Any(d => d.Status == FeedImportDecisionStatus.Downloaded))
        {
            var library = await libraryReadService.GetByNameAsync(LibraryConstants.ImportedName, userIdResult.Value, cancellationToken);
            importLibraryId = library?.Id;
        }

        var items = decisions
            .Select(d => FeedImportDecisionViewModel.From(
                d, decisionPage.MultiBookEntryIds.Contains(d.MinifluxEntryId), importLibraryId, timeProvider, host => overview.FindByDomain(host)?.IsUp))
            .ToList();
        return new FeedImportDecisionPageViewModel(items, decisionPage.Decisions.TotalCount);
    }

    public Result TriggerSync()
    {
        if (!IsSyncEnabled)
        {
            return FeedImportError.Disabled;
        }

        backgroundJobClient.Enqueue<FeedImportSyncJob>(job => job.SyncAsync(CancellationToken.None));
        return Result.Success();
    }

    public async Task<Result> ResolveArbitrationAsync(
        Guid decisionId,
        FeedImportArbitrationAction action,
        int? candidateIndex,
        CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        var result = await RunAsync(h => h.ResolveArbitration.Handle(
            new ResolveFeedImportArbitrationCommand(decisionId, userIdResult.Value, action, candidateIndex), cancellationToken));
        if (result.IsSuccess)
        {
            // Resolved towards a download: start it now (the job does nothing if the decision is not LinksExtracted).
            EnqueueDownload(decisionId);
        }

        return result;
    }

    public async Task<Result> ApplyActionAsync(Guid decisionId, FeedImportDecisionAction action, CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        var result = await RunAsync(h => h.Manage.Handle(new ManageFeedImportDecisionCommand(decisionId, userIdResult.Value, action), cancellationToken));
        return StartNextStep(decisionId, result);
    }

    public async Task<Result> CorrectAsync(Guid decisionId, string serie, string? title, int? volume, CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        var result = await RunAsync(h => h.Correct.Handle(
            new CorrectFeedImportDecisionCommand(decisionId, userIdResult.Value, serie, title, volume), cancellationToken));
        return StartNextStep(decisionId, result);
    }

    public async Task<Result<int>> DeleteAsync(IReadOnlyCollection<Guid> decisionIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decisionIds);
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        var deleted = 0;
        TError? lastError = null;
        foreach (var decisionId in decisionIds)
        {
            var result = await RunAsync(h => h.Delete.Handle(new DeleteFeedImportDecisionCommand(decisionId, userIdResult.Value), cancellationToken));
            if (result.IsSuccess)
            {
                deleted++;
            }
            else
            {
                lastError = result.Error;
                logger.LogWarning("Feed import decision {DecisionId} not deleted: [{Code}] {Description}",
                    decisionId, result.Error!.Code, result.Error.Description);
            }
        }

        // Nothing deleted: the reason is shown to the user.
        return deleted == 0 && lastError is not null ? lastError : deleted;
    }

    public async Task<Result<DeleteDownloadedFeedImportDecisionsResult>> DeleteDownloadedAsync(CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        return await RunAsync(h => h.DeleteDownloaded.Handle(new DeleteDownloadedFeedImportDecisionsCommand(userIdResult.Value), cancellationToken));
    }

    // Badge of the navigation bar: 0 when the user cannot be resolved (not signed in yet).
    public async Task<int> CountAwaitingArbitrationAsync(CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        return userIdResult.IsFailure
            ? 0
            : await decisionReadService.CountByStatusAsync(userIdResult.Value, FeedImportDecisionStatus.AwaitingArbitration, cancellationToken);
    }

    public async Task<Result<FeedImportStatusCounts>> GetStatusCountsAsync(string? host, CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        var overview = await GetHostStatesAsync(cancellationToken);
        var hosts = await ResolveHostFilterAsync(userIdResult.Value, host, overview, cancellationToken);
        var counts = await decisionReadService.CountPerStatusAsync(userIdResult.Value, hosts, cancellationToken);
        return FeedImportStatusCounts.From(counts);
    }

    public async Task<Result<FeedImportHostOptions>> GetHostOptionsAsync(FeedImportDecisionStatus? status, CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        // The domains of a Debrid-Link host are grouped under its name: one "katfile" line for katfile.com, katfile.biz...
        var overview = await GetHostStatesAsync(cancellationToken);
        var counts = await decisionReadService.CountPerHostAsync(userIdResult.Value, status, overview.GroupOf, cancellationToken);
        return FeedImportHostOptions.From(counts, overview);
    }

    private async Task<HostStatusOverview> GetHostStatesAsync(CancellationToken cancellationToken)
    {
        var hosts = await GetHostStatusOverviewAsync(cancellationToken);
        return hosts.IsSuccess ? hosts.Value! : HostStatusOverview.Empty;
    }

    // The host filter as the hosts of the links: a Debrid-Link host ("katfile") stands for the domains of the links
    // grouped under it, a domain or FeedImportConstants.NoHost for itself.
    private async Task<IReadOnlyList<string>?> ResolveHostFilterAsync(Guid userId, string? host, HostStatusOverview overview, CancellationToken cancellationToken)
    {
        var normalized = FeedImportHostFilter.Normalize(host);
        if (normalized is null || overview.FindByName(normalized) is not { } row)
        {
            return normalized is null ? null : [normalized];
        }

        var linkHosts = await decisionReadService.CountPerHostAsync(userId, null, cancellationToken: cancellationToken);
        var grouped = linkHosts.Hosts.Select(h => h.Host).Where(h => overview.GroupOf(h) == row.Name).ToList();
        return grouped.Count > 0 ? grouped : row.Domains;
    }

    public async Task<int> CountRetryableAsync(CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return 0;
        }

        var count = await RunAsync(h => h.CountRetryable.Handle(new CountRetryableFeedImportDecisionsQuery(userIdResult.Value), cancellationToken));
        return count.IsSuccess ? count.Value : 0;
    }

    public async Task<Result<int>> RetryWaitingAsync(CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        if (userIdResult.IsFailure)
        {
            return userIdResult.Error!;
        }

        var retried = await RunAsync(h => h.RetryWaiting.Handle(
            new RetryWaitingFeedImportDecisionsCommand(userIdResult.Value, FeedImportDecidedBy.User), cancellationToken));
        if (retried.IsFailure)
        {
            return retried.Error!;
        }

        var decisions = retried.Value!;
        foreach (var decision in decisions.Where(d => d.Status == FeedImportDecisionStatus.LinksExtracted))
        {
            EnqueueDownload(decision.Id);
        }

        // One sync analyzes every decision sent back to Pending.
        var pending = decisions.FirstOrDefault(d => d.Status == FeedImportDecisionStatus.Pending);
        if (pending is not null)
        {
            StartNextStep(pending.Id, pending.Status);
        }

        return decisions.Count;
    }

    public static TimeSpan AutoRetryCountWindow => TimeSpan.FromDays(30);

    public async Task<int> CountDownloadedAfterAutoRetryAsync(CancellationToken cancellationToken = default)
    {
        var userIdResult = await currentUserService.GetCurrentUserIdAsync(cancellationToken);
        return userIdResult.IsFailure
            ? 0
            : await decisionReadService.CountDownloadedAfterAutoRetryAsync(
                userIdResult.Value, timeProvider.GetUtcNow().UtcDateTime - AutoRetryCountWindow, cancellationToken);
    }

    public Task<Result<HostStatusOverview>> GetHostStatusOverviewAsync(CancellationToken cancellationToken = default) =>
        RunAsync(h => h.HostStatusOverview.Handle(new GetHostStatusOverviewQuery(), cancellationToken));

    private async Task<T> RunAsync<T>(Func<FeedImportHandlers, Task<T>> handle)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await handle(scope.ServiceProvider.GetRequiredService<FeedImportHandlers>());
    }

    private Result StartNextStep(Guid decisionId, Result<FeedImportDecisionStatus> result)
    {
        if (result.IsFailure)
        {
            return result.Error!;
        }

        StartNextStep(decisionId, result.Value);
        return Result.Success();
    }

    private void StartNextStep(Guid decisionId, FeedImportDecisionStatus status)
    {
        if (status == FeedImportDecisionStatus.LinksExtracted)
        {
            EnqueueDownload(decisionId);
        }
        else if (status == FeedImportDecisionStatus.Pending && IsSyncEnabled)
        {
            // No link yet: the article is analyzed again by the sync.
            backgroundJobClient.Enqueue<FeedImportSyncJob>(job => job.SyncAsync(CancellationToken.None));
        }
    }

    private void EnqueueDownload(Guid decisionId)
    {
        if (string.IsNullOrWhiteSpace(debridLinkSettings.Value.ApiKey))
        {
            logger.LogInformation("Feed import download of decision {DecisionId} not started: DebridLink:ApiKey is not set.", decisionId);
            return;
        }

        backgroundJobClient.Enqueue<FeedImportDownloadJob>(job => job.DownloadAsync(decisionId, CancellationToken.None));
    }
}
