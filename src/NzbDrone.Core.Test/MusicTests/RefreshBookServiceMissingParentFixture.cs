using System.Collections.Generic;
using FizzWare.NBuilder;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MusicTests
{
    [TestFixture]
    public class RefreshBookServiceMissingParentFixture : CoreTest<TestableRefreshBookService>
    {
        private Book _local;
        private Book _remote;
        private Author _oldAuthor;

        [SetUp]
        public void Setup()
        {
            _oldAuthor = Builder<Author>.CreateNew()
                .With(a => a.Monitored = true)
                .With(a => a.MonitorNewItems = NewItemMonitorTypes.All)
                .With(a => a.Path = "/books/Old Author")
                .With(a => a.AddOptions = new AddAuthorOptions
                {
                    Monitor = MonitorTypes.None,
                    SearchForMissingBooks = true,
                    BooksToMonitor = new List<string> { "requested" }
                })
                .Build();

            _local = Builder<Book>.CreateNew().Build();
            _local.Author = _oldAuthor;

            _remote = Builder<Book>.CreateNew().Build();
            _remote.AuthorMetadata = Builder<AuthorMetadata>.CreateNew()
                .With(m => m.ForeignAuthorId = "new-parent")
                .Build();

            Mocker.GetMock<IRootFolderService>()
                .Setup(s => s.GetBestRootFolderPath(It.IsAny<string>()))
                .Returns("/books");

            Mocker.GetMock<IAddAuthorService>()
                .Setup(s => s.AddAuthor(It.IsAny<Author>(), It.IsAny<bool>()))
                .Returns((Author a, bool r) => a);
        }

        [Test]
        public void missing_parent_author_is_built_unmonitored_with_no_requested_books_or_search()
        {
            var author = RefreshBookService.BuildMissingParentAuthor(_oldAuthor, _remote.AuthorMetadata.Value, "/books");

            author.Monitored.Should().BeFalse();
            author.MonitorNewItems.Should().Be(NewItemMonitorTypes.None);
            author.AddOptions.Should().NotBeNull();
            author.AddOptions.Monitor.Should().Be(MonitorTypes.None);
            author.AddOptions.Monitored.Should().BeFalse();
            author.AddOptions.SearchForMissingBooks.Should().BeFalse();
            author.AddOptions.BooksToMonitor.Should().BeEmpty();
            author.AddOptions.Should().NotBeSameAs(_oldAuthor.AddOptions);
        }

        [Test]
        public void should_add_missing_parent_without_refresh()
        {
            Subject.CallEnsureNewParent(_local, _remote);

            Mocker.GetMock<IAddAuthorService>()
                .Verify(s => s.AddAuthor(It.Is<Author>(a => !a.Monitored &&
                                                            a.MonitorNewItems == NewItemMonitorTypes.None &&
                                                            a.AddOptions.Monitor == MonitorTypes.None &&
                                                            !a.AddOptions.SearchForMissingBooks &&
                                                            a.AddOptions.BooksToMonitor.Count == 0),
                                         false),
                        Times.Once());

            Mocker.GetMock<IAddAuthorService>()
                .Verify(s => s.AddAuthor(It.IsAny<Author>(), true), Times.Never());
        }

        [Test]
        public void should_not_add_parent_that_already_exists()
        {
            Mocker.GetMock<IAuthorService>()
                .Setup(s => s.FindById("new-parent"))
                .Returns(Builder<Author>.CreateNew().Build());

            Subject.CallEnsureNewParent(_local, _remote);

            Mocker.GetMock<IAddAuthorService>()
                .Verify(s => s.AddAuthor(It.IsAny<Author>(), It.IsAny<bool>()), Times.Never());
        }
    }
}
