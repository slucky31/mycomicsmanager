using Application.Abstractions.Messaging;
using Application.Interfaces;
using Domain.Books;
using Domain.Libraries;
using Domain.Primitives;

namespace Application.Books.DeleteReadingDate;

public sealed class DeleteReadingDateCommandHandler(
    IBookRepository bookRepository,
    IUnitOfWork unitOfWork,
    IRepository<Library, Guid> libraryRepository) : ICommandHandler<DeleteReadingDateCommand>
{
    public async Task<Result> Handle(DeleteReadingDateCommand request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var book = await bookRepository.GetByIdAsync(request.BookId);
        if (book is null)
        {
            return BooksError.NotFound;
        }

        var library = await libraryRepository.GetByIdAsync(book.LibraryId);
        if (library is null || library.UserId != request.UserId)
        {
            return BooksError.NotFound;
        }

        book.RemoveReadingDate(request.ReadingDateId);

        bookRepository.Update(book);
        var saveResult = await unitOfWork.SaveChangesAsync(cancellationToken);
        if (saveResult.IsFailure)
        {
            return saveResult.Error!;
        }

        return Result.Success();
    }
}
