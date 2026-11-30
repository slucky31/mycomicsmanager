using Application.Abstractions.Messaging;
using Application.Interfaces;
using Domain.Books;
using Domain.Libraries;
using Domain.Primitives;

namespace Application.Books.List;

public sealed class GetPagedBooksQueryHandler(
    IBookReadService bookReadService,
    IRepository<Library, Guid> libraryRepository) : IQueryHandler<GetPagedBooksQuery, IPagedList<BookSummaryDto>>
{
    public async Task<Result<IPagedList<BookSummaryDto>>> Handle(GetPagedBooksQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Page <= 0 || request.PageSize <= 0)
        {
            return BooksError.BadRequest;
        }

        var library = await libraryRepository.GetByIdAsync(request.LibraryId);
        if (library is null || library.UserId != request.UserId)
        {
            return LibrariesError.NotFound;
        }

        var pagedList = await bookReadService.GetPagedByLibraryAsync(
            request.LibraryId,
            request.UserId,
            request.Page,
            request.PageSize,
            request.SortOrder,
            request.SearchTerm,
            cancellationToken);

        return Result.Success<IPagedList<BookSummaryDto>>(pagedList);
    }
}
