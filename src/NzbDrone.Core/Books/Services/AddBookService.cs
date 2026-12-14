using System;
using System.Collections.Generic;
using System.Linq;
using FluentValidation;
using FluentValidation.Results;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.ImportLists.Exclusions;
using NzbDrone.Core.MetadataSource;

namespace NzbDrone.Core.Books
{
    public interface IAddBookService
    {
        Book AddBook(Book book, bool doRefresh = true);
        List<Book> AddBooks(List<Book> books, bool doRefresh = true);
    }

    public class AddBookService : IAddBookService
    {
        private readonly IAuthorService _authorService;
        private readonly IAddAuthorService _addAuthorService;
        private readonly IBookService _bookService;
        private readonly IProvideBookInfo _bookInfo;
        private readonly IImportListExclusionService _importListExclusionService;
        private readonly IEditionService _editionService;
        private readonly Logger _logger;

        public AddBookService(IAuthorService authorService,
                               IAddAuthorService addAuthorService,
                               IBookService bookService,
                               IProvideBookInfo bookInfo,
                               IImportListExclusionService importListExclusionService,
                               IEditionService editionService,
                               Logger logger)
        {
            _authorService = authorService;
            _addAuthorService = addAuthorService;
            _bookService = bookService;
            _bookInfo = bookInfo;
            _importListExclusionService = importListExclusionService;
            _editionService = editionService;
            _logger = logger;
        }

        public Book AddBook(Book book, bool doRefresh = true)
        {
            if (book == null)
            {
                throw new ArgumentNullException(nameof(book));
            }

            _logger.Debug("Adding book {0}", book);

            book = AddSkyhookData(book);

            if (book.AuthorMetadata?.Value == null)
            {
                _logger.Error("Book {0} has no author in the metadata source", book.ForeignBookId);

                throw new ValidationException(new List<ValidationFailure>
                                              {
                                                  new ValidationFailure("ForeignBookId", "The metadata source returned no author for this book", book.ForeignBookId)
                                              });
            }

            // we allow adding extra editions, so check if the book already exists (re-checked after
            // metadata load, since the metadata source may return a different canonical id)
            var dbBook = _bookService.FindById(book.ForeignBookId);
            if (dbBook != null)
            {
                book.UseDbFieldsFrom(dbBook);
            }

            ReuseExistingEditions(book);

            // An existing db book may carry no AddOptions
            book.AddOptions ??= new AddBookOptions();

            // Remove any import list exclusions preventing addition
            _importListExclusionService.Delete(book.ForeignBookId);
            _importListExclusionService.Delete(book.AuthorMetadata.Value.ForeignAuthorId);

            // Note it's a manual addition so it's not deleted on next refresh
            book.AddOptions.AddType = BookAddType.Manual;
            book.Editions.Value.Single(x => x.Monitored).ManualAdd = true;

            // Add the author if necessary: look up by the metadata (canonical) id, then by the requested id
            var dbAuthor = _authorService.FindById(book.AuthorMetadata.Value.ForeignAuthorId);
            var requestedAuthorId = book.Author?.Value?.Metadata?.Value?.ForeignAuthorId;
            if (dbAuthor == null && requestedAuthorId.IsNotNullOrWhiteSpace())
            {
                dbAuthor = _authorService.FindById(requestedAuthorId);
            }

            if (dbAuthor == null)
            {
                var author = book.Author?.Value;
                if (author == null)
                {
                    _logger.Error("Book {0} has no author to add", book.ForeignBookId);

                    throw new ValidationException(new List<ValidationFailure>
                                                  {
                                                      new ValidationFailure("Author", "No author supplied for this book", book.ForeignBookId)
                                                  });
                }

                author.Metadata ??= new AuthorMetadata();
                author.Metadata.Value.ForeignAuthorId = book.AuthorMetadata.Value.ForeignAuthorId;

                dbAuthor = _addAuthorService.AddAuthor(author, false);
            }

            book.Author = dbAuthor;
            book.AuthorMetadataId = dbAuthor.AuthorMetadataId;
            _bookService.AddBook(book, doRefresh);

            return book;
        }

