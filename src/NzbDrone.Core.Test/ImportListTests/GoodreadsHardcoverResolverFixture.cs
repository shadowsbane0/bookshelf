using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Http;
using NzbDrone.Core.ImportLists.Goodreads;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.ImportListTests
{
    [TestFixture]
    public class GoodreadsHardcoverResolverFixture : CoreTest<GoodreadsHardcoverResolver>
    {
        private List<string> _requestBodies;
        private List<string> _authHeaders;
        private List<TimeSpan> _sleeps;
        private Func<JObject, HttpRequest, HttpResponse> _responder;
        private Func<HttpRequest, HttpResponse> _openLibraryResponder;
        private List<string> _openLibraryRequests;
        private Dictionary<string, string> _env;

        [SetUp]
        public void Setup()
        {
            _requestBodies = new List<string>();
            _authHeaders = new List<string>();
            _sleeps = new List<TimeSpan>();
            _openLibraryRequests = new List<string>();
            _openLibraryResponder = request => Json(request, new { docs = new object[0] });
            _env = new Dictionary<string, string> { { "HARDCOVER", "true" } };
            _responder = (body, request) => Json(request, new { data = new { editions = new object[0], search = new { results = new { hits = new object[0] } } } });

            Mocker.GetMock<IAppFolderInfo>().SetupGet(x => x.AppDataFolder).Returns(TempFolder);

            Mocker.GetMock<IHttpClient>()
                .Setup(x => x.Execute(It.IsAny<HttpRequest>()))
                .Returns<HttpRequest>(request =>
                {
                    if (request.Url.FullUri.StartsWith(GoodreadsHardcoverResolver.DefaultOpenLibraryEndpoint))
                    {
                        _openLibraryRequests.Add(request.Url.FullUri);
                        return _openLibraryResponder(request);
                    }

                    var body = Encoding.UTF8.GetString(request.ContentData);
                    _requestBodies.Add(body);
                    _authHeaders.Add(request.Headers.GetSingleValue("Authorization"));
                    return _responder(JObject.Parse(body), request);
                });

            Subject.Sleep = t => _sleeps.Add(t);
            Subject.EnvironmentVariableReader = name => _env.TryGetValue(name, out var v) ? v : null;
        }

        private static HttpResponse Json(HttpRequest request, object payload, HttpStatusCode status = HttpStatusCode.OK, HttpHeader headers = null)
        {
            return new HttpResponse(request, headers ?? new HttpHeader(), JsonConvert.SerializeObject(payload), status);
        }

        private static object Edition(string isbn13, string isbn10, int editionId, int bookId, string title, params (int Id, string Name)[] authors)
        {
            return new
            {
                id = editionId,
                book_id = bookId,
                isbn_13 = isbn13,
                isbn_10 = isbn10,
                book = new
                {
                    id = bookId,
                    title,
                    contributions = authors.Select(a => new { author = new { id = a.Id, name = a.Name } }).ToArray()
                }
            };
        }

        private static object BookHit(int id, string title, int users, params (int Id, string Name)[] authors)
        {
            return new
            {
                document = new
                {
                    id = id.ToString(),
                    title,
                    users_count = users,
                    contributions = authors.Select(a => new { author = new { id = a.Id, name = a.Name } }).ToArray()
                }
            };
        }

        private static string Field(JObject body)
        {
            var query = body.Value<string>("query");
            if (query.Contains("{isbn_13: {_in"))
            {
                return "isbn_13";
            }

            if (query.Contains("{isbn_10: {_in"))
            {
                return "isbn_10";
            }

            return body["variables"]?.Value<string>("type");
        }

        private static List<string> Isbns(JObject body)
        {
            return body["variables"]["isbns"].Values<string>().ToList();
        }

        private static object BookSearch(params object[] hits)
        {
            return new { data = new { search = new { results = new { hits } } } };
        }

        private static List<string> BookQueries(IEnumerable<string> bodies)
        {
            return bodies.Select(b => JObject.Parse(b)).Where(b => Field(b) == "Book").Select(b => b["variables"].Value<string>("q")).ToList();
        }

        private void WriteCache(string key, GoodreadsHardcoverMatch match)
        {
            var cache = new Dictionary<string, GoodreadsHardcoverMatch> { { key, match } };
            File.WriteAllText(Path.Combine(TempFolder, GoodreadsHardcoverResolver.CacheFileName), JsonConvert.SerializeObject(cache));
        }

        private static ImportListItemInfo Item(string title, string author, string grId = null, string isbn13 = null, string isbn10 = null)
        {
            return new ImportListItemInfo { Book = title, Author = author, EditionGoodreadsId = grId, Isbn13 = isbn13, Isbn = isbn10, ImportListId = 7, ImportList = "GR" };
        }

        [Test]
        public void should_resolve_by_isbn13_batch_and_fill_hardcover_ids()
        {
            _responder = (body, req) => Field(body) == "isbn_13"
                ? Json(req, new { data = new { editions = new[] { Edition("9780812511819", "0812511816", 11, 386446, "The Eye of the World", (151072, "Robert Jordan")) } } })
                : Json(req, new { data = new { editions = new object[0] } });

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("The Eye of the World", "Robert Jordan", "228665", "9780812511819") }, "key", false, "GR");

            result.Should().HaveCount(1);
            result[0].AuthorGoodreadsId.Should().Be("151072");
            result[0].BookGoodreadsId.Should().Be("386446");
            result[0].Book.Should().Be("The Eye of the World");
            result[0].EditionGoodreadsId.Should().BeNull();
            result[0].ImportListId.Should().Be(7);
            _requestBodies.Should().HaveCount(1);
            _authHeaders.Should().OnlyContain(h => h == "Bearer key");
        }

        [Test]
        public void should_fall_back_to_isbn10_when_isbn13_misses()
        {
            _responder = (body, req) => Field(body) == "isbn_10"
                ? Json(req, new { data = new { editions = new[] { Edition(null, "0441013597", 12, 312, "Dune", (101, "Frank Herbert")) } } })
                : Json(req, new { data = new { editions = new object[0] } });

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Dune", "Frank Herbert", "1", "9780441013593", "0441013597") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "312" && x.AuthorGoodreadsId == "101");
            _requestBodies.Select(b => Field(JObject.Parse(b))).Should().Equal("isbn_13", "isbn_10");
        }

        [Test]
        public void should_batch_isbn_lookups_in_groups_of_75()
        {
            var items = Enumerable.Range(0, 160).Select(i => Item("Book " + i, "Author " + i, i.ToString(), (9780000000000L + i).ToString())).ToList();

            _responder = (body, req) =>
            {
                if (Field(body) != "isbn_13")
                {
                    return Json(req, new { data = new { editions = new object[0] } });
                }

                var editions = Isbns(body).Select(isbn =>
                {
                    var i = (int)(long.Parse(isbn) - 9780000000000L);
                    return Edition(isbn, null, 1000 + i, 2000 + i, "Book " + i, (3000 + i, "Author " + i));
                }).ToArray();

                return Json(req, new { data = new { editions } });
            };

            var result = Subject.TranslateToHardcover(items, "key", false, "GR");

            result.Should().HaveCount(160);
            _requestBodies.Select(b => Isbns(JObject.Parse(b)).Count).Should().Equal(75, 75, 10);
        }

        [Test]
        public void should_use_book_search_and_pick_matching_title_and_author()
        {
            _responder = (body, req) => Field(body) == "Book"
                ? Json(req, new
                {
                    data = new
                    {
                        search = new
                        {
                            results = new
                            {
                                hits = new[]
                                {
                                    BookHit(706485, "Robert Jordan's Wheel of Time: Eye of the World #1", 50, (151072, "Robert Jordan"), (208536, "Chuck Dixon")),
                                    BookHit(386446, "The Eye of the World", 90000, (151072, "Robert Jordan"))
                                }
                            }
                        }
                    }
                })
                : Json(req, new { data = new { editions = new object[0] } });

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("The Eye of the World (The Wheel of Time, #1)", "Robert Jordan", "228665") }, "key", false, "GR");

            result.Should().ContainSingle();
            result[0].BookGoodreadsId.Should().Be("386446");
            result[0].AuthorGoodreadsId.Should().Be("151072");

            var search = JObject.Parse(_requestBodies.Last());
            search["variables"].Value<string>("q").Should().Be("The Eye of the World");
            BookQueries(_requestBodies).Should().HaveCount(1);
        }

        [Test]
        public void should_handle_search_results_returned_as_json_string()
        {
            var hits = JsonConvert.SerializeObject(new { hits = new[] { BookHit(5, "Leviathan Wakes", 10, (55, "James S.A. Corey")) } });
            _responder = (body, req) => Json(req, new { data = new { search = new { results = hits } } });

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Leviathan Wakes (The Expanse, #1)", "James S. A. Corey", "8855321") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "5" && x.AuthorGoodreadsId == "55");
        }

        [Test]
        public void should_fall_back_to_author_search_when_no_book_matches()
        {
            _responder = (body, req) =>
            {
                switch (Field(body))
                {
                    case "Book":
                        return Json(req, new { data = new { search = new { results = new { hits = new[] { BookHit(1, "Something Else Entirely", 5, (9, "Someone Else")) } } } } });
                    case "Author":
                        return Json(req, new { data = new { search = new { results = new { hits = new[] { new { document = new { id = "236096", name = "M.A. Rothman", books_count = 40 } } } } } } });
                    default:
                        return Json(req, new { data = new { editions = new object[0] } });
                }
            };

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Primordial Threat", "M. A. Rothman", "1") }, "key", false, "GR");

            result.Should().ContainSingle();
            result[0].AuthorGoodreadsId.Should().Be("236096");
            result[0].BookGoodreadsId.Should().BeNull();
            result[0].Book.Should().BeNull();
            Subject.LastSummary.AuthorOnly.Should().Be(1);
            Subject.LastSummary.BookLevel.Should().Be(0);
            Subject.LastSummary.AuthorSearch.Should().Be(1);
            Subject.LastSummary.Search.Should().Be(0);
        }

        [Test]
        public void should_search_when_isbn_contributors_do_not_match_author()
        {
            _responder = (body, req) =>
            {
                switch (Field(body))
                {
                    case "isbn_13":
                        return Json(req, new { data = new { editions = new[] { Edition("9781111111111", null, 1, 2, "Anthology", (3, "Some Editor")) } } });
                    case "Book":
                        return Json(req, new { data = new { search = new { results = new { hits = new[] { BookHit(77, "The Triumphant", 5, (88, "Keith Laumer")) } } } } });
                    default:
                        return Json(req, new { data = new { editions = new object[0] } });
                }
            };

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("The Triumphant", "Keith Laumer", "1", "9781111111111") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "77" && x.AuthorGoodreadsId == "88");
        }

        [Test]
        public void should_skip_unresolved_items_and_negative_cache_them()
        {
            var items = new List<ImportListItemInfo> { Item("Nothing", "Benjamin Hirst", "42") };

            Subject.TranslateToHardcover(items, "key", false, "GR").Should().BeEmpty();
            var callsAfterFirst = _requestBodies.Count;
            callsAfterFirst.Should().Be(3); // title-only search + title/author search + author search (no ISBN)
            _openLibraryRequests.Should().HaveCount(1);
            Subject.LastSummary.NoMatch.Should().Be(1);

            Subject.TranslateToHardcover(items, "key", false, "GR").Should().BeEmpty();
            _requestBodies.Count.Should().Be(callsAfterFirst);
            Subject.LastSummary.CachedMiss.Should().Be(1);
            Subject.LastSummary.NoMatch.Should().Be(0);
        }

        [Test]
        public void should_search_title_only_so_study_guides_do_not_hide_the_book()
        {
            _responder = (body, req) =>
            {
                if (Field(body) != "Book")
                {
                    return Json(req, new { data = new { editions = new object[0] } });
                }

                var guide = BookHit(1, "The Maltese Falcon: Study Guide", 3, (2, "SuperSummary"));
                return body["variables"].Value<string>("q") == "The Maltese Falcon"
                    ? Json(req, BookSearch(guide, BookHit(18510, "The Maltese Falcon", 760, (3, "Dashiell Hammett"))))
                    : Json(req, BookSearch(guide));
            };

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("The Maltese Falcon", "Dashiell Hammett", "1") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "18510" && x.AuthorGoodreadsId == "3");
            BookQueries(_requestBodies).Should().Equal("The Maltese Falcon");
            _requestBodies.Should().OnlyContain(b => b.Contains("per_page: 20"));
        }

        [Test]
        public void should_retry_book_search_with_main_title_before_colon()
        {
            _responder = (body, req) => Field(body) == "Book" && body["variables"].Value<string>("q") == "Snow Crash"
                ? Json(req, BookSearch(BookHit(830, "Snow Crash", 5000, (9, "Neal Stephenson"))))
                : Json(req, BookSearch());

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Snow Crash: A Novel", "Neal Stephenson", "1") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "830");
            BookQueries(_requestBodies).Should().Equal("Snow Crash: A Novel", "Snow Crash");
            Subject.LastSummary.Search.Should().Be(1);
        }

        [Test]
        public void should_accept_exact_title_when_contributor_shares_surname()
        {
            _responder = (body, req) => Field(body) == "Book"
                ? Json(req, BookSearch(BookHit(44, "The Expanse Roleplaying Game", 30, (45, "Stephen Kenson"))))
                : Json(req, BookSearch());

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("The Expanse Roleplaying Game", "Steve Kenson", "1") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "44" && x.AuthorGoodreadsId == "45");
        }

        [Test]
        public void should_not_accept_exact_title_by_a_different_author()
        {
            _responder = (body, req) => Field(body) == "Book"
                ? Json(req, BookSearch(BookHit(50, "Leviathan", 9000, (51, "Thomas Hobbes"))))
                : Json(req, BookSearch());

            Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Leviathan", "Scott Westerfeld", "1") }, "key", false, "GR").Should().BeEmpty();
            Subject.LastSummary.NoMatch.Should().Be(1);
        }

        [Test]
        public void should_fall_back_to_open_library_isbns_then_hardcover_editions()
        {
            _openLibraryResponder = req => Json(req, new
            {
                docs = new object[]
                {
                    new { title = "Cheaper by the Dozen", author_name = new[] { "Frank B. Gilbreth Jr." }, isbn = new[] { "9780060084608", "0060084600" } },
                    new { title = "Cheaper by the Dozen Study Guide", author_name = new[] { "Someone Else" }, isbn = new[] { "9789999999999" } }
                }
            });

            _responder = (body, req) =>
            {
                if (Field(body) == "isbn_13")
                {
                    Isbns(body).Should().Equal("9780060084608");
                    return Json(req, new { data = new { editions = new[] { Edition("9780060084608", null, 5, 248881, "Cheaper by the Dozen", (77, "Frank B. Gilbreth Jr.")) } } });
                }

                return Json(req, BookSearch());
            };

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Cheaper by the Dozen", "Frank B. Gilbreth Jr.", "1") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "248881" && x.AuthorGoodreadsId == "77");
            _openLibraryRequests.Should().ContainSingle();
            _openLibraryRequests[0].Should().Contain("title=Cheaper").And.Contain("fields=title");
            Subject.LastSummary.OpenLibrary.Should().Be(1);
            Subject.LastSummary.BookLevel.Should().Be(1);
            File.ReadAllText(Path.Combine(TempFolder, GoodreadsHardcoverResolver.CacheFileName)).Should().Contain("OpenLibrary");
        }

        [Test]
        public void should_send_open_library_requests_throttled_with_user_agent()
        {
            HttpRequest captured = null;
            _openLibraryResponder = req =>
            {
                captured = req;
                return Json(req, new { docs = new object[0] });
            };

            Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Nothing Here", "Benjamin Hirst", "1") }, "key", false, "GR");

            captured.Should().NotBeNull();
            captured.RateLimit.Should().BeGreaterOrEqualTo(TimeSpan.FromSeconds(1));
            captured.RateLimitKey.Should().Be("openlibrary.org");
            captured.Headers.GetSingleValue("User-Agent").Should().Contain("Bookshelf");
            captured.Headers.GetSingleValue("Authorization").Should().BeNull();
        }

        [Test]
        public void should_retry_misses_after_seven_day_negative_cache_expires()
        {
            var items = new List<ImportListItemInfo> { Item("Nothing", "Benjamin Hirst", "42") };
            Subject.TranslateToHardcover(items, "key", false, "GR").Should().BeEmpty();
            var calls = _requestBodies.Count;

            var cachePath = Path.Combine(TempFolder, GoodreadsHardcoverResolver.CacheFileName);
            var cache = JsonConvert.DeserializeObject<Dictionary<string, GoodreadsHardcoverMatch>>(File.ReadAllText(cachePath));
            cache.Values.Should().OnlyContain(x => !x.Resolved);
            foreach (var entry in cache.Values)
            {
                entry.UpdatedUtc = DateTime.UtcNow.AddDays(-8);
            }

            File.WriteAllText(cachePath, JsonConvert.SerializeObject(cache));

            var fresh = new GoodreadsHardcoverResolver(Mocker.Resolve<IHttpClient>(), Mocker.Resolve<IAppFolderInfo>(), LogManager.GetLogger("test"));
            fresh.TranslateToHardcover(items, "key", false, "GR").Should().BeEmpty();

            _requestBodies.Count.Should().Be(calls * 2);
            fresh.LastSummary.NoMatch.Should().Be(1);
        }

        [Test]
        public void should_keep_fresh_author_only_cache_entries_without_api_calls()
        {
            WriteCache("gr:1", new GoodreadsHardcoverMatch { HardcoverAuthorId = "9", AuthorName = "Neal Stephenson", Method = "Author", Resolved = true, UpdatedUtc = DateTime.UtcNow.AddDays(-1) });

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Snow Crash", "Neal Stephenson", "1") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.AuthorGoodreadsId == "9" && x.BookGoodreadsId == null);
            _requestBodies.Should().BeEmpty();
            Subject.LastSummary.AuthorOnly.Should().Be(1);
        }

        [Test]
        public void should_retry_book_search_for_week_old_author_only_cache_entries()
        {
            WriteCache("gr:1", new GoodreadsHardcoverMatch { HardcoverAuthorId = "9", AuthorName = "Neal Stephenson", Method = "Search", Resolved = true, UpdatedUtc = DateTime.UtcNow.AddDays(-8) });

            _responder = (body, req) => Field(body) == "Book"
                ? Json(req, BookSearch(BookHit(830, "Snow Crash", 5000, (9, "Neal Stephenson"))))
                : Json(req, BookSearch());

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("Snow Crash", "Neal Stephenson", "1") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "830" && x.AuthorGoodreadsId == "9");
            Subject.LastSummary.BookLevel.Should().Be(1);
            Subject.LastSummary.Search.Should().Be(1);
        }

        [Test]
        public void should_report_items_beyond_search_budget_as_not_attempted()
        {
            Subject.SearchBudget = 3;
            var items = new List<ImportListItemInfo> { Item("Nothing One", "Benjamin Hirst", "1"), Item("Nothing Two", "Benjamin Hirst", "2"), Item("Nothing Three", "Benjamin Hirst", "3") };

            Subject.TranslateToHardcover(items, "key", true, "GR").Should().BeEmpty();

            _requestBodies.Should().HaveCount(3);
            Subject.LastSummary.BudgetCapped.Should().BeTrue();
            Subject.LastSummary.NoMatch.Should().Be(1);
            Subject.LastSummary.NotAttempted.Should().Be(2);

            Subject.SearchBudget = GoodreadsHardcoverResolver.MaxSearchRequestsPerRun;
            Subject.TranslateToHardcover(items, "key", true, "GR");

            Subject.LastSummary.BudgetCapped.Should().BeFalse();
            Subject.LastSummary.CachedMiss.Should().Be(1);
            Subject.LastSummary.NoMatch.Should().Be(2);
            Subject.LastSummary.NotAttempted.Should().Be(0);
        }

        [Test]
        public void search_budget_should_cover_a_full_shelf()
        {
            GoodreadsHardcoverResolver.MaxSearchRequestsPerRun.Should().BeGreaterOrEqualTo(1500);
        }

        [Test]
        public void should_build_title_queries_with_main_title_and_parenthetical_retries()
        {
            GoodreadsHardcoverResolver.TitleQueries("The Maltese Falcon").Should().Equal("The Maltese Falcon");
            GoodreadsHardcoverResolver.TitleQueries("Snow Crash: A Novel").Should().Equal("Snow Crash: A Novel", "Snow Crash");
            GoodreadsHardcoverResolver.TitleQueries("Just Another Judgement Day (in the Nightside)").Should().Equal("Just Another Judgement Day (in the Nightside)", "Just Another Judgement Day");
        }

        [TestCase("Just Another Judgement Day", "Just Another Judgement Day (in the Nightside)", true)]
        [TestCase("Dune", "Dune Messiah", false)]
        [TestCase("The Eye of the World", "The Eye of the World", false)]
        public void should_detect_word_prefix_titles(string a, string b, bool expected)
        {
            GoodreadsHardcoverNameMatcher.IsWordPrefix(a, b).Should().Be(expected);
        }

        [Test]
        public void should_persist_cache_to_app_data_and_reuse_it_without_api_calls()
        {
            _responder = (body, req) => Field(body) == "isbn_13"
                ? Json(req, new { data = new { editions = new[] { Edition("9780812511819", null, 11, 386446, "The Eye of the World", (151072, "Robert Jordan")) } } })
                : Json(req, new { data = new { editions = new object[0] } });

            var items = new List<ImportListItemInfo> { Item("The Eye of the World", "Robert Jordan", "228665", "9780812511819") };
            Subject.TranslateToHardcover(items, "key", false, "GR").Should().HaveCount(1);

            var cachePath = Path.Combine(TempFolder, GoodreadsHardcoverResolver.CacheFileName);
            File.Exists(cachePath).Should().BeTrue();
            File.ReadAllText(cachePath).Should().Contain("gr:228665");

            var fresh = new GoodreadsHardcoverResolver(Mocker.Resolve<IHttpClient>(), Mocker.Resolve<IAppFolderInfo>(), LogManager.GetLogger("test"));
            var calls = _requestBodies.Count;

            var result = fresh.TranslateToHardcover(new List<ImportListItemInfo> { Item("Different Title Text", "Robert Jordan", "228665") }, "key", false, "GR");

            result.Should().ContainSingle(x => x.BookGoodreadsId == "386446" && x.AuthorGoodreadsId == "151072");
            _requestBodies.Count.Should().Be(calls);
            fresh.ApiRequestCount.Should().Be(0);
        }

        [Test]
        public void should_retry_after_429_using_retry_after_header()
        {
            var attempt = 0;
            _responder = (body, req) =>
            {
                if (attempt++ == 0)
                {
                    var headers = new HttpHeader();
                    headers["Retry-After"] = "3";
                    return Json(req, new { error = "slow down" }, (HttpStatusCode)429, headers);
                }

                return Json(req, new { data = new { editions = new[] { Edition("9780812511819", null, 11, 386446, "The Eye of the World", (151072, "Robert Jordan")) } } });
            };

            var result = Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("The Eye of the World", "Robert Jordan", "1", "9780812511819") }, "key", false, "GR");

            result.Should().HaveCount(1);
            _sleeps.Should().Equal(TimeSpan.FromSeconds(3));
        }

        [Test]
        public void should_give_up_without_caching_when_rate_limited_repeatedly()
        {
            _responder = (body, req) => Json(req, new { error = "slow down" }, (HttpStatusCode)429);

            var items = new List<ImportListItemInfo> { Item("The Eye of the World", "Robert Jordan", "1", "9780812511819") };
            Subject.TranslateToHardcover(items, "key", false, "GR").Should().BeEmpty();

            _sleeps.Should().HaveCount(4);
            _sleeps.Should().BeInAscendingOrder();

            ExceptionVerification.IgnoreWarns();

            _responder = (body, req) => Json(req, new { data = new { editions = new[] { Edition("9780812511819", null, 11, 386446, "The Eye of the World", (151072, "Robert Jordan")) } } });
            Subject.TranslateToHardcover(items, "key", false, "GR").Should().HaveCount(1);
        }

        [Test]
        public void should_send_hardcover_requests_with_rate_limit()
        {
            HttpRequest captured = null;
            Mocker.GetMock<IHttpClient>()
                .Setup(x => x.Execute(It.IsAny<HttpRequest>()))
                .Returns<HttpRequest>(r =>
                {
                    captured = r;
                    return Json(r, new { data = new { editions = new object[0] } });
                });

            Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("A", "B", "1", "9780812511819") }, "key", false, "GR");

            captured.Should().NotBeNull();
            captured.RateLimit.Should().BeGreaterOrEqualTo(TimeSpan.FromSeconds(1.2)); // <= 50 req/min
            captured.RateLimitKey.Should().Be("api.hardcover.app");
            captured.Url.FullUri.Should().Be(GoodreadsHardcoverResolver.DefaultEndpoint);
        }

        [Test]
        public void dry_run_should_resolve_but_return_nothing()
        {
            _responder = (body, req) => Json(req, new { data = new { editions = new[] { Edition("9780812511819", null, 11, 386446, "The Eye of the World", (151072, "Robert Jordan")) } } });

            Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("The Eye of the World", "Robert Jordan", "1", "9780812511819") }, "key", true, "GR").Should().BeEmpty();
            _requestBodies.Should().HaveCount(1);
        }

        [Test]
        public void should_skip_everything_without_api_key()
        {
            Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("A", "B", "1") }, null, false, "GR").Should().BeEmpty();
            _requestBodies.Should().BeEmpty();
            ExceptionVerification.ExpectedWarns(1);
        }

        [Test]
        public void should_use_environment_api_key_and_strip_bearer_prefix()
        {
            _env["HARDCOVER_API_KEY"] = "Bearer envkey";

            Subject.ResolveApiKey(null).Should().Be("envkey");
            Subject.ResolveApiKey("  ").Should().Be("envkey");
            Subject.ResolveApiKey("bearer listkey").Should().Be("listkey");

            Subject.TranslateToHardcover(new List<ImportListItemInfo> { Item("A", "B", "1", "9780812511819") }, null, false, "GR");
            _authHeaders.Should().OnlyContain(h => h == "Bearer envkey");
        }

        [TestCase("true", true)]
        [TestCase("TRUE", true)]
        [TestCase("false", false)]
        [TestCase(null, false)]
        public void should_detect_hardcover_mode_from_environment(string value, bool expected)
        {
            _env["HARDCOVER"] = value;
            Subject.IsHardcoverMode.Should().Be(expected);
        }

        [TestCase("The Republic of Thieves (Gentleman Bastard, #3)", "The Republic of Thieves")]
        [TestCase("Leviathan Wakes (The Expanse, #1)", "Leviathan Wakes")]
        [TestCase("Dune (Dune Chronicles #1)", "Dune")]
        [TestCase("The Way of Kings (The Stormlight Archive, #1) (Collector's, #2)", "The Way of Kings")]
        [TestCase("Catch-22 (Unabridged)", "Catch-22 (Unabridged)")]
        [TestCase("1984", "1984")]
        public void should_strip_series_suffix(string title, string expected)
        {
            GoodreadsHardcoverNameMatcher.StripSeriesSuffix(title).Should().Be(expected);
        }

        [TestCase("Rothman, M.A.", "M. A. Rothman", 1.0)]
        [TestCase("Liu Cixin", "Cixin Liu", 0.97)]
        [TestCase("Stephen  King", "Stephen King", 1.0)]
        [TestCase("Carlos Ruiz Zafón", "Carlos Ruiz Zafon", 1.0)]
        [TestCase("Robert Lynn Asprin", "Robert Asprin", 0.90)]
        public void should_score_names(string a, string b, double minimum)
        {
            GoodreadsHardcoverNameMatcher.NameScore(a, b).Should().BeGreaterOrEqualTo(minimum);
        }

        [TestCase("John Grisham", "Jane Austen")]
        [TestCase("Benjamin Hirst", "Marvin E. Fletcher")]
        public void should_reject_different_names(string a, string b)
        {
            GoodreadsHardcoverNameMatcher.NameScore(a, b).Should().BeLessThan(GoodreadsHardcoverResolver.AuthorAcceptScore);
        }

        [Test]
        public void should_build_cache_keys_from_ids_isbns_and_names()
        {
            var keys = GoodreadsHardcoverResolver.CacheKeys(Item("The Eye of the World (The Wheel of Time, #1)", "Jordan, Robert", "228665", "978-0-8125-1181-9", "0812511816")).ToList();

            keys.Should().Equal("gr:228665", "isbn13:9780812511819", "isbn10:0812511816", "ta:robert jordan|eye of the world");
        }
    }
}
