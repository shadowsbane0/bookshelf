using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.ImportLists.Goodreads;
using NzbDrone.Core.ImportLists.Goodreads.Listopia;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.ImportListTests
{
    [TestFixture]
    public class GoodreadsListopiaFixture : CoreTest<GoodreadsListopia>
    {
        private const string ListUrl = "https://www.goodreads.com/list/show/20917.Can_t_Wait_Science_Fiction_Fantasy_of_2013";

        private static string Row(int position, string bookHref, string title, string authorHref, string author)
        {
            return $@"
  <tr itemscope itemtype=""http://schema.org/Book"">
      <td valign=""top"" class=""number"">{position}</td>
    <td width=""100%"" valign=""top"">
      <a class=""bookTitle"" itemprop=""url"" href=""{bookHref}"">
        <span itemprop='name' role='heading' aria-level='4'>{title}</span>
</a>      <br/>
        <span class='by'>by</span>
<span itemprop='author' itemscope='' itemtype='http://schema.org/Person'>
<div class='authorName__container'>
<a class=""authorName"" itemprop=""url"" href=""{authorHref}""><span itemprop=""name"">{author}</span></a> <span class=""greyText"">(Goodreads Author)</span>
</div>
</span>
    </td>
  </tr>";
        }

        private static string Page(int lastPage, params string[] rows)
        {
            var links = string.Join(" ", Enumerable.Range(2, Math.Max(0, lastPage - 1)).Select(p => $"<a href=\"/list/show/20917.Can_t_Wait?page={p}\">{p}</a>"));
            var pagination = lastPage > 1
                ? $"<div class=\"pagination\"><span class=\"previous_page disabled\">&#8592; Previous</span> <em class=\"current\">1</em> {links} <a class=\"next_page\" rel=\"next\" href=\"/list/show/20917.Can_t_Wait?page=2\">Next &#8594;</a></div>"
                : string.Empty;

            return $"<html><body><table class=\"tableList js-dataTooltip\">{string.Join("\n", rows)}</table>{pagination}</body></html>";
        }

        private static readonly string Page1 = Page(
            3,
            Row(1, "/book/show/2890090-the-republic-of-thieves", "The Republic of Thieves (Gentleman Bastard, #3)", "https://www.goodreads.com/author/show/73149.Scott_Lynch", "Scott Lynch"),
            Row(2, "/book/show/13573503.Abaddon_s_Gate", "Abaddon&#39;s Gate   (The Expanse, #3)", "https://www.goodreads.com/author/show/4192148.James_S_A_Corey", "James S.A.\n   Corey"),
            Row(3, "/book/show/17333230-the-rosie-project", "Words &amp; Stuff: A &quot;Novel&quot;", "/author/show/3373451.Graeme_Simsion", "Graeme Simsion"));

        private static readonly string Page2 = Page(3, Row(101, "/book/show/111-book-two", "Book Two", "/author/show/222.Author_Two", "Author Two"));
        private static readonly string Page3 = Page(3, Row(201, "/book/show/333-book-three", "Book Three", "/author/show/444.Author_Three", "Author Three"));

        private GoodreadsListopiaSettings _settings;
        private List<string> _requestedUrls;
        private List<TimeSpan> _sleeps;

        [SetUp]
        public void Setup()
        {
            _requestedUrls = new List<string>();
            _sleeps = new List<TimeSpan>();
            _settings = new GoodreadsListopiaSettings { ListUrl = ListUrl, MaxPages = 5, HardcoverApiKey = "hc-key" };

            Subject.Definition = new ImportListDefinition { Id = 9, Name = "SF 2013", Settings = _settings };
            Subject.Sleep = t => _sleeps.Add(t);

            Mocker.GetMock<IHttpClient>()
                .Setup(x => x.Get(It.IsAny<HttpRequest>()))
                .Returns<HttpRequest>(r =>
                {
                    var url = r.Url.FullUri;
                    _requestedUrls.Add(url);
                    var html = url.Contains("page=3") ? Page3 : url.Contains("page=2") ? Page2 : Page1;
                    return new HttpResponse(r, new HttpHeader(), html);
                });
        }

        private void GivenHardcoverMode(bool enabled)
        {
            Mocker.GetMock<IGoodreadsHardcoverResolver>().SetupGet(x => x.IsHardcoverMode).Returns(enabled);
        }

        [Test]
        public void should_parse_listopia_rows_with_entities_whitespace_and_series()
        {
            var items = GoodreadsListopiaParser.ParseBooks(Page1);

            items.Should().HaveCount(3);

            items[0].Book.Should().Be("The Republic of Thieves");
            items[0].EditionGoodreadsId.Should().Be("2890090");
            items[0].Author.Should().Be("Scott Lynch");
            items[0].AuthorGoodreadsId.Should().Be("73149");

            items[1].Book.Should().Be("Abaddon's Gate");
            items[1].EditionGoodreadsId.Should().Be("13573503");
            items[1].Author.Should().Be("James S.A. Corey");
            items[1].AuthorGoodreadsId.Should().Be("4192148");

            items[2].Book.Should().Be("Words & Stuff: A \"Novel\"");
            items[2].AuthorGoodreadsId.Should().Be("3373451");
        }

        [Test]
        public void should_detect_max_page_from_pagination()
        {
            GoodreadsListopiaParser.ParseMaxPage(Page1).Should().Be(3);
            GoodreadsListopiaParser.ParseMaxPage(Page(1, Row(1, "/book/show/1-x", "X", "/author/show/2.Y", "Y"))).Should().Be(1);
            GoodreadsListopiaParser.ParseMaxPage(Page(7)).Should().Be(7);
        }

        [TestCase(ListUrl, 1, ListUrl)]
        [TestCase(ListUrl, 2, ListUrl + "?page=2")]
        [TestCase(ListUrl + "?page=4", 3, ListUrl + "?page=3")]
        [TestCase(ListUrl + "?page=4", 1, ListUrl)]
        [TestCase(ListUrl + "#books", 2, ListUrl + "?page=2")]
        public void should_build_page_urls(string url, int page, string expected)
        {
            GoodreadsListopiaParser.BuildPageUrl(url, page).Should().Be(expected);
        }

        [TestCase(ListUrl, true)]
        [TestCase("https://goodreads.com/list/show/1.Best_Books_Ever", true)]
        [TestCase("http://www.goodreads.com/list/show/1", true)]
        [TestCase("https://www.goodreads.com/review/list/22304801?shelf=to-read", false)]
        [TestCase("https://www.goodreads.com/list/show/abc", false)]
        [TestCase("https://evil.example.com/list/show/1", false)]
        [TestCase("", false)]
        public void should_validate_list_url(string url, bool valid)
        {
            new GoodreadsListopiaSettings { ListUrl = url }.Validate().IsValid.Should().Be(valid);
        }

        [Test]
        public void should_reject_negative_max_pages()
        {
            new GoodreadsListopiaSettings { ListUrl = ListUrl, MaxPages = -1 }.Validate().IsValid.Should().BeFalse();
            new GoodreadsListopiaSettings { ListUrl = ListUrl, MaxPages = 0 }.Validate().IsValid.Should().BeTrue();
        }

        [Test]
        public void should_pass_goodreads_ids_through_when_not_hardcover()
        {
            GivenHardcoverMode(false);

            var result = Subject.Fetch();

            result.Should().HaveCount(5);
            result.Should().OnlyContain(x => x.ImportListId == 9);
            result.Single(x => x.EditionGoodreadsId == "2890090").AuthorGoodreadsId.Should().Be("73149");
            result.Should().OnlyContain(x => x.BookGoodreadsId == null);

            _requestedUrls.Should().Equal(ListUrl, ListUrl + "?page=2", ListUrl + "?page=3");
            _sleeps.Should().HaveCount(2);

            Mocker.GetMock<IGoodreadsHardcoverResolver>()
                .Verify(x => x.TranslateToHardcover(It.IsAny<IList<ImportListItemInfo>>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public void should_cap_pages_with_max_pages()
        {
            GivenHardcoverMode(false);
            _settings.MaxPages = 2;

            Subject.Fetch().Should().HaveCount(4);
            _requestedUrls.Should().Equal(ListUrl, ListUrl + "?page=2");
        }

        [Test]
        public void should_fetch_all_pages_when_max_pages_is_zero()
        {
            GivenHardcoverMode(false);
            _settings.MaxPages = 0;

            Subject.Fetch().Should().HaveCount(5);
            _requestedUrls.Should().HaveCount(3);
        }

        [Test]
        public void should_translate_to_hardcover_when_hardcover()
        {
            GivenHardcoverMode(true);
            _settings.DryRun = true;

            IList<ImportListItemInfo> received = null;
            var translated = new List<ImportListItemInfo>();

            Mocker.GetMock<IGoodreadsHardcoverResolver>()
                .Setup(x => x.TranslateToHardcover(It.IsAny<IList<ImportListItemInfo>>(), "hc-key", true, "SF 2013"))
                .Callback<IList<ImportListItemInfo>, string, bool, string>((items, key, dry, name) => received = items)
                .Returns(translated);

            Subject.Fetch().Should().BeSameAs(translated);
            received.Should().HaveCount(5);
            received.Single(x => x.EditionGoodreadsId == "2890090").Book.Should().Be("The Republic of Thieves");
        }

        [Test]
        public void should_record_failure_and_return_empty_when_fetch_fails()
        {
            GivenHardcoverMode(false);
            Mocker.GetMock<IHttpClient>()
                .Setup(x => x.Get(It.IsAny<HttpRequest>()))
                .Throws(new InvalidOperationException("boom"));

            Subject.Fetch().Should().BeEmpty();

            Mocker.GetMock<IImportListStatusService>().Verify(x => x.RecordFailure(9, It.IsAny<TimeSpan>()), Times.Once());
            NzbDrone.Test.Common.ExceptionVerification.ExpectedWarns(1);
        }
    }
}
