using Application.FeedImports.Arbitrate;
using Application.FeedImports.Delete;
using Application.FeedImports.List;
using Application.FeedImports.Manage;
using AwesomeAssertions;
using Bunit;
using Domain.FeedImports;
using Domain.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using Web.Components.Pages;
using Web.Components.Pages.Dialogs;
using Web.Components.SharedComponents;
using Web.Infrastructure;
using Web.Models;
using Web.Services;
using Xunit;

namespace Web.Tests.Components.Pages;

public sealed class FeedImportsComponentTests
{
    private static FeedImportDecisionPageViewModel CreatePage(params string[] titles)
    {
        var items = titles
            .Select((title, i) => FeedImportDecisionViewModel.From(
                FeedImportDecision.Create(Guid.CreateVersion7(), i + 1, title, $"https://planete-bd.org/{i + 1}", null).Value!))
            .ToList();
        return new FeedImportDecisionPageViewModel(items, items.Count);
    }

    private static async Task<(BunitContext Ctx, IRenderedComponent<FeedImportsPage> Cut, ISnackbar Snackbar)> RenderAsync(
        IFeedImportService service, IDialogService? dialogService = null, FeedImportsStateService? state = null, Action<BunitJSInterop>? setupJs = null)
    {
        var snackbar = Substitute.For<ISnackbar>();
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        setupJs?.Invoke(ctx.JSInterop);
        ctx.Services.AddMudServices();
        ctx.Services.AddSingleton(service);
        ctx.Services.AddSingleton(snackbar);
        ctx.Services.AddSingleton(new FeedImportNotifier());
        ctx.Services.AddScoped<PopupAnchorLocator>();
        ctx.Services.AddSingleton(state ?? new FeedImportsStateService());
        if (dialogService is not null)
        {
            ctx.Services.AddSingleton(dialogService);
        }

        ctx.Render<MudPopoverProvider>();
        var cut = ctx.Render<FeedImportsPage>();
        await Task.Yield();

        return (ctx, cut, snackbar);
    }