        public List<Book> AddBooks(List<Book> books, bool doRefresh = true)
        {
            var added = DateTime.UtcNow;
            var addedBooks = new List<Book>();

            foreach (var a in books)
            {
                a.Added = added;
                try
                {
                    addedBooks.Add(AddBook(a, doRefresh));
                }
                catch (Exception ex)
                {
                    // Could be a bad id from an import list
                    _logger.Error(ex, "Failed to import id: {0} - {1}", a.ForeignBookId, a.Title);
                }
            }

            return addedBooks;
        }

        private Book AddSkyhookData(Book newBook)
        {
            // Import lists that resolve to a work id only (e.g. the Goodreads-to-Hardcover bridge)
            // don't supply an edition, so the requested edition is optional.
            var editionId = newBook.Editions?.Value?.SingleOrDefault(x => x.Monitored)?.ForeignEditionId;

            Tuple<string, Book, List<AuthorMetadata>> tuple = null;
            try
            {
                tuple = _bookInfo.GetBookInfo(newBook.ForeignBookId);
            }
            catch (BookNotFoundException)
            {
                _logger.Error("Book with Foreign Id {0} was not found, it may have been removed from Goodreads.", newBook.ForeignBookId);

                throw new ValidationException(new List<ValidationFailure>
                                              {
                                                  new ValidationFailure("GoodreadsId", "A book with this ID was not found", newBook.ForeignBookId)
                                              });
            }

            newBook.UseMetadataFrom(tuple.Item2);
            newBook.Added = DateTime.UtcNow;

            var editions = tuple.Item2.Editions?.Value ?? new List<Edition>();
            var selected = SelectEdition(editions, editionId);

            if (selected == null)
            {
                _logger.Error("Book with Foreign Id {0} has no editions in the metadata source", newBook.ForeignBookId);

                throw new ValidationException(new List<ValidationFailure>
                                              {
                                                  new ValidationFailure("ForeignBookId", "The metadata source returned no editions for this book", newBook.ForeignBookId)
                                              });
            }

            if (editionId.IsNotNullOrWhiteSpace() && selected.ForeignEditionId != editionId)
            {
                _logger.Debug("Edition {0} not found for book {1}, using edition {2} instead", editionId, newBook.ForeignBookId, selected.ForeignEditionId);
            }

            newBook.Editions = editions;
            newBook.Editions.Value.ForEach(x => x.Monitored = false);
            selected.Monitored = true;

            var metadata = tuple.Item3?.FirstOrDefault(x => x.ForeignAuthorId == tuple.Item1);
            newBook.AuthorMetadata = metadata;

            return newBook;
        }

        private void ReuseExistingEditions(Book book)
        {
            // Edition ids are unique across the library. If the metadata returns editions that already
            // exist (book re-added, or shared with a book added by an earlier refresh), reuse those rows
            // instead of inserting duplicates.
            foreach (var edition in book.Editions.Value.Where(x => x.Id == 0).ToList())
            {
                var existing = _editionService.GetEditionByForeignEditionId(edition.ForeignEditionId);
                if (existing == null)
                {
                    continue;
                }

                if (book.Id > 0 && existing.BookId != book.Id)
                {
                    _logger.Debug("Edition {0} already belongs to book {1}, not adding it to {2}", edition.ForeignEditionId, existing.BookId, book);
                    book.Editions.Value.Remove(edition);
                    continue;
                }

                var monitored = edition.Monitored;
                edition.UseDbFieldsFrom(existing);
                edition.Monitored = monitored;
            }
        }

        public static Edition SelectEdition(List<Edition> editions, string requestedEditionId)
        {
            if (editions == null || !editions.Any())
            {
                return null;
            }

            if (requestedEditionId.IsNotNullOrWhiteSpace())
            {
                var requested = editions.FirstOrDefault(x => x.ForeignEditionId == requestedEditionId);
                if (requested != null)
                {
                    return requested;
                }
            }

            // Fall back to the edition the metadata source picked, then the most popular one.
            // Prefer an English edition whenever one exists.
            var candidates = EditionLanguagePreference.PreferEnglish(editions);

            return candidates.FirstOrDefault(x => x.Monitored) ??
                   candidates.OrderByDescending(x => x.Ratings?.Popularity ?? 0).First();
        }
    }
}
