using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using FluentValidation.Results;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.ImportLists.Goodreads.Listopia
{
    public class GoodreadsListopia : ImportListBase<GoodreadsListopiaSettings>
    {
        public const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";
        public static readonly TimeSpan PageDelay = TimeSpan.FromSeconds(1.5);

        private readonly IHttpClient _httpClient;
        private readonly IGoodreadsHardcoverResolver _hardcoverResolver;

        public GoodreadsListopia(IHttpClient httpClient,
                                 IGoodreadsHardcoverResolver hardcoverResolver,
                                 IImportListStatusService importListStatusService,
                                 IConfigService configService,
                                 IParsingService parsingService,
                                 Logger logger)
            : base(importListStatusService, configService, parsingService, logger)
        {
            _httpClient = httpClient;
            _hardcoverResolver = hardcoverResolver;
            Sleep = t => Thread.Sleep(t);
        }

        public override string Name => "Goodreads Listopia (Web)";
        public override ImportListType ListType => ImportListType.Goodreads;
        public override TimeSpan MinRefreshInterval => TimeSpan.FromHours(12);

        public Action<TimeSpan> Sleep { get; set; }

        public override IList<ImportListItemInfo> Fetch()
        {
            List<ImportListItemInfo> items;

            try
            {
                items = FetchAllPages();
                _importListStatusService.RecordSuccess(Definition.Id);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to fetch Goodreads Listopia list {0}", Settings.ListUrl);
                _importListStatusService.RecordFailure(Definition.Id);
                return new List<ImportListItemInfo>();
            }

            var cleaned = CleanupListItems(items);

            if (!_hardcoverResolver.IsHardcoverMode)
            {
                // Goodreads metadata (softcover): Goodreads edition + author IDs go straight through.
                return cleaned;
            }

            return _hardcoverResolver.TranslateToHardcover(cleaned, Settings.HardcoverApiKey, Settings.DryRun, Definition?.Name ?? Name);
        }

        private List<ImportListItemInfo> FetchAllPages()
        {
            var items = new List<ImportListItemInfo>();

            var firstPage = GetPage(1);
            items.AddRange(GoodreadsListopiaParser.ParseBooks(firstPage));

            var lastPage = GoodreadsListopiaParser.ParseMaxPage(firstPage);
            if (Settings.MaxPages > 0)
            {
                lastPage = Math.Min(lastPage, Settings.MaxPages);
            }

            for (var page = 2; page <= lastPage; page++)
            {
                Sleep(PageDelay);

                var pageItems = GoodreadsListopiaParser.ParseBooks(GetPage(page));
                if (pageItems.Count == 0)
                {
                    break;
                }

                items.AddRange(pageItems);
            }

            _logger.Debug("Goodreads Listopia: parsed {0} books from {1} page(s) of {2}", items.Count, lastPage, Settings.ListUrl);

            return items;
        }

        private string GetPage(int page)
        {
            var request = new HttpRequestBuilder(GoodreadsListopiaParser.BuildPageUrl(Settings.ListUrl, page))
                .SetHeader("User-Agent", BrowserUserAgent)
                .Accept(HttpAccept.Html)
                .Build();

            request.AllowAutoRedirect = true;

            var response = _httpClient.Get(request);
            return response.Content;
        }

        protected override void Test(List<ValidationFailure> failures)
        {
            try
            {
                var html = GetPage(1);
                if (GoodreadsListopiaParser.ParseBooks(html).Count == 0)
                {
                    failures.Add(new ValidationFailure(nameof(Settings.ListUrl), "No books found on this Goodreads list page"));
                }
            }
            catch (HttpException ex)
            {
                _logger.Warn(ex, "Goodreads Listopia error");
                failures.Add(new ValidationFailure(nameof(Settings.ListUrl), ex.Response?.StatusCode == HttpStatusCode.NotFound ? "List not found" : "Could not fetch list page"));
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to connect to Goodreads");
                failures.Add(new ValidationFailure(string.Empty, "Unable to connect to import list, check the log for more details"));
            }

            if (_hardcoverResolver.IsHardcoverMode && _hardcoverResolver.ResolveApiKey(Settings.HardcoverApiKey).IsNullOrWhiteSpace())
            {
                failures.Add(new ValidationFailure(nameof(Settings.HardcoverApiKey), "A Hardcover API key is required on Hardcover images (or set HARDCOVER_API_KEY)"));
            }
        }
    }
}