    private static IFeedImportService CreateService(bool syncEnabled = true)
    {
        var service = Substitute.For<IFeedImportService>();
        service.IsSyncEnabled.Returns(syncEnabled);
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(CreatePage("Blacksad T3", "Largo Winch T20")));
        service.GetStatusCountsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Result.Success<FeedImportStatusCounts>(new FeedImportStatusCounts(15, 1, 14, 0)));
        service.GetHostOptionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportHostOptions>(FeedImportHostOptions.From(new FeedImportHostCounts(15, [new FeedImportHostCount("1fichier.com", 9)], 6))));
        return service;
    }

    [Fact]
    public async Task LoadServerDataAsync_Should_RenderDecisions_WhenLoadSucceeds()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        cut.Markup.Should().Contain("Largo Winch T20");
        cut.Markup.Should().Contain("Pending");
        cut.Markup.Should().Contain("Sync now");
        await service.Received().GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoadServerDataAsync_Should_ShowSnackbarError_WhenLoadFails()
    {
        var service = CreateService();
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<FeedImportDecisionPageViewModel>(new TError("feed:err", "boom")));

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() =>
            snackbar.Received().Add("Unable to load the import decisions.", Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>()));
        cut.Markup.Should().Contain("No import decisions.");
    }

    [Fact]
    public async Task OnStatusChangedAsync_Should_ReloadWithStatusFilter_WhenStatusSelected()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        cut.FindAll(".feeds-chip").Select(c => c.TextContent.Trim()).Should().Equal("All · 15", "To decide · 1", "Failed · 14", "Downloaded");

        await cut.FindAll(".feeds-chip").Single(c => c.TextContent.Contains("Failed", StringComparison.Ordinal)).ClickAsync(new());

        await service.Received(1).GetDecisionsAsync(FeedImportDecisionStatus.Failed, null, null, 1, 20, Arg.Any<CancellationToken>());
        cut.FindAll(".feeds-chip[aria-pressed='true']").Should().ContainSingle().Which.TextContent.Should().Contain("Failed");
        // The hosts are counted again in that status.
        await service.Received(1).GetHostOptionsAsync(FeedImportDecisionStatus.Failed, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SelectHostAsync_Should_ShowTheDecisionsOfTheHostChosen_AndCountThem()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        cut.Find(".feeds-host").TextContent.Should().Contain("Host: All");

        await cut.Find(".feeds-host").ClickAsync(new());
        cut.FindAll("[role=dialog] .action-sheet-item").Select(i => i.TextContent.Trim()).Should().Equal("All hosts · 15", "1fichier.com · 9", "No link · 6");
        await cut.Find("[role=dialog] .action-sheet-item:contains('1fichier.com')").ClickAsync(new());

        await service.Received(1).GetDecisionsAsync(null, "1fichier.com", null, 1, 20, Arg.Any<CancellationToken>());
        await service.Received(1).GetStatusCountsAsync("1fichier.com", Arg.Any<CancellationToken>());
        cut.FindAll("[role=dialog]").Should().BeEmpty();
        cut.Find(".feeds-host.active").TextContent.Should().Contain("Host: 1fichier.com");

        await cut.Find("button[aria-label='Show every host']").ClickAsync(new());

        await service.Received(2).GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>());
        cut.FindAll(".feeds-host.active").Should().BeEmpty();
        cut.FindAll("button[aria-label='Show every host']").Should().BeEmpty();
    }

    [Fact]
    public async Task SelectHostAsync_Should_ReloadNothing_WhenTheHostIsAlreadyChosen()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.Find(".feeds-host").ClickAsync(new());
        await cut.Find("[role=dialog] .action-sheet-item:contains('All hosts')").ClickAsync(new());

        await service.Received(1).GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        cut.FindAll("[role=dialog]").Should().BeEmpty();
    }

    [Fact]
    public async Task LoadCountsAsync_Should_ShowSnackbarError_WhenTheHostsCannotBeCounted()
    {
        var service = CreateService();
        service.GetHostOptionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<FeedImportHostOptions>(new TError("feed:err", "boom")));

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() =>
            snackbar.Received(1).Add("Unable to count the import decisions.", Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>()));
        await cut.Find(".feeds-host").ClickAsync(new());
        cut.FindAll("[role=dialog] .action-sheet-item").Select(i => i.TextContent.Trim()).Should().Equal("All hosts");
    }

    [Fact]
    public async Task ToggleDetail_Should_ShowHistory_WhenExpandButtonClicked()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        cut.Markup.Should().NotContain("History");

        await cut.FindAll(".feed-card-main")[0].ClickAsync(new());

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("History"));
        cut.Markup.Should().Contain(FeedImportDecision.CreatedReason);
        cut.FindAll(".feed-card-main[aria-expanded='true']").Should().ContainSingle();

        await cut.FindAll(".feed-card-main")[0].ClickAsync(new());

        cut.Markup.Should().NotContain("History");
    }

    [Fact]
    public async Task SyncNowAsync_Should_TriggerSyncAndReload_WhenButtonClicked()
    {
        var service = CreateService();
        service.TriggerSync().Returns(Result.Success());

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.InvokeAsync(() => cut.Instance.SyncNowAsync());

        service.Received(1).TriggerSync();
        snackbar.Received(1).Add(Arg.Is<string>(m => m.StartsWith("Sync started", StringComparison.Ordinal)), Severity.Info, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        await service.Received(2).GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Render_Should_HideSyncButtonAndShowInfo_WhenSyncIsDisabled()
    {
        var service = CreateService(syncEnabled: false);

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        cut.Markup.Should().NotContain("Sync now");
        cut.Markup.Should().Contain("Miniflux sync is turned off");
    }

    private static FeedImportDecisionViewModel CreateProbableDuplicate()
    {
        var decision = FeedImportDecision.Create(Guid.CreateVersion7(), 99, "Blacksad - Tome 3", "https://planete-bd.org/99", null).Value!;
        decision.RequestArbitration(FeedImportArbitrationKind.ProbableDuplicate,
            [new DownloadCandidate("Blacksad T03", null, null, [new DownloadMirror("https://1fichier.com/?a", "1fichier.com")])],
            new ParsedComicTitle("Blacksad", null, 3), Guid.CreateVersion7(), "Doublon probable", FeedImportDecidedBy.Auto);
        return FeedImportDecisionViewModel.From(decision);
    }

    [Fact]
    public async Task ResolveAsync_Should_SendNotDuplicateAndReload_WhenUserRejectsProbableDuplicate()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(new FeedImportDecisionPageViewModel([decision], 1)));
        service.ResolveArbitrationAsync(decision.Id, FeedImportArbitrationAction.NotDuplicate, null, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad - Tome 3"));
        // The arbitration is on the card itself, without opening the detail.
        cut.Markup.Should().Contain("Not a duplicate");
        cut.FindAll(".feed-card-detail").Should().BeEmpty();

        var button = cut.FindAll("button").First(b => b.TextContent.Contains("Not a duplicate", StringComparison.Ordinal));
        await button.ClickAsync(new());

        await service.Received(1).ResolveArbitrationAsync(decision.Id, FeedImportArbitrationAction.NotDuplicate, null, Arg.Any<CancellationToken>());
        snackbar.Received(1).Add("Decision updated.", Severity.Success, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        await service.Received(2).GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DisposeAsync_Should_KeepTheFeedsAsLeft_WhenTheExistingBookIsOpened()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(new FeedImportDecisionPageViewModel([decision], 1)));
        var state = new FeedImportsStateService();

        var (ctx, cut, _) = await RenderAsync(service, state: state);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad - Tome 3"));
        await cut.InvokeAsync(() => cut.Instance.SelectFilterAsync(FeedImportFilter.ToDecide));
        var link = cut.FindAll("a.feed-link").Single();
        await link.ClickAsync(new());
        await ctx.DisposeAsync();

        link.GetAttribute("href").Should().Be($"/books/{decision.MatchedBookId}?from=%2Ffeed-imports");
        state.Load().Should().Be(new FeedImportsPageState(FeedImportFilter.ToDecide, null, null, 1, null, decision.Id));
    }

    [Fact]
    public async Task OnInitializedAsync_Should_ReopenTheFeedsAsLeft_AndBringTheCardBackOnScreen()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(new FeedImportDecisionPageViewModel([decision], 30)));
        var state = new FeedImportsStateService();
        state.Save(new FeedImportsPageState(FeedImportFilter.ToDecide, "1fichier.com", "Blacksad", 2, decision.Id, null));

        var (ctx, cut, _) = await RenderAsync(service, state: state);
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() => cut.FindAll(".feeds-panel .feed-detail").Should().ContainSingle());
        await service.Received(1).GetDecisionsAsync(FeedImportDecisionStatus.AwaitingArbitration, "1fichier.com", "Blacksad", 1, 20, Arg.Any<CancellationToken>());
        await service.Received(1).GetDecisionsAsync(FeedImportDecisionStatus.AwaitingArbitration, "1fichier.com", "Blacksad", 2, 20, Arg.Any<CancellationToken>());
        cut.Find($"#{FeedImportsPage.CardId(decision.Id)}").ClassList.Should().Contain("selected");
        await cut.WaitForAssertionAsync(() => ctx.JSInterop.VerifyInvoke("scrollToCard").Arguments.Should().Equal(FeedImportsPage.CardId(decision.Id)));
    }

    [Fact]
    public async Task OnInitializedAsync_Should_LeaveTheScrollAlone_WhenTheCardLeftIsNoLongerListed()
    {
        var service = CreateService();
        var state = new FeedImportsStateService();
        state.Save(new FeedImportsPageState(FeedImportFilter.All, null, null, 1, null, Guid.CreateVersion7()));

        var (ctx, cut, _) = await RenderAsync(service, state: state);
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        cut.Render();
        ctx.JSInterop.Invocations.Should().NotContain(i => i.Identifier == "scrollToCard");
    }

    [Fact]
    public async Task OnAfterRenderAsync_Should_KeepThePage_WhenTheCardCannotBeBroughtBackOnScreen()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(new FeedImportDecisionPageViewModel([decision], 1)));
        var state = new FeedImportsStateService();
        state.Save(new FeedImportsPageState(FeedImportFilter.All, null, null, 1, null, decision.Id));
        var ctx = new BunitContext();
        await using var _ = ctx;
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupModule(AppVersion.Versioned("./js/feedImports.js"))
            .SetupVoid("scrollToCard", FeedImportsPage.CardId(decision.Id)).SetException(new JSException("No card"));
        ctx.Services.AddMudServices();
        ctx.Services.AddSingleton(service);
        ctx.Services.AddSingleton(Substitute.For<ISnackbar>());
        ctx.Services.AddSingleton(new FeedImportNotifier());
        ctx.Services.AddScoped<PopupAnchorLocator>();
        ctx.Services.AddSingleton(state);

        var cut = ctx.Render<FeedImportsPage>();

        await cut.WaitForAssertionAsync(() => ctx.JSInterop.Invocations.Should().ContainSingle(i => i.Identifier == "scrollToCard"));
        cut.Render();
        cut.Markup.Should().Contain("Blacksad - Tome 3");
        ctx.JSInterop.Invocations.Should().ContainSingle(i => i.Identifier == "scrollToCard");
    }

    [Fact]
    public async Task ResolveAsync_Should_ShowError_WhenResolutionFails()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.ResolveArbitrationAsync(decision.Id, FeedImportArbitrationAction.ConfirmDuplicate, null, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(FeedImportError.InvalidStatusTransition));

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;

        await cut.InvokeAsync(() => cut.Instance.ResolveAsync(decision.Id, FeedImportArbitrationAction.ConfirmDuplicate, null));

        snackbar.Received(1).Add(FeedImportError.InvalidStatusTransition.Description!, Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    private static async Task<(BunitContext Ctx, IRenderedComponent<FeedImportsPage> Cut, ISnackbar Snackbar)> RenderExpandedAsync(
        IFeedImportService service, FeedImportDecisionViewModel decision)
    {
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(new FeedImportDecisionPageViewModel([decision], 1)));
        var (ctx, cut, snackbar) = await RenderAsync(service);
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain(decision.EntryTitle));
        await cut.FindAll(".feed-card-main")[0].ClickAsync(new());
        return (ctx, cut, snackbar);
    }

    // Opens the first decision and deletes it from the detail panel.
    private static async Task DeleteFirstAsync(IRenderedComponent<FeedImportsPage> cut)
    {
        await cut.FindAll(".feed-card-main")[0].ClickAsync(new());
        await cut.Find("button[aria-label='Delete this item']").ClickAsync(new());
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<FeedImportsPage> cut, string text) =>
        cut.FindAll("button").First(b => b.TextContent.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task ApplyActionAsync_Should_ForceDownload_WhenUserOverridesProbableDuplicate()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.ApplyActionAsync(decision.Id, FeedImportDecisionAction.ForceDownload, Arg.Any<CancellationToken>()).Returns(Result.Success());

        var (ctx, cut, snackbar) = await RenderExpandedAsync(service, decision);
        await using var _ = ctx;
        cut.Markup.Should().Contain("Ignore");
        cut.Markup.Should().NotContain("Retry");

        await Button(cut, "Force download").ClickAsync(new());

        await service.Received(1).ApplyActionAsync(decision.Id, FeedImportDecisionAction.ForceDownload, Arg.Any<CancellationToken>());
        snackbar.Received(1).Add("Decision updated.", Severity.Success, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    [Fact]
    public async Task SaveCorrectionAsync_Should_SendPrefilledAndEditedValues()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.CorrectAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(Result.Success());

        var (ctx, cut, _) = await RenderExpandedAsync(service, decision);
        await using var _ = ctx;
        await Button(cut, "Fix series / volume").ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Fix the title parsing"));
        await cut.FindAll("input")
            .First(i => i.GetAttribute("value") == "3")
            .ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "4" });
        await Button(cut, "Save").ClickAsync(new());

        await service.Received(1).CorrectAsync(decision.Id, "Blacksad", null, 4, Arg.Any<CancellationToken>());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().NotContain("Fix the title parsing"));
    }

    [Fact]
    public async Task ApplyActionAsync_Should_ShowError_WhenActionFails()
    {
        var service = CreateService();
        service.ApplyActionAsync(Arg.Any<Guid>(), FeedImportDecisionAction.Retry, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(FeedImportError.InvalidStatusTransition));

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;

        await cut.InvokeAsync(() => cut.Instance.ApplyActionAsync(Guid.CreateVersion7(), FeedImportDecisionAction.Retry));

        snackbar.Received(1).Add(FeedImportError.InvalidStatusTransition.Description!, Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    private static IDialogService CreateDialogService(bool confirmed)
    {
        var dialogReference = Substitute.For<IDialogReference>();
        dialogReference.Result.Returns(confirmed ? DialogResult.Ok(true) : DialogResult.Cancel());
        var dialogService = Substitute.For<IDialogService>();
        dialogService.ShowAsync<ConfirmationDialog>(Arg.Any<string>(), Arg.Any<DialogParameters>(), Arg.Any<DialogOptions>())
            .Returns(dialogReference);
        return dialogService;
    }

    [Fact]
    public async Task DeleteAsync_Should_DeleteDecisionAndReload_WhenUserConfirms()
    {
        var service = CreateService();
        service.DeleteAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(Result.Success<int>(1));

        var (ctx, cut, snackbar) = await RenderAsync(service, CreateDialogService(confirmed: true));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await DeleteFirstAsync(cut);

        await service.Received(1).DeleteAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1), Arg.Any<CancellationToken>());
        snackbar.Received(1).Add("1 decision(s) deleted.", Severity.Success, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        await service.Received(2).GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAsync_Should_NotDelete_WhenUserCancels()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service, CreateDialogService(confirmed: false));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await DeleteFirstAsync(cut);

        await service.DidNotReceiveWithAnyArgs().DeleteAsync(default!, Xunit.TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DeleteAsync_Should_ShowError_WhenDeletionFails()
    {
        var service = CreateService();
        service.DeleteAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<int>(FeedImportError.DeleteInProgress));

        var (ctx, cut, snackbar) = await RenderAsync(service, CreateDialogService(confirmed: true));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await DeleteFirstAsync(cut);

        snackbar.Received(1).Add(FeedImportError.DeleteInProgress.Description!, Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    [Fact]
    public async Task DeleteSelectedAsync_Should_DeleteCheckedDecisions()
    {
        var service = CreateService();
        service.DeleteAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(Result.Success<int>(1));

        var (ctx, cut, snackbar) = await RenderAsync(service, CreateDialogService(confirmed: true));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.InvokeAsync(() => cut.Instance.StartSelecting());
        cut.Render();
        await cut.FindAll(".feed-card-check")[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        await cut.WaitForAssertionAsync(() => cut.Find(".feeds-selection").TextContent.Should().Contain("1 selected"));
        await cut.FindAll(".feeds-selection button").First(b => b.TextContent.Contains("Delete", StringComparison.Ordinal)).ClickAsync(new());

        await service.Received(1).DeleteAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1), Arg.Any<CancellationToken>());
        snackbar.Received(1).Add("1 decision(s) deleted.", Severity.Success, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    [Theory]
    [InlineData(0, "2 decision(s) deleted.", Severity.Success)]
    [InlineData(1, "2 decision(s) deleted, 1 kept (import running or failed).", Severity.Info)]
    public async Task DeleteDownloadedAsync_Should_DeleteAndReport_WhenUserConfirms(int kept, string message, Severity severity)
    {
        var service = CreateService();
        service.DeleteDownloadedAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Success<DeleteDownloadedFeedImportDecisionsResult>(new DeleteDownloadedFeedImportDecisionsResult(2, kept)));

        var (ctx, cut, snackbar) = await RenderAsync(service, CreateDialogService(confirmed: true));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.InvokeAsync(() => cut.Instance.DeleteDownloadedAsync());

        await service.Received(1).DeleteDownloadedAsync(Arg.Any<CancellationToken>());
        snackbar.Received(1).Add(message, severity, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        await service.Received(2).GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(3, false)]
    public async Task ClearSuccessfulButton_Should_BeDisabled_WhenNothingIsDownloaded(int downloaded, bool disabled)
    {
        var service = CreateService();
        service.GetStatusCountsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportStatusCounts>(new FeedImportStatusCounts(15, 1, 11, downloaded)));

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.WaitForAssertionAsync(() =>
            cut.Find("button[aria-label='Clear successful items']").HasAttribute("disabled").Should().Be(disabled));
    }

    [Fact]
    public async Task DeleteDownloadedAsync_Should_NotDelete_WhenUserCancels()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service, CreateDialogService(confirmed: false));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.InvokeAsync(() => cut.Instance.DeleteDownloadedAsync());

        await service.DidNotReceiveWithAnyArgs().DeleteDownloadedAsync(Xunit.TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DeleteDownloadedAsync_Should_ShowError_WhenDeletionFails()
    {
        var service = CreateService();
        service.DeleteDownloadedAsync(Arg.Any<CancellationToken>())
            .Returns(Result.Failure<DeleteDownloadedFeedImportDecisionsResult>(FeedImportError.BadRequest));

        var (ctx, cut, snackbar) = await RenderAsync(service, CreateDialogService(confirmed: true));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.InvokeAsync(() => cut.Instance.DeleteDownloadedAsync());

        snackbar.Received(1).Add(FeedImportError.BadRequest.Description!, Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    private static FeedImportDecisionPageViewModel CreateFullPage(string prefix, int totalCount) =>
        CreatePage([.. Enumerable.Range(1, 20).Select(i => $"{prefix} {i}")]) with { TotalCount = totalCount };

    [Fact]
    public async Task LoadMoreAsync_Should_AppendTheNextPage_WhenTheEndOfTheListIsReached()
    {
        var service = CreateService();
        var first = CreatePage("Blacksad T3");
        var second = CreatePage("Largo Winch T20");
        service.GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(first with { TotalCount = 2 }));
        service.GetDecisionsAsync(null, null, null, 2, 20, Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(second with { TotalCount = 2 }));

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.FindComponents<InfiniteScrollSentinel>().Should().ContainSingle());

        await cut.InvokeAsync(() => cut.FindComponent<InfiniteScrollSentinel>().Instance.LoadMoreAsync());

        await cut.WaitForAssertionAsync(() => cut.FindAll(".feed-card-title").Select(t => t.TextContent).Should().Equal("Blacksad T3", "Largo Winch T20"));
        cut.FindComponents<InfiniteScrollSentinel>().Should().BeEmpty();
    }

    [Fact]
    public async Task LoadMoreAsync_Should_AskForTheNextPageOnce_WhileItIsLoading()
    {
        var service = CreateService();
        var nextPage = new TaskCompletionSource<Result<FeedImportDecisionPageViewModel>>();
        service.GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(CreatePage("Blacksad T3") with { TotalCount = 2 }));
        service.GetDecisionsAsync(null, null, null, 2, 20, Arg.Any<CancellationToken>()).Returns(nextPage.Task);

        var (ctx, cut, _) = await RenderAsync(service);
        try
        {
            await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
            var sentinel = cut.FindComponent<InfiniteScrollSentinel>().Instance;

            var loading = cut.InvokeAsync(sentinel.LoadMoreAsync);
            await cut.InvokeAsync(sentinel.LoadMoreAsync);
            nextPage.SetResult(Result.Success<FeedImportDecisionPageViewModel>(CreatePage("Largo Winch T20") with { TotalCount = 2 }));
            await loading;

            await service.Received(1).GetDecisionsAsync(null, null, null, 2, 20, Arg.Any<CancellationToken>());
            await cut.WaitForAssertionAsync(() => cut.FindAll(".feed-card-title").Should().HaveCount(2));
        }
        finally
        {
            await ctx.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeleteAsync_Should_LoadAgainThePagesShown_WhenTheListWasScrolled()
    {
        var service = CreateService();
        var refreshed = CreateFullPage("Tome", 20);
        service.GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>()).Returns(
            Result.Success<FeedImportDecisionPageViewModel>(CreateFullPage("Tome", 21)),
            Result.Success<FeedImportDecisionPageViewModel>(refreshed));
        service.GetDecisionsAsync(null, null, null, 2, 20, Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(CreatePage("Largo Winch T20") with { TotalCount = 21 }));
        service.DeleteAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(Result.Success<int>(1));

        var (ctx, cut, _) = await RenderAsync(service, CreateDialogService(confirmed: true));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Tome 1"));
        await cut.InvokeAsync(() => cut.FindComponent<InfiniteScrollSentinel>().Instance.LoadMoreAsync());
        await cut.WaitForAssertionAsync(() => cut.FindAll(".feed-card-title").Should().HaveCount(21));

        await DeleteFirstAsync(cut);

        // The page after the first one is not asked again: the 20 decisions left fit in it.
        await cut.WaitForAssertionAsync(() => cut.FindAll(".feed-card-title").Should().HaveCount(20));
        await service.Received(2).GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>());
        await service.Received(1).GetDecisionsAsync(null, null, null, 2, 20, Arg.Any<CancellationToken>());
        cut.FindComponents<InfiniteScrollSentinel>().Should().BeEmpty();
    }

    [Fact]
    public async Task ApplyActionAsync_Should_KeepTheDecisionsShownAndShowAnError_WhenTheReloadFails()
    {
        var service = CreateService();
        service.GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>()).Returns(
            Result.Success<FeedImportDecisionPageViewModel>(CreatePage("Blacksad T3", "Largo Winch T20")),
            Result.Failure<FeedImportDecisionPageViewModel>(new TError("feed:err", "boom")));
        service.ApplyActionAsync(Arg.Any<Guid>(), FeedImportDecisionAction.Ignore, Arg.Any<CancellationToken>()).Returns(Result.Success());

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.InvokeAsync(() => cut.Instance.ApplyActionAsync(Guid.CreateVersion7(), FeedImportDecisionAction.Ignore));

        snackbar.Received(1).Add("Unable to load the import decisions.", Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        cut.FindAll(".feed-card-title").Select(t => t.TextContent).Should().Equal("Blacksad T3", "Largo Winch T20");
    }

    [Fact]
    public async Task LoadCountsAsync_Should_ShowSnackbarError_WhenCountFails()
    {
        var service = CreateService();
        service.GetStatusCountsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Result.Failure<FeedImportStatusCounts>(new TError("feed:err", "boom")));

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() =>
            snackbar.Received().Add("Unable to count the import decisions.", Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>()));
        cut.FindAll(".feeds-chip").Select(c => c.TextContent.Trim()).Should().Equal("All", "To decide", "Failed", "Downloaded");
    }

    [Fact]
    public async Task ReloadAsync_Should_LoadCountsAfterThePage_WhenPageIsStillLoading()
    {
        var service = CreateService();
        var pendingPage = new TaskCompletionSource<Result<FeedImportDecisionPageViewModel>>();
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(pendingPage.Task);

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;

        await service.DidNotReceive().GetStatusCountsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());

        await cut.InvokeAsync(() => pendingPage.SetResult(Result.Success<FeedImportDecisionPageViewModel>(CreatePage("Blacksad T3"))));

        await cut.WaitForAssertionAsync(() => service.Received(1).GetStatusCountsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>()));
        cut.Markup.Should().Contain("Blacksad T3");
    }

    [Fact]
    public async Task OnSearchChangedAsync_Should_ReloadWithTheTerm_WhenUserTypesInTheOpenedSearch()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        cut.FindAll(".feeds-search.open").Should().BeEmpty();

        await cut.Find("button[aria-label='Search']").ClickAsync(new());
        await cut.Find(".feeds-search.open input").InputAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "  largo " });

        await cut.WaitForAssertionAsync(async () =>
            await service.Received(1).GetDecisionsAsync(null, null, "largo", 1, 20, Arg.Any<CancellationToken>()), TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task SyncNowAsync_Should_ShowError_WhenSyncCannotStart()
    {
        var service = CreateService();
        service.TriggerSync().Returns(Result.Failure(FeedImportError.BadRequest));

        var (ctx, cut, snackbar) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.Find("button[aria-label='Sync now']").ClickAsync(new());

        snackbar.Received(1).Add(FeedImportError.BadRequest.Description!, Severity.Error, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    [Fact]
    public async Task SelectFilterAsync_Should_CloseTheDetail_WhenTheDecisionIsNoLongerListed()
    {
        var service = CreateService();
        service.GetDecisionsAsync(FeedImportDecisionStatus.Failed, Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(CreatePage("Thorgal T1")));

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        await cut.FindAll(".feed-card-main")[0].ClickAsync(new());
        cut.FindAll(".feeds-panel .feed-detail").Should().ContainSingle();

        await cut.InvokeAsync(() => cut.Instance.SelectFilterAsync(FeedImportFilter.All));
        await cut.FindAll(".feeds-chip").Single(c => c.TextContent.Contains("Failed", StringComparison.Ordinal)).ClickAsync(new());

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Thorgal T1"));
        cut.FindAll(".feeds-panel .feed-detail").Should().BeEmpty();
        cut.Markup.Should().Contain("Select an article to see its details.");
        await service.Received(1).GetDecisionsAsync(null, null, null, 1, 20, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSelectedAsync_Should_ReportTheDecisionsNotDeleted_AndLeaveTheSelection()
    {
        var service = CreateService();
        service.DeleteAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(Result.Success<int>(1));

        var (ctx, cut, snackbar) = await RenderAsync(service, CreateDialogService(confirmed: true));
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));

        await cut.InvokeAsync(() => cut.Instance.StartSelecting());
        cut.Render();
        await cut.FindAll(".feed-card-check")[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        await cut.FindAll(".feed-card-check")[1].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        await cut.FindAll(".feeds-selection button").First(b => b.TextContent.Contains("Delete", StringComparison.Ordinal)).ClickAsync(new());

        await service.Received(1).DeleteAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2), Arg.Any<CancellationToken>());
        snackbar.Received(1).Add("1 decision(s) deleted, 1 not deleted (download or import in progress).", Severity.Warning, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
        cut.FindAll(".feeds-selection").Should().BeEmpty();
    }

    [Fact]
    public async Task StopSelecting_Should_HideTheCheckboxes_WhenSelectionIsCancelled()
    {
        var service = CreateService();

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        await cut.InvokeAsync(() => cut.Instance.StartSelecting());
        cut.Render();
        await cut.FindAll(".feed-card-check")[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        await cut.FindAll(".feed-card-check")[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = false });
        cut.Find(".feeds-selection").TextContent.Should().Contain("0 selected");

        await cut.FindAll(".feeds-selection button").First(b => b.TextContent.Contains("Cancel", StringComparison.Ordinal)).ClickAsync(new());

        cut.FindAll(".feed-card-check").Should().BeEmpty();
    }

    [Fact]
    public async Task CancelCorrection_Should_CloseTheForm()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();

        var (ctx, cut, _) = await RenderExpandedAsync(service, decision);
        await using var _ = ctx;
        await Button(cut, "Fix series / volume").ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Fix the title parsing"));

        await cut.FindAll(".feed-correction button").First(b => b.TextContent.Contains("Cancel", StringComparison.Ordinal)).ClickAsync(new());

        cut.Markup.Should().NotContain("Fix the title parsing");
        await service.DidNotReceiveWithAnyArgs().CorrectAsync(default, default!, default, default, Xunit.TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ResolveAsync_Should_KeepTheChosenLink_WhenLinksAreAmbiguous()
    {
        var entry = FeedImportDecision.Create(Guid.CreateVersion7(), 98, "Blacksad - Tome 3", "https://planete-bd.org/98", null).Value!;
        var candidate = new DownloadCandidate("Blacksad T03", "Blacksad T03.cbz", 52_428_800, [new DownloadMirror("https://1fichier.com/?a", "1fichier.com")]);
        entry.RequestArbitration(FeedImportArbitrationKind.AmbiguousLinks, [candidate, candidate with { Label = "Autre" }],
            new ParsedComicTitle("Blacksad", null, 3), null, "Ambigu", FeedImportDecidedBy.Auto);
        var decision = FeedImportDecisionViewModel.From(entry);
        var service = CreateService();
        service.ResolveArbitrationAsync(decision.Id, Arg.Any<FeedImportArbitrationAction>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(new FeedImportDecisionPageViewModel([decision], 1)));

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad - Tome 3"));
        await Button(cut, "Choose the file").ClickAsync(new());
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Keep this link"));

        await cut.FindAll("button").Where(b => b.TextContent.Contains("Keep this link", StringComparison.Ordinal)).ElementAt(1).ClickAsync(new());

        await service.Received(1).ResolveArbitrationAsync(decision.Id, FeedImportArbitrationAction.KeepCandidate, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Detail_Should_ShowACopyButtonNextToEachLink_AndWatchItsClicks()
    {
        var decision = CreateProbableDuplicate();
        var service = CreateService();
        service.GetDecisionsAsync(Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success<FeedImportDecisionPageViewModel>(new FeedImportDecisionPageViewModel([decision], 1)));

        var (ctx, cut, _) = await RenderAsync(service);
        await using var _ = ctx;
        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad - Tome 3"));
        await cut.FindAll(".feed-card-main")[0].ClickAsync(new());

        var button = cut.Find(".feed-mirror-item button[aria-label='Copy the link']");
        button.GetAttribute("data-copy-link").Should().Be("https://1fichier.com/?a");
        ctx.JSInterop.VerifyInvoke("watchCopyLinks").Arguments.Should().ContainSingle()
            .Which.Should().BeOfType<DotNetObjectReference<FeedImportsPage>>();
    }

    [Theory]
    [InlineData(true, "Link copied.", Severity.Success)]
    [InlineData(false, "Unable to copy the link.", Severity.Error)]
    public async Task OnLinkCopied_Should_SayWhetherTheLinkWasCopied(bool copied, string message, Severity severity)
    {
        var (ctx, cut, snackbar) = await RenderAsync(CreateService());
        await using var _ = ctx;

        await cut.InvokeAsync(() => cut.Instance.OnLinkCopied(copied));

        snackbar.Received(1).Add(message, severity, Arg.Any<Action<SnackbarOptions>>(), Arg.Any<string>());
    }

    [Fact]
    public async Task DisposeAsync_Should_StopWatchingTheCopyButtons()
    {
        var (ctx, cut, _) = await RenderAsync(CreateService());
        await cut.WaitForAssertionAsync(() => ctx.JSInterop.VerifyInvoke("watchCopyLinks"));

        await ctx.DisposeAsync();

        ctx.JSInterop.VerifyInvoke("unwatchCopyLinks");
    }

    [Fact]
    public async Task OnAfterRenderAsync_Should_KeepThePage_WhenTheCopyButtonsCannotBeWatched()
    {
        var (ctx, cut, _) = await RenderAsync(CreateService(), setupJs: js => js.SetupModule(AppVersion.Versioned("./js/feedImports.js"))
            .SetupVoid("watchCopyLinks", _ => true).SetException(new JSException("No clipboard")));
        await using var _ = ctx;

        await cut.WaitForAssertionAsync(() => cut.Markup.Should().Contain("Blacksad T3"));
        ctx.JSInterop.Invocations.Should().ContainSingle(i => i.Identifier == "watchCopyLinks");
    }
}
