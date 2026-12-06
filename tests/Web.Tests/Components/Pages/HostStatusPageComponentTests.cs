using Application.FeedImports.HostStatus;
using AwesomeAssertions;
using Bunit;
using Domain.FeedImports;
using Domain.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using Web.Components.Pages.Admin;
using Web.Services;
using Xunit;

namespace Web.Tests.Components.Pages;

public sealed class HostStatusPageComponentTests
{
    private readonly IFeedImportService _feedImportService = Substitute.For<IFeedImportService>();
    private readonly IHostStatusCheck _hostStatusCheck = Substitute.For<IHostStatusCheck>();
    private readonly IHostCheckSchedule _schedule = Substitute.For<IHostCheckSchedule>();
    private readonly ISnackbar _snackbar = Substitute.For<ISnackbar>();

    public HostStatusPageComponentTests()
    {
        _feedImportService.GetHostStatusOverviewAsync(Arg.Any<CancellationToken>()).Returns(Result.Success(HostStatusOverview.Empty));
        _schedule.GetCheckTimes().Returns(HostCheckTimes.Unknown);
    }

    private (BunitContext Ctx, IRenderedComponent<HostStatusPage> Cut) Render()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.Services.AddMudServices();
        ctx.Services.AddSingleton(_feedImportService);
        ctx.Services.AddSingleton(_hostStatusCheck);
        ctx.Services.AddSingleton(_schedule);
        ctx.Services.AddSingleton(_snackbar);
        ctx.Services.AddSingleton(TimeProvider.System);
        ctx.Services.AddSingleton<ILogger<HostStatusPage>>(NullLogger<HostStatusPage>.Instance);
        return (ctx, ctx.Render<HostStatusPage>());
    }

    [Fact]
    public async Task CheckNowAsync_Should_CheckAtOnce_ShowTheResult_AndReloadThePage()
    {
        _hostStatusCheck.CheckNowAsync(Arg.Any<CancellationToken>()).Returns(Result.Success(new RecordHostStatusesResult(2, ["mega"], 0)));
        var (ctx, cut) = Render();
        await using var _ = ctx;

        await cut.Find("button.hosts-refresh").ClickAsync(new());

        _snackbar.Received(1).Add("Checked: 2 changes · back up: mega.", Severity.Info, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        await _feedImportService.Received(2).GetHostStatusOverviewAsync(Arg.Any<CancellationToken>());
        cut.Find(".hosts-check").TextContent.Should().Contain("Last check");
    }

    [Fact]
    public async Task CheckNowAsync_Should_ShowTheError_WhenDebridLinkCannotBeReached()
    {
        _hostStatusCheck.CheckNowAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Failure<RecordHostStatusesResult>(FeedImportError.DebridLinkUnavailable));
        var (ctx, cut) = Render();
        await using var _ = ctx;

        await cut.Find("button.hosts-refresh").ClickAsync(new());

        _snackbar.Received(1).Add("Debrid-Link could not be reached: the states were not checked.", Severity.Error,
            Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        cut.Find(".hosts-check").TextContent.Should().Contain("Not checked yet");
    }
}
