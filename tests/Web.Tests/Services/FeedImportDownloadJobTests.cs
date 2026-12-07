using System.Reflection;
using Application.Abstractions.Messaging;
using Application.FeedImports.Download;
using AwesomeAssertions;
using Domain.FeedImports;
using Domain.Primitives;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Web.Services;
using Xunit;

namespace Web.Tests.Services;

public sealed class FeedImportDownloadJobTests
{
    [Fact]
    public void DownloadAsync_Should_RunOnTheDedicatedQueue_WhenEnqueued()
    {
        var method = typeof(FeedImportDownloadJob).GetMethod(nameof(FeedImportDownloadJob.DownloadAsync))!;

        method.GetCustomAttribute<QueueAttribute>()!.Queue.Should().Be(FeedImportDownloadJob.Queue);
    }

    [Fact]
    public void FreeDownloadAsync_Should_RunOnTheFreeDownloadQueue_WhenEnqueued()
    {
        var method = typeof(FeedImportDownloadJob).GetMethod(nameof(FeedImportDownloadJob.FreeDownloadAsync))!;

        method.GetCustomAttribute<QueueAttribute>()!.Queue.Should().Be(FeedImportDownloadJob.FreeQueue);
    }

    [Fact]
    public async Task FreeDownloadAsync_Should_HandleTheDecisionAsAFreeDownload()
    {
        var handler = Substitute.For<ICommandHandler<DownloadFeedImportDecisionCommand>>();
        handler.Handle(Arg.Any<DownloadFeedImportDecisionCommand>(), Arg.Any<CancellationToken>()).Returns(Result.Failure(FeedImportError.NotFound));
        var decisionId = Guid.CreateVersion7();

        await new FeedImportDownloadJob(handler, NullLogger<FeedImportDownloadJob>.Instance).FreeDownloadAsync(decisionId, TestContext.Current.CancellationToken);

        await handler.Received(1).Handle(new DownloadFeedImportDecisionCommand(decisionId, FreeDownload: true), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Enqueue_Should_CreateAFreeDownloadJob_WhenADecisionIsHandedOver()
    {
        var client = Substitute.For<IBackgroundJobClient>();
        var decisionId = Guid.CreateVersion7();

        new FreeDownloadQueue(client).Enqueue(decisionId);

        client.Received(1).Create(
            Arg.Is<Job>(j => j.Method.Name == nameof(FeedImportDownloadJob.FreeDownloadAsync) && (Guid)j.Args[0] == decisionId),
            Arg.Any<IState>());
    }
}
