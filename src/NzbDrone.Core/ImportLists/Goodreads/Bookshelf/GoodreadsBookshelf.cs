using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MetadataSource.Goodreads;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Validation;

namespace NzbDrone.Core.ImportLists.Goodreads
{
    public class GoodreadsBookshelf : GoodreadsImportListBase<GoodreadsBookshelfImportListSettings>
    {
        private readonly IGoodreadsHardcoverResolver _hardcoverResolver;

        public GoodreadsBookshelf(IImportListStatusService importListStatusService,
                                  IConfigService configService,
                                  IParsingService parsingService,
                                  IHttpClient httpClient,
                                  IGoodreadsHardcoverResolver hardcoverResolver,
                                  Logger logger)
        : base(importListStatusService, configService, parsingService, httpClient, logger)
        {
            _hardcoverResolver = hardcoverResolver;
        }

        public override string Name => "Goodreads Bookshelves";
        public override TimeSpan MinRefreshInterval => TimeSpan.FromHours(12);

        public override IList<ImportListItemInfo> Fetch()
        {
            var items = CleanupListItems(Settings.BookshelfIds.SelectMany(x => Fetch(x)).ToList());

            if (!_hardcoverResolver.IsHardcoverMode)
            {
                return items;
            }

            // Hardcover metadata does not understand Goodreads IDs: translate to Hardcover book/author IDs
            // (the same fields HardcoverImportParser fills) so ImportListSyncService skips the Goodreads lookup.
            return _hardcoverResolver.TranslateToHardcover(items, Settings.HardcoverApiKey, Settings.DryRun, Definition?.Name ?? Name);
        }

        public IList<ImportListItemInfo> Fetch(string shelf)
        {
            var reviews = new List<ReviewResource>();
            var page = 0;

            while (true)
            {
                var curr = GetReviews(shelf, ++page);

                if (curr == null || curr.Count == 0)
                {
                    break;
                }

                reviews.AddRange(curr);
            }

            return reviews.Select(x => new ImportListItemInfo
            {
                Author = x.Book.Authors.First().Name.CleanSpaces(),
                Book = x.Book.TitleWithoutSeries.CleanSpaces(),
                EditionGoodreadsId = x.Book.Id.ToString(),
                Isbn = x.Book.Isbn.IsNotNullOrWhiteSpace() ? x.Book.Isbn.Trim() : null,
                Isbn13 = x.Book.Isbn13.IsNotNullOrWhiteSpace() ? x.Book.Isbn13.Trim() : null
            }).ToList();
        }

        public override object RequestAction(string action, IDictionary<string, string> query)
        {
            if (action == "getBookshelves")
            {
                if (Settings.AccessToken.IsNullOrWhiteSpace())
                {
                    return new
                    {
                        shelves = new List<object>()
                    };
                }

                Settings.Validate().Filter("AccessToken").ThrowOnError();

                var shelves = new List<UserShelfResource>();
                var page = 0;

                while (true)
                {
                    var curr = GetShelfList(++page);
                    if (curr == null || curr.Count == 0)
                    {
                        break;
                    }

                    shelves.AddRange(curr);
                }

                var helptext = new
                {
                    shelfIds = $"Import books from {Settings.UserName}'s shelves:"
                };

                return new
                {
                    options = new
                    {
                        helptext,
                        user = Settings.UserName,
                        shelves = shelves.OrderBy(p => p.Name)
                        .Select(p => new
                        {
                            id = p.Name,
                            name = p.Name
                        })
                    }
                };
            }
            else
            {
                return base.RequestAction(action, query);
            }
        }

        private IReadOnlyList<UserShelfResource> GetShelfList(int page)
        {
            try
            {
                var builder = RequestBuilder()
                    .SetSegment("route", $"shelf/list.xml")
                    .AddQueryParam("user_id", Settings.UserId)
                    .AddQueryParam("page", page);

                var httpResponse = OAuthGet(builder);

                return httpResponse.Deserialize<PaginatedList<UserShelfResource>>("shelves").List;
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Error fetching bookshelves from Goodreads");
                return new List<UserShelfResource>();
            }
        }

        private IReadOnlyList<ReviewResource> GetReviews(string shelf, int page)
        {
            try
            {
                var builder = RequestBuilder()
                    .SetSegment("route", $"review/list.xml")
                    .AddQueryParam("v", 2)
                    .AddQueryParam("id", Settings.UserId)
                    .AddQueryParam("shelf", shelf)
                    .AddQueryParam("per_page", 200)
                    .AddQueryParam("page", page);

                var httpResponse = OAuthGet(builder);

                return httpResponse.Deserialize<PaginatedList<ReviewResource>>("reviews").List;
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Error fetching bookshelves from Goodreads");
                return new List<ReviewResource>();
            }
        }
    }
}
