using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.ImportLists.Goodreads
{
    public interface IGoodreadsHardcoverResolver
    {
        /// <summary>
        /// True when this build runs against Hardcover metadata (HARDCOVER=true, as set by the :hardcover image).
        /// </summary>
        bool IsHardcoverMode { get; }

        /// <summary>
        /// Returns the configured key, or the HARDCOVER_API_KEY environment variable when blank. "Bearer " prefix is removed.
        /// </summary>
        string ResolveApiKey(string configuredApiKey);

        /// <summary>
        /// Resolves Goodreads list items to Hardcover IDs. Unresolved items are dropped so raw Goodreads IDs never reach
        /// a Hardcover metadata server. When dryRun is true, every resolution is logged and an empty list is returned.
        /// </summary>
        IList<ImportListItemInfo> TranslateToHardcover(IList<ImportListItemInfo> items, string apiKey, bool dryRun, string listName);
    }

    public class GoodreadsHardcoverMatch
    {
        public string HardcoverBookId { get; set; }
        public string HardcoverAuthorId { get; set; }
        public string AuthorName { get; set; }
        public string Title { get; set; }
        public string Method { get; set; }
        public bool Resolved { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    public class GoodreadsHardcoverRunSummary
    {
        public int Total { get; set; }
        public int Isbn { get; set; }
        public int Search { get; set; }
        public int OpenLibrary { get; set; }
        public int AuthorSearch { get; set; }
        public int Cache { get; set; }
        public int BookLevel { get; set; }
        public int AuthorOnly { get; set; }
        public int NoMatch { get; set; }
        public int CachedMiss { get; set; }
        public int NotAttempted { get; set; }
        public int SearchRequests { get; set; }
        public bool BudgetCapped { get; set; }
    }

    public class GoodreadsHardcoverResolver : IGoodreadsHardcoverResolver
    {
        public const string CacheFileName = "goodreads_hardcover_cache.json";
        public const string DefaultEndpoint = "https://api.hardcover.app/v1/graphql";
        public const int IsbnBatchSize = 75;
        public const string DefaultOpenLibraryEndpoint = "https://openlibrary.org/search.json";
        public const string OpenLibraryUserAgent = "Bookshelf Goodreads-Hardcover bridge (+https://github.com/shadowsbane0/bookshelf)";

        // Hardcover requests (book/author searches and fallback ISBN lookups) allowed per run; sized so a ~1,850-item shelf
        // finishes in one run. Items left over are reported as "not attempted", never as misses.
        public const int MaxSearchRequestsPerRun = 2000;
        public const double AuthorAcceptScore = 0.90;
        public const double TitleAcceptScore = 0.85;
        public const double WordPrefixTitleScore = 0.90;

        public static readonly TimeSpan HardcoverRateLimit = TimeSpan.FromSeconds(1.25); // 48 req/min
        public static readonly TimeSpan OpenLibraryRateLimit = TimeSpan.FromSeconds(1);
        public static readonly TimeSpan NegativeCacheLifetime = TimeSpan.FromDays(7);

        private const int MaxAttempts = 5;
        private const int OpenLibraryMaxAttempts = 2;
        private const int OpenLibraryResultLimit = 10;

        private const string EditionsQuery = "query GoodreadsBridgeEditions($isbns: [String!]) {{ editions(where: {{{0}: {{_in: $isbns}}}}, limit: 1000) {{ id book_id isbn_10 isbn_13 book {{ id title contributions {{ author {{ id name }} }} }} }} }}";
        private const string SearchQuery = "query GoodreadsBridgeSearch($q: String!, $type: String!) { search(query: $q, query_type: $type, per_page: 20, page: 1) { results } }";

        private static readonly object CacheLock = new object();

        private readonly IHttpClient _httpClient;
        private readonly IAppFolderInfo _appFolderInfo;
        private readonly Logger _logger;

        private Dictionary<string, GoodreadsHardcoverMatch> _cache;
        private string _cachePath;

        public GoodreadsHardcoverResolver(IHttpClient httpClient, IAppFolderInfo appFolderInfo, Logger logger)
        {
            _httpClient = httpClient;
            _appFolderInfo = appFolderInfo;
            _logger = logger;

            Endpoint = DefaultEndpoint;
            OpenLibraryEndpoint = DefaultOpenLibraryEndpoint;
            SearchBudget = MaxSearchRequestsPerRun;
            EnvironmentVariableReader = Environment.GetEnvironmentVariable;
            Sleep = t => Thread.Sleep(t);
        }

        // Seams for testing / configuration.
        public string Endpoint { get; set; }
        public string OpenLibraryEndpoint { get; set; }
        public int SearchBudget { get; set; }
        public Func<string, string> EnvironmentVariableReader { get; set; }
        public Action<TimeSpan> Sleep { get; set; }

        public int ApiRequestCount { get; private set; }
        public int OpenLibraryRequestCount { get; private set; }
        public GoodreadsHardcoverRunSummary LastSummary { get; private set; }

        public bool IsHardcoverMode => string.Equals(EnvironmentVariableReader("HARDCOVER"), "true", StringComparison.OrdinalIgnoreCase);

        public string ResolveApiKey(string configuredApiKey)
        {
            var key = configuredApiKey.IsNotNullOrWhiteSpace() ? configuredApiKey : EnvironmentVariableReader("HARDCOVER_API_KEY");

            if (key.IsNullOrWhiteSpace())
            {
                return null;
            }

            key = key.Trim();
            if (key.StartsWith("bearer ", StringComparison.OrdinalIgnoreCase))
            {
                key = key.Substring(7).Trim();
            }

            return key.IsNullOrWhiteSpace() ? null : key;
        }

        public IList<ImportListItemInfo> TranslateToHardcover(IList<ImportListItemInfo> items, string apiKey, bool dryRun, string listName)
        {
            var output = new List<ImportListItemInfo>();

            if (items == null || items.Count == 0)
            {
                return output;
            }

            apiKey = ResolveApiKey(apiKey);
            if (apiKey == null)
            {
                _logger.Warn("{0}: no Hardcover API key configured (list setting or HARDCOVER_API_KEY). Skipping {1} Goodreads items so Goodreads IDs are not sent to the Hardcover metadata server.", listName, items.Count);
                return output;
            }

            lock (CacheLock)
            {
                EnsureCacheLoaded();

                var matches = new GoodreadsHardcoverMatch[items.Count];
                var counts = new Dictionary<string, int> { { "Cache", 0 }, { "ISBN", 0 }, { "Search", 0 }, { "OpenLibrary", 0 }, { "Author", 0 } };
                var knownMisses = new HashSet<int>();
                var searchedMisses = new HashSet<int>();
                var staleAuthorOnly = new Dictionary<int, GoodreadsHardcoverMatch>();
                var apiFailed = false;
                var budgetCapped = false;

                // 1. Cache
                for (var i = 0; i < items.Count; i++)
                {
                    foreach (var key in CacheKeys(items[i]))
                    {
                        if (!_cache.TryGetValue(key, out var hit))
                        {
                            continue;
                        }

                        if (hit.Resolved)
                        {
                            if (hit.HardcoverBookId.IsNullOrWhiteSpace() && DateTime.UtcNow - hit.UpdatedUtc >= NegativeCacheLifetime)
                            {
                                // Author-only is a book-level miss: retry the book search once the entry is a week old.
                                staleAuthorOnly[i] = hit;
                                continue;
                            }

                            matches[i] = Clone(hit, "Cache");
                            counts["Cache"]++;
                            break;
                        }

                        if (DateTime.UtcNow - hit.UpdatedUtc < NegativeCacheLifetime)
                        {
                            knownMisses.Add(i);
                        }
                    }

                    if (matches[i] != null)
                    {
                        staleAuthorOnly.Remove(i);
                    }
                }

                // 2. ISBN batches (ISBN-13 then ISBN-10)
                try
                {
                    ResolveByIsbn(items, matches, knownMisses, apiKey, "isbn_13", x => CleanIsbn(x.Isbn13, 13), counts);
                    ResolveByIsbn(items, matches, knownMisses, apiKey, "isbn_10", x => CleanIsbn(x.Isbn, 10), counts);
                }
                catch (Exception ex)
                {
                    apiFailed = true;
                    _logger.Warn(ex, "{0}: Hardcover ISBN lookup failed; remaining items will be retried on the next sync", listName);
                }

                // 3. Search fallback (title-only, main title, title+author, Open Library ISBNs, then author only)
                var searches = 0;
                for (var i = 0; i < items.Count && !apiFailed; i++)
                {
                    if (matches[i] != null || knownMisses.Contains(i))
                    {
                        continue;
                    }

                    if (searches >= SearchBudget)
                    {
                        budgetCapped = true;
                        break;
                    }

                    try
                    {
                        var match = ResolveBySearch(items[i], apiKey, ref searches);
                        if (match != null)
                        {
                            matches[i] = match;
                            counts[match.Method]++;
                            Store(items[i], match);
                        }
                        else if (staleAuthorOnly.TryGetValue(i, out var stale))
                        {
                            stale.UpdatedUtc = DateTime.UtcNow;
                            matches[i] = Clone(stale, "Cache");
                            counts["Cache"]++;
                            Store(items[i], stale);
                        }
                        else
                        {
                            searchedMisses.Add(i);
                            Store(items[i], new GoodreadsHardcoverMatch { Resolved = false, Method = "Search", UpdatedUtc = DateTime.UtcNow });
                        }
                    }
                    catch (Exception ex)
                    {
                        apiFailed = true;
                        _logger.Warn(ex, "{0}: Hardcover search failed; remaining items will be retried on the next sync", listName);
                    }
                }

                // Items not searched this run keep their older author-only mapping.
                foreach (var pair in staleAuthorOnly)
                {
                    if (matches[pair.Key] == null)
                    {
                        matches[pair.Key] = Clone(pair.Value, "Cache");
                        counts["Cache"]++;
                    }
                }

                SaveCache();

                var summary = new GoodreadsHardcoverRunSummary
                {
                    Total = items.Count,
                    Isbn = counts["ISBN"],
                    Search = counts["Search"],
                    OpenLibrary = counts["OpenLibrary"],
                    AuthorSearch = counts["Author"],
                    Cache = counts["Cache"],
                    SearchRequests = searches,
                    BudgetCapped = budgetCapped
                };

                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var match = matches[i];

                    if (match == null)
                    {
                        string reason;
                        if (searchedMisses.Contains(i))
                        {
                            summary.NoMatch++;
                            reason = "UNRESOLVED (searched, no match)";
                        }
                        else if (knownMisses.Contains(i))
                        {
                            summary.CachedMiss++;
                            reason = "UNRESOLVED (cached miss, retried after 7 days)";
                        }
                        else
                        {
                            summary.NotAttempted++;
                            reason = "NOT ATTEMPTED (search budget or API failure; retried next sync)";
                        }

                        _logger.Debug("{0}: {1} Goodreads item '{2}' by '{3}' (Goodreads id {4}) skipped", listName, reason, item.Book, item.Author, item.EditionGoodreadsId);

                        if (dryRun)
                        {
                            _logger.Info("[DryRun] {0}: {1} '{2}' by '{3}' (Goodreads id {4}, ISBN13 {5})", listName, reason, item.Book, item.Author, item.EditionGoodreadsId, item.Isbn13);
                        }

                        continue;
                    }

                    var translated = new ImportListItemInfo
                    {
                        ImportListId = item.ImportListId,
                        ImportList = item.ImportList,
                        ReleaseDate = item.ReleaseDate,
                        Author = match.AuthorName.IsNotNullOrWhiteSpace() ? match.AuthorName : item.Author,
                        AuthorGoodreadsId = match.HardcoverAuthorId,
                        Isbn = item.Isbn,
                        Isbn13 = item.Isbn13
                    };

                    if (match.HardcoverBookId.IsNotNullOrWhiteSpace())
                    {
                        summary.BookLevel++;
                        translated.Book = match.Title.IsNotNullOrWhiteSpace() ? match.Title : item.Book;
                        translated.BookGoodreadsId = match.HardcoverBookId;
                    }
                    else
                    {
                        summary.AuthorOnly++;
                    }

                    if (dryRun)
                    {
                        var dryRunMessage = $"[DryRun] {listName}: '{item.Book}' by '{item.Author}' (Goodreads id {item.EditionGoodreadsId}) -> Hardcover book {match.HardcoverBookId ?? "(author only, book not found)"} '{translated.Book}', author {match.HardcoverAuthorId} '{translated.Author}' via {match.Method}";
                        _logger.Info(dryRunMessage);
                    }

                    output.Add(translated);
                }

                LastSummary = summary;

                if (budgetCapped)
                {
                    _logger.Info("{0}: reached the budget of {1} Hardcover search requests this run; {2} items not attempted, they will be resolved on later syncs", listName, SearchBudget, summary.NotAttempted);
                }

                var line = $"{listName}: Resolved {output.Count}/{items.Count} Goodreads items to Hardcover IDs (ISBN: {summary.Isbn}, Search: {summary.Search}, OpenLibrary: {summary.OpenLibrary}, AuthorSearch: {summary.AuthorSearch}, Cache: {summary.Cache}; Book-level: {summary.BookLevel}, Author-only: {summary.AuthorOnly}; Unresolved: {summary.NoMatch + summary.CachedMiss} (no match: {summary.NoMatch}, cached miss: {summary.CachedMiss}), NotAttempted: {summary.NotAttempted}; search requests: {searches})";
                _logger.Info(dryRun ? line + " [DryRun: nothing will be added]" : line);

                return dryRun ? new List<ImportListItemInfo>() : output;
            }
        }

        private void ResolveByIsbn(IList<ImportListItemInfo> items, GoodreadsHardcoverMatch[] matches, HashSet<int> knownMisses, string apiKey, string field, Func<ImportListItemInfo, string> isbnSelector, Dictionary<string, int> counts)
        {
            var pending = new Dictionary<string, List<int>>();

            for (var i = 0; i < items.Count; i++)
            {
                if (matches[i] != null)
                {
                    continue;
                }

                var isbn = isbnSelector(items[i]);
                if (isbn == null)
                {
                    continue;
                }

                if (!pending.TryGetValue(isbn, out var list))
                {
                    pending[isbn] = list = new List<int>();
                }

                list.Add(i);
            }

            var keys = pending.Keys.ToList();
            for (var offset = 0; offset < keys.Count; offset += IsbnBatchSize)
            {
                var batch = keys.Skip(offset).Take(IsbnBatchSize).ToList();
                var data = PostGraphQl(apiKey, string.Format(EditionsQuery, field), new { isbns = batch });
                var editions = data?["editions"] as JArray ?? new JArray();

                foreach (var edition in editions)
                {
                    var isbn = edition.Value<string>(field);
                    if (isbn == null || !pending.TryGetValue(isbn, out var indexes))
                    {
                        continue;
                    }

                    foreach (var i in indexes)
                    {
                        if (matches[i] != null)
                        {
                            continue;
                        }

                        var match = MatchFromEdition(items[i], edition);
                        if (match != null)
                        {
                            matches[i] = match;
                            knownMisses.Remove(i);
                            counts["ISBN"]++;
                            Store(items[i], match);
                        }
                    }
                }
            }
        }

        private GoodreadsHardcoverMatch MatchFromEdition(ImportListItemInfo item, JToken edition)
        {
            var book = edition["book"];
            var bookId = book?.Value<string>("id") ?? edition.Value<string>("book_id");
            if (bookId.IsNullOrWhiteSpace())
            {
                return null;
            }

            var authors = book == null ? new List<JToken>() : Contributors(book);

            if (authors.Count == 0)
            {
                return null;
            }

            JToken chosen;
            if (item.Author.IsNullOrWhiteSpace())
            {
                chosen = authors.First();
            }
            else
            {
                chosen = authors.OrderByDescending(a => GoodreadsHardcoverNameMatcher.NameScore(item.Author, a.Value<string>("name"))).First();
                if (GoodreadsHardcoverNameMatcher.NameScore(item.Author, chosen.Value<string>("name")) < AuthorAcceptScore)
                {
                    // ISBN found the book but no contributor matches the Goodreads author (anthology, shared ISBN...); let search decide.
                    return null;
                }
            }

            return new GoodreadsHardcoverMatch
            {
                HardcoverBookId = bookId,
                HardcoverAuthorId = chosen.Value<string>("id"),
                AuthorName = chosen.Value<string>("name"),
                Title = book?.Value<string>("title"),
                Method = "ISBN",
                Resolved = true,
                UpdatedUtc = DateTime.UtcNow
            };
        }

        private GoodreadsHardcoverMatch ResolveBySearch(ImportListItemInfo item, string apiKey, ref int searches)
        {
            if (item.Author.IsNullOrWhiteSpace())
            {
                return null;
            }

            var title = GoodreadsHardcoverNameMatcher.StripSeriesSuffix(item.Book);

            if (title.IsNotNullOrWhiteSpace())
            {
                // Title only first: "title author" free text lets study guides and summaries outrank the real book.
                foreach (var query in TitleQueries(title))
                {
                    searches++;
                    var byTitle = PickBook(item, title, Search(apiKey, query, "Book"));
                    if (byTitle != null)
                    {
                        return byTitle;
                    }
                }

                searches++;
                var byTitleAndAuthor = PickBook(item, title, Search(apiKey, $"{title} {item.Author}", "Book"));
                if (byTitleAndAuthor != null)
                {
                    return byTitleAndAuthor;
                }

                var byOpenLibrary = ResolveByOpenLibrary(item, title, apiKey, ref searches);
                if (byOpenLibrary != null)
                {
                    return byOpenLibrary;
                }
            }

            searches++;
            var authorHits = Search(apiKey, item.Author, "Author");
            var bestAuthor = authorHits
                .Select(doc => new { Doc = doc, Score = GoodreadsHardcoverNameMatcher.NameScore(item.Author, doc.Value<string>("name")) })
                .Where(x => x.Score >= AuthorAcceptScore && x.Doc.Value<string>("id") != null)
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => x.Doc.Value<int?>("books_count") ?? 0)
                .FirstOrDefault();

            if (bestAuthor == null)
            {
                return null;
            }

            return new GoodreadsHardcoverMatch
            {
                HardcoverAuthorId = bestAuthor.Doc.Value<string>("id"),
                AuthorName = bestAuthor.Doc.Value<string>("name"),
                Method = "Author",
                Resolved = true,
                UpdatedUtc = DateTime.UtcNow
            };
        }

        /// <summary>
        /// Title-only search queries: the title, then the main title before a colon, then the title without a trailing parenthetical.
        /// </summary>
        public static List<string> TitleQueries(string title)
        {
            var queries = new List<string>();

            foreach (var candidate in new[] { title, GoodreadsHardcoverNameMatcher.MainTitle(title), GoodreadsHardcoverNameMatcher.StripTrailingParenthetical(title) })
            {
                var trimmed = candidate?.Trim();
                if (trimmed.IsNotNullOrWhiteSpace() && !queries.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    queries.Add(trimmed);
                }
            }

            return queries;
        }

        private static GoodreadsHardcoverMatch PickBook(ImportListItemInfo item, string title, List<JToken> hits)
        {
            GoodreadsHardcoverMatch best = null;
            var bestScore = 0.0;
            var bestUsers = -1;

            foreach (var doc in hits)
            {
                var docTitle = doc.Value<string>("title");
                var titleScore = GoodreadsHardcoverNameMatcher.TitleScore(title, docTitle);
                if (GoodreadsHardcoverNameMatcher.IsWordPrefix(title, docTitle))
                {
                    titleScore = Math.Max(titleScore, WordPrefixTitleScore);
                }

                if (titleScore < TitleAcceptScore)
                {
                    continue;
                }

                var authors = Contributors(doc);
                var author = authors
                    .OrderByDescending(a => GoodreadsHardcoverNameMatcher.NameScore(item.Author, a.Value<string>("name")))
                    .FirstOrDefault();

                if (author == null)
                {
                    continue;
                }

                if (GoodreadsHardcoverNameMatcher.NameScore(item.Author, author.Value<string>("name")) < AuthorAcceptScore)
                {
                    // Exact title plus a contributor with the same surname covers name variants ("Steve" / "Stephen" Kenson).
                    var sameSurname = authors.FirstOrDefault(a => GoodreadsHardcoverNameMatcher.SameSurname(item.Author, a.Value<string>("name")));
                    if (titleScore < 0.9999 || sameSurname == null)
                    {
                        continue;
                    }

                    author = sameSurname;
                }

                var users = doc.Value<int?>("users_count") ?? 0;
                if (titleScore > bestScore || (Math.Abs(titleScore - bestScore) < 0.0001 && users > bestUsers))
                {
                    bestScore = titleScore;
                    bestUsers = users;
                    best = new GoodreadsHardcoverMatch
                    {
                        HardcoverBookId = doc.Value<string>("id"),
                        HardcoverAuthorId = author.Value<string>("id"),
                        AuthorName = author.Value<string>("name"),
                        Title = docTitle,
                        Method = "Search",
                        Resolved = true,
                        UpdatedUtc = DateTime.UtcNow
                    };
                }
            }

            return best;
        }

        private static List<JToken> Contributors(JToken doc)
        {
            return (doc["contributions"] as JArray ?? new JArray())
                .Select(c => c["author"])
                .Where(a => a != null && a.Type == JTokenType.Object && a.Value<string>("id") != null)
                .ToList();
        }

        private GoodreadsHardcoverMatch ResolveByOpenLibrary(ImportListItemInfo item, string title, string apiKey, ref int searches)
        {
            var isbn13 = new List<string>();
            var isbn10 = new List<string>();

            foreach (var doc in SearchOpenLibrary(title, item.Author))
            {
                if (GoodreadsHardcoverNameMatcher.TitleScore(title, doc.Value<string>("title")) < TitleAcceptScore)
                {
                    continue;
                }

                var names = (doc["author_name"] as JArray ?? new JArray()).Values<string>();
                if (!names.Any(n => GoodreadsHardcoverNameMatcher.NameScore(item.Author, n) >= AuthorAcceptScore))
                {
                    continue;
                }

                foreach (var raw in (doc["isbn"] as JArray ?? new JArray()).Values<string>())
                {
                    var clean13 = CleanIsbn(raw, 13);
                    if (clean13 != null && isbn13.Count < IsbnBatchSize && !isbn13.Contains(clean13))
                    {
                        isbn13.Add(clean13);
                    }

                    var clean10 = CleanIsbn(raw, 10);
                    if (clean10 != null && isbn10.Count < IsbnBatchSize && !isbn10.Contains(clean10))
                    {
                        isbn10.Add(clean10);
                    }
                }
            }

            var byIsbn13 = MatchOpenLibraryIsbns(item, title, apiKey, "isbn_13", isbn13, ref searches);
            if (byIsbn13 != null)
            {
                return byIsbn13;
            }

            return MatchOpenLibraryIsbns(item, title, apiKey, "isbn_10", isbn10, ref searches);
        }

        private GoodreadsHardcoverMatch MatchOpenLibraryIsbns(ImportListItemInfo item, string title, string apiKey, string field, List<string> isbns, ref int searches)
        {
            if (isbns.Count == 0)
            {
                return null;
            }

            searches++;
            var data = PostGraphQl(apiKey, string.Format(EditionsQuery, field), new { isbns });
            var editions = data?["editions"] as JArray ?? new JArray();

            var best = editions
                .Select(edition => MatchFromEdition(item, edition))
                .Where(m => m != null && GoodreadsHardcoverNameMatcher.TitleScore(title, m.Title) >= TitleAcceptScore)
                .GroupBy(m => m.HardcoverBookId)
                .OrderByDescending(g => GoodreadsHardcoverNameMatcher.TitleScore(title, g.First().Title))
                .ThenByDescending(g => g.Count())
                .Select(g => g.First())
                .FirstOrDefault();

            if (best != null)
            {
                best.Method = "OpenLibrary";
            }

            return best;
        }

        private List<JToken> SearchOpenLibrary(string title, string author)
        {
            var request = new HttpRequestBuilder(OpenLibraryEndpoint)
                .AddQueryParam("title", title)
                .AddQueryParam("author", author)
                .AddQueryParam("fields", "title,author_name,isbn")
                .AddQueryParam("limit", OpenLibraryResultLimit)
                .Accept(HttpAccept.Json)
                .SetHeader("User-Agent", OpenLibraryUserAgent)
                .Build();

            request.RateLimit = OpenLibraryRateLimit;
            request.RateLimitKey = "openlibrary.org";
            request.SuppressHttpError = true;

            for (var attempt = 1; attempt <= OpenLibraryMaxAttempts; attempt++)
            {
                try
                {
                    OpenLibraryRequestCount++;
                    var response = _httpClient.Execute(request);

                    if ((int)response.StatusCode == 429 && attempt < OpenLibraryMaxAttempts)
                    {
                        var retryAfter = new TooManyRequestsException(request, response).RetryAfter;
                        Sleep(retryAfter > TimeSpan.Zero ? retryAfter : TimeSpan.FromSeconds(5));
                        continue;
                    }

                    if (response.HasHttpError)
                    {
                        _logger.Debug("Open Library returned {0} for '{1}'; skipping the ISBN fallback for this item", response.StatusCode, title);
                        return new List<JToken>();
                    }

                    var json = JObject.Parse(response.Content);
                    return (json["docs"] as JArray ?? new JArray()).Where(d => d.Type == JTokenType.Object).ToList();
                }
                catch (Exception ex)
                {
                    _logger.Debug(ex, "Open Library search failed for '{0}'; skipping the ISBN fallback for this item", title);
                    return new List<JToken>();
                }
            }

            return new List<JToken>();
        }

        private List<JToken> Search(string apiKey, string query, string type)
        {
            var data = PostGraphQl(apiKey, SearchQuery, new { q = query, type });
            var results = data?["search"]?["results"];

            if (results == null || results.Type == JTokenType.Null)
            {
                return new List<JToken>();
            }

            if (results.Type == JTokenType.String)
            {
                results = JToken.Parse(results.Value<string>());
            }

            return (results["hits"] as JArray ?? new JArray())
                .Select(h => h["document"])
                .Where(d => d != null && d.Type == JTokenType.Object)
                .ToList();
        }

        private JToken PostGraphQl(string apiKey, string query, object variables)
        {
            var body = JsonConvert.SerializeObject(new { query, variables });
            var delay = TimeSpan.FromSeconds(5);

            for (var attempt = 1; ; attempt++)
            {
                var request = new HttpRequestBuilder(Endpoint)
                    .Post()
                    .Accept(HttpAccept.Json)
                    .SetHeader("Authorization", $"Bearer {apiKey}")
                    .SetHeader("Content-Type", "application/json")
                    .SetHeader("User-Agent", "Bookshelf (Goodreads-Hardcover bridge)")
                    .Build();

                request.RateLimit = HardcoverRateLimit;
                request.RateLimitKey = "api.hardcover.app";
                request.SuppressHttpError = true;
                request.SetContent(body);

                try
                {
                    ApiRequestCount++;
                    var response = _httpClient.Execute(request);

                    if ((int)response.StatusCode == 429)
                    {
                        throw new TooManyRequestsException(request, response);
                    }

                    if (response.HasHttpError)
                    {
                        throw new HttpException(request, response);
                    }

                    var json = JObject.Parse(response.Content);
                    if (json["errors"] is JArray errors && errors.Count > 0)
                    {
                        throw new InvalidOperationException("Hardcover GraphQL error: " + errors.ToString(Formatting.None));
                    }

                    return json["data"];
                }
                catch (TooManyRequestsException ex)
                {
                    if (attempt >= MaxAttempts)
                    {
                        throw;
                    }

                    var wait = ex.RetryAfter > TimeSpan.Zero ? ex.RetryAfter : delay;
                    _logger.Debug("Hardcover rate limit hit (429); waiting {0} before retry {1}/{2}", wait, attempt + 1, MaxAttempts);
                    Sleep(wait);
                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 120));
                }
                catch (HttpException ex) when (ex.Response != null && ex.Response.HasHttpServerError && attempt < MaxAttempts)
                {
                    _logger.Debug("Hardcover returned {0}; waiting {1} before retry", ex.Response.StatusCode, delay);
                    Sleep(delay);
                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 120));
                }
            }
        }

        public static IEnumerable<string> CacheKeys(ImportListItemInfo item)
        {
            if (item.EditionGoodreadsId.IsNotNullOrWhiteSpace())
            {
                yield return "gr:" + item.EditionGoodreadsId.Trim();
            }

            var isbn13 = CleanIsbn(item.Isbn13, 13);
            if (isbn13 != null)
            {
                yield return "isbn13:" + isbn13;
            }

            var isbn10 = CleanIsbn(item.Isbn, 10);
            if (isbn10 != null)
            {
                yield return "isbn10:" + isbn10;
            }

            var author = GoodreadsHardcoverNameMatcher.NormalizeName(item.Author);
            if (author.Length > 0)
            {
                var title = GoodreadsHardcoverNameMatcher.NormalizeTitle(item.Book);
                yield return title.Length > 0 ? $"ta:{author}|{title}" : $"a:{author}";
            }
        }

        public static string CleanIsbn(string isbn, int length)
        {
            if (isbn.IsNullOrWhiteSpace())
            {
                return null;
            }

            var cleaned = new string(isbn.Where(c => char.IsDigit(c) || c == 'X' || c == 'x').ToArray()).ToUpperInvariant();
            return cleaned.Length == length ? cleaned : null;
        }

        private void Store(ImportListItemInfo item, GoodreadsHardcoverMatch match)
        {
            foreach (var key in CacheKeys(item))
            {
                if (!match.Resolved && _cache.TryGetValue(key, out var existing) && existing.Resolved)
                {
                    continue;
                }

                _cache[key] = match;
            }
        }

        private static GoodreadsHardcoverMatch Clone(GoodreadsHardcoverMatch source, string method)
        {
            return new GoodreadsHardcoverMatch
            {
                HardcoverBookId = source.HardcoverBookId,
                HardcoverAuthorId = source.HardcoverAuthorId,
                AuthorName = source.AuthorName,
                Title = source.Title,
                Resolved = source.Resolved,
                UpdatedUtc = source.UpdatedUtc,
                Method = method
            };
        }

        private void EnsureCacheLoaded()
        {
            var path = Path.Combine(_appFolderInfo.AppDataFolder, CacheFileName);

            if (_cache != null && _cachePath == path)
            {
                return;
            }

            _cachePath = path;
            _cache = new Dictionary<string, GoodreadsHardcoverMatch>();

            try
            {
                if (File.Exists(path))
                {
                    _cache = JsonConvert.DeserializeObject<Dictionary<string, GoodreadsHardcoverMatch>>(File.ReadAllText(path)) ?? _cache;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to read Goodreads-Hardcover cache {0}; starting with an empty cache", path);
                _cache = new Dictionary<string, GoodreadsHardcoverMatch>();
            }
        }

        private void SaveCache()
        {
            try
            {
                var directory = Path.GetDirectoryName(_cachePath);
                if (directory.IsNotNullOrWhiteSpace() && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var temp = _cachePath + ".tmp";
                File.WriteAllText(temp, JsonConvert.SerializeObject(_cache, Formatting.Indented));
                File.Move(temp, _cachePath, true);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Unable to write Goodreads-Hardcover cache {0}", _cachePath);
            }
        }
    }
}
