using NLog;
using NzbDrone.Core.Books;
using NzbDrone.Core.History;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.Test.MusicTests
{
    public class TestableRefreshBookService : RefreshBookService
    {
        public TestableRefreshBookService(IBookService bookService,
                                          IAuthorService authorService,
                                          IRootFolderService rootFolderService,
                                          IAddAuthorService addAuthorService,
                                          IEditionService editionService,
                                          IAuthorMetadataService authorMetadataService,
                                          IProvideAuthorInfo authorInfo,
                                          IProvideBookInfo bookInfo,
                                          IRefreshEditionService refreshEditionService,
                                          IMediaFileService mediaFileService,
                                          IHistoryService historyService,
                                          IEventAggregator eventAggregator,
                                          ICheckIfBookShouldBeRefreshed checkIfBookShouldBeRefreshed,
                                          IMapCoversToLocal mediaCoverService,
                                          Logger logger)
            : base(bookService,
                   authorService,
                   rootFolderService,
                   addAuthorService,
                   editionService,
                   authorMetadataService,
                   authorInfo,
                   bookInfo,
                   refreshEditionService,
                   mediaFileService,
                   historyService,
                   eventAggregator,
                   checkIfBookShouldBeRefreshed,
                   mediaCoverService,
                   logger)
        {
        }

        public void CallEnsureNewParent(Book local, Book remote)
        {
            EnsureNewParent(local, remote);
        }
    }
}
