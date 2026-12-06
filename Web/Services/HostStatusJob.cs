using Application.Abstractions.Messaging;
using Application.FeedImports;
using Application.FeedImports.HostStatus;
using Application.Interfaces;
using Domain.Primitives;
using Domain.Settings;
using Hangfire;
using Microsoft.Extensions.Options;

namespace Web.Services;

// Check now on Settings, Debrid-Link hosts.
public interface IHostStatusCheck
{
    // Reads the Debrid-Link status page at once, records the changes and starts a sync when a host is back up.
    Task<Result<RecordHostStatusesResult>> CheckNowAsync(CancellationToken cancellationToken = default);
}

// Every 10 minutes: records the Debrid-Link host state changes (Settings, Debrid-Link hosts) and, when a host is
// back up, starts a sync at once so the decisions waiting for it are retried without waiting for the next one.
public class HostStatusJob(
    IServiceScopeFactory scopeFactory,
    IBackgroundJobClient backgroundJobClient,
    IFeatureToggles featureToggles,
    IOptions<DebridLinkSettings> debridLinkSettings,
    ILogger<HostStatusJob> logger) : IHostStatusCheck
{
    public const string RecurringJobId = "debrid-link-host-status";
    public const string Cron = "*/10 * * * *";

    // The job and a Check now never record at the same time: the same change would be recorded twice.
    private static readonly SemaphoreSlim s_recording = new(1, 1);

    [DisableConcurrentExecution(timeoutInSeconds: 5 * 60)]
    [AutomaticRetry(Attempts = 0)]
    public async Task RecordAsync(CancellationToken cancellationToken = default)
    {
        if (!featureToggles.IsEnabled(FeatureToggle.FeedImport))
        {
            return;
        }

        await RecordAsync(refresh: false, cancellationToken);
    }

    public Task<Result<RecordHostStatusesResult>> CheckNowAsync(CancellationToken cancellationToken = default) =>
        RecordAsync(refresh: true, cancellationToken);

    private async Task<Result<RecordHostStatusesResult>> RecordAsync(bool refresh, CancellationToken cancellationToken)
    {
        Result<RecordHostStatusesResult> result;
        await s_recording.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<ICommandHandler<RecordHostStatusesCommand, RecordHostStatusesResult>>();
            result = await handler.Handle(new RecordHostStatusesCommand(refresh), cancellationToken);
        }
        finally
        {
            s_recording.Release();
        }

        if (result.IsFailure)
        {
            logger.LogWarning("Debrid-Link host states not recorded: [{Code}] {Description}", result.Error!.Code, result.Error.Description);
            return result;
        }

        var recorded = result.Value!;
        if (recorded.Changes > 0)
        {
            logger.LogInformation("Debrid-Link host states: {Changes} change(s), back up: {Hosts}",
                recorded.Changes, recorded.CameBackUp.Count == 0 ? "-" : string.Join(", ", recorded.CameBackUp));
        }

        if (recorded.CameBackUp.Count > 0 && !string.IsNullOrWhiteSpace(debridLinkSettings.Value.ApiKey) &&
            featureToggles.IsEnabled(FeatureToggle.FeedImport))
        {
            backgroundJobClient.Enqueue<FeedImportSyncJob>(job => job.SyncAsync(CancellationToken.None));
        }

        return result;
    }
}
