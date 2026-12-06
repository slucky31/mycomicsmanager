using Application.FeedImports.List;
using Application.Interfaces;
using Domain.FeedImports;
using NSubstitute;

namespace Application.UnitTests.FeedImports;

public class GetPagedFeedImportDecisionsQueryHandlerTests
{
    private static readonly Guid s_userId = Guid.CreateVersion7();
    private static readonly string[] s_trimmedHosts = ["1fichier.com", "katfile.biz"];

    private readonly IFeedImportDecisionReadService _readService;
    private readonly GetPagedFeedImportDecisionsQueryHandler _handler;

    public GetPagedFeedImportDecisionsQueryHandlerTests()
    {
        _readService = Substitute.For<IFeedImportDecisionReadService>();
        _handler = new GetPagedFeedImportDecisionsQueryHandler(_readService);
    }

    public static TheoryData<GetPagedFeedImportDecisionsQuery> InvalidQueries => new()
    {
        new GetPagedFeedImportDecisionsQuery(Guid.Empty, null, null, null, 1, 20),
        new GetPagedFeedImportDecisionsQuery(s_userId, null, null, null, 0, 20),
        new GetPagedFeedImportDecisionsQuery(s_userId, null, null, null, 1, 0),
        new GetPagedFeedImportDecisionsQuery(s_userId, null, null, null, 1, GetPagedFeedImportDecisionsQueryHandler.MaxPageSize + 1),
        new GetPagedFeedImportDecisionsQuery(s_userId, (FeedImportDecisionStatus)999, null, null, 1, 20),
        new GetPagedFeedImportDecisionsQuery(s_userId, null, ["1fichier.com", new string('h', FeedImportConstants.MaxHostLength + 1)], null, 1, 20)
    };

    [Theory]
    [MemberData(nameof(InvalidQueries), DisableDiscoveryEnumeration = true)]
    public async Task Handle_Should_ReturnBadRequest_WhenQueryIsInvalid(GetPagedFeedImportDecisionsQuery query)
    {
        var result = await _handler.Handle(query, TestContext.Current.CancellationToken);

        result.IsFailure.Should().BeTrue();
        result.Error.Should().Be(FeedImportError.BadRequest);
        await _readService.DidNotReceive().GetPagedAsync(Arg.Any<Guid>(), Arg.Any<FeedImportDecisionStatus?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<string?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ForwardTrimmedFilters_WhenQueryIsValid()
    {
        var original = FeedImportDecision.Create(s_userId, 7, "Blacksad - Tomes 1 à 2", "https://planete-bd.org/7", null).Value!;
        var pagedList = Substitute.For<IPagedList<FeedImportDecision>>();
        pagedList.Items.Returns([original, original.CreateSibling(1).Value!]);
        _readService.GetPagedAsync(
                s_userId, FeedImportDecisionStatus.Pending, Arg.Is<IReadOnlyList<string>?>(h => h!.SequenceEqual(s_trimmedHosts)), "blacksad", 2, 20, Arg.Any<CancellationToken>())
            .Returns(pagedList);
        _readService.GetMultiBookEntryIdsAsync(s_userId, Arg.Is<IReadOnlyCollection<long>>(ids => ids.SequenceEqual(new long[] { 7 })), Arg.Any<CancellationToken>())
            .Returns(new HashSet<long> { 7 });

        var result = await _handler.Handle(
            new GetPagedFeedImportDecisionsQuery(s_userId, FeedImportDecisionStatus.Pending, [" 1fichier.com ", " ", "katfile.biz", "1fichier.com"], "  blacksad ", 2, 20),
            TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Decisions.Should().BeSameAs(pagedList);
        result.Value.MultiBookEntryIds.Should().BeEquivalentTo([7L]);
    }
}
