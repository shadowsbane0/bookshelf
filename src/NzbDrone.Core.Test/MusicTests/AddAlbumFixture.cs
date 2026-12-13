using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using FluentValidation;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Exceptions;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MusicTests
{
    [TestFixture]
    public class AddBookFixture : CoreTest<AddBookService>
    {
        private Author _fakeAuthor;
        private Book _fakeBook;

        [SetUp]
        public void Setup()
        {
            _fakeAuthor = Builder<Author>
                .CreateNew()
                .With(s => s.Path = null)
                .With(s => s.Metadata = Builder<AuthorMetadata>.CreateNew().Build())
                .Build();
        }

        private void GivenValidBook(string bookId, string editionId)
        {
            _fakeBook = Builder<Book>
                .CreateNew()
                .With(x => x.Editions = Builder<Edition>
                      .CreateListOfSize(1)
                      .TheFirst(1)
                      .With(e => e.ForeignEditionId = editionId)
                      .With(e => e.Monitored = true)
                      .BuildList())
                .Build();

            Mocker.GetMock<IProvideBookInfo>()
                .Setup(s => s.GetBookInfo(bookId))
                .Returns(Tuple.Create(_fakeAuthor.Metadata.Value.ForeignAuthorId,
                                      _fakeBook,
                                      new List<AuthorMetadata> { _fakeAuthor.Metadata.Value }));

            Mocker.GetMock<IAddAuthorService>()
                .Setup(s => s.AddAuthor(It.IsAny<Author>(), It.IsAny<bool>()))
                .Returns(_fakeAuthor);
        }

        private void GivenValidPath()
        {
            Mocker.GetMock<IBuildFileNames>()
                  .Setup(s => s.GetAuthorFolder(It.IsAny<Author>(), null))
                  .Returns<Author, NamingConfig>((c, n) => c.Name);
        }

        private Book BookToAdd(string editionId, string bookId, string authorId)
        {
            return new Book
            {
                ForeignBookId = bookId,
                Editions = new List<Edition>
                {
                    new Edition
                    {
                        ForeignEditionId = editionId,
                        Monitored = true
                    }
                },
                AuthorMetadata = new AuthorMetadata
                {
                    ForeignAuthorId = authorId
                }
            };
        }

        [Test]
        public void should_be_able_to_add_a_book_without_passing_in_name()
        {
            var newBook = BookToAdd("edition", "book", "author");

            GivenValidBook("book", "edition");
            GivenValidPath();

            var book = Subject.AddBook(newBook);

            book.Title.Should().Be(_fakeBook.Title);
        }

        [Test]
        public void should_throw_if_book_cannot_be_found()
        {
            var newBook = BookToAdd("edition", "book", "author");

            Mocker.GetMock<IProvideBookInfo>()
                  .Setup(s => s.GetBookInfo("book"))
                  .Throws(new BookNotFoundException("edition"));

            Assert.Throws<ValidationException>(() => Subject.AddBook(newBook));

            ExceptionVerification.ExpectedErrors(1);
        }

        private void GivenBookWithEditions(string bookId, List<Edition> editions)
        {
            _fakeBook = Builder<Book>
                .CreateNew()
                .With(x => x.Editions = editions)
                .Build();

            Mocker.GetMock<IProvideBookInfo>()
                .Setup(s => s.GetBookInfo(bookId))
                .Returns(Tuple.Create(_fakeAuthor.Metadata.Value.ForeignAuthorId,
                                      _fakeBook,
                                      new List<AuthorMetadata> { _fakeAuthor.Metadata.Value }));

            Mocker.GetMock<IAddAuthorService>()
                .Setup(s => s.AddAuthor(It.IsAny<Author>(), It.IsAny<bool>()))
                .Returns(_fakeAuthor);
        }

        private static Edition MakeEdition(string id, bool monitored, decimal rating, int votes)
        {
            return new Edition
            {
                ForeignEditionId = id,
                Monitored = monitored,
                Ratings = new Ratings { Value = rating, Votes = votes }
            };
        }

        private Book WorkOnlyBookToAdd(string bookId, string authorId)
        {
            return new Book
            {
                ForeignBookId = bookId,
                Editions = new List<Edition>(),
                AuthorMetadata = new AuthorMetadata
                {
                    ForeignAuthorId = authorId
                }
            };
        }

        [Test]
        public void should_add_work_only_book_using_metadata_selected_edition()
        {
            GivenBookWithEditions("book", new List<Edition> { MakeEdition("e1", false, 4, 10), MakeEdition("e2", true, 3, 5) });
            GivenValidPath();

            var book = Subject.AddBook(WorkOnlyBookToAdd("book", "author"));

            book.Editions.Value.Single(x => x.Monitored).ForeignEditionId.Should().Be("e2");
            book.Editions.Value.Single(x => x.Monitored).ManualAdd.Should().BeTrue();
        }

        [Test]
        public void should_add_work_only_book_using_most_popular_edition_when_none_selected()
        {
            GivenBookWithEditions("book", new List<Edition> { MakeEdition("e1", false, 4, 10), MakeEdition("e2", false, 4, 500) });
            GivenValidPath();

            var book = Subject.AddBook(WorkOnlyBookToAdd("book", "author"));

            book.Editions.Value.Single(x => x.Monitored).ForeignEditionId.Should().Be("e2");
        }

        [Test]
        public void should_fall_back_when_requested_edition_is_not_in_metadata()
        {
            GivenBookWithEditions("book", new List<Edition> { MakeEdition("e1", true, 4, 10), MakeEdition("e2", false, 4, 500) });
            GivenValidPath();

            var book = Subject.AddBook(BookToAdd("missing", "book", "author"));

            book.Editions.Value.Single(x => x.Monitored).ForeignEditionId.Should().Be("e1");
        }

        [Test]
        public void should_keep_requested_edition_when_present()
        {
            GivenBookWithEditions("book", new List<Edition> { MakeEdition("e1", true, 4, 10), MakeEdition("e2", false, 4, 500) });
            GivenValidPath();

            var book = Subject.AddBook(BookToAdd("e2", "book", "author"));

            book.Editions.Value.Single(x => x.Monitored).ForeignEditionId.Should().Be("e2");
        }

        [Test]
        public void should_throw_validation_error_if_metadata_has_no_editions()
        {
            GivenBookWithEditions("book", new List<Edition>());

            Assert.Throws<ValidationException>(() => Subject.AddBook(WorkOnlyBookToAdd("book", "author")));

            ExceptionVerification.ExpectedErrors(1);
        }

        [Test]
        public void select_edition_should_return_null_for_no_editions()
        {
            AddBookService.SelectEdition(new List<Edition>(), "x").Should().BeNull();
            AddBookService.SelectEdition(null, null).Should().BeNull();
        }
    }
}
