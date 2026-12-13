using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Http;
using NzbDrone.Core.ImportLists;
using NzbDrone.Core.ImportLists.Goodreads;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.ImportListTests
{
    [TestFixture]
    public class GoodreadsBookshelfFixture : CoreTest<GoodreadsBookshelf>
    {
        private const string ReviewsPage = @"<?xml version=""1.0"" encoding=""UTF-8""?>
<GoodreadsResponse>
  <reviews start=""1"" end=""2"" total=""2"">
    <review>
      <id>1</id>
      <book>
        <id type=""integer"">228665</id>
        <isbn>0812511816</isbn>
        <isbn13>9780812511819</isbn13>
        <title>The Eye of the World (The Wheel of Time, #1)</title>
        <title_without_series>The Eye of the World</title_without_series>
        <authors><author><id>6252</id><name>Robert Jordan</name></author></authors>
      </book>
    </review>
    <review>
      <id>2</id>
      <book>
        <id type=""integer"">5107</id>
        <isbn nil=""true""/>
        <isbn13 nil=""true""/>
        <title>The Catcher in the Rye</title>
        <title_without_series>The Catcher in the Rye</title_without_series>
        <authors><author><id>819611</id><name>J.D. Salinger</name></author></authors>
      </book>
    </review>
  </reviews>
</GoodreadsResponse>";

        private const string EmptyPage = @"<?xml version=""1.0"" encoding=""UTF-8""?><GoodreadsResponse><reviews start=""0"" end=""0"" total=""2""></reviews></GoodreadsResponse>";

        private GoodreadsBookshelfImportListSettings _settings;

        [SetUp]
        public void Setup()
        {
            _settings = new GoodreadsBookshelfImportListSettings
            {
                AccessToken = "token",
                AccessTokenSecret = "secret",
                UserId = "22304801",
                BookshelfIds = new[] { "to-read" },
                HardcoverApiKey = "hc-key",
                DryRun = false
            };

            Subject.Definition = new ImportListDefinition { Id = 3, Name = "Goodreads to-read", Settings = _settings };

            Mocker.GetMock<IHttpClient>()
                .Setup(x => x.Post<AuthorizationHeader>(It.IsAny<HttpRequest>()))
                .Returns<HttpRequest>(r => new HttpResponse<AuthorizationHeader>(new HttpResponse(r, new HttpHeader(), "{\"authorization\":\"OAuth test\"}")));

            Mocker.GetMock<IHttpClient>()
                .Setup(x => x.Get(It.IsAny<HttpRequest>()))
                .Returns<HttpRequest>(r => new HttpResponse(r, new HttpHeader(), r.Url.Query.Contains("page=1") ? ReviewsPage : EmptyPage));
        }

        private void GivenHardcoverMode(bool enabled)
        {
            Mocker.GetMock<IGoodreadsHardcoverResolver>().SetupGet(x => x.IsHardcoverMode).Returns(enabled);
        }

        [Test]
        public void should_preserve_isbns_and_pass_through_when_not_hardcover()
        {
            GivenHardcoverMode(false);

            var result = Subject.Fetch();

            result.Should().HaveCount(2);

            var eye = result.Single(x => x.EditionGoodreadsId == "228665");
            eye.Book.Should().Be("The Eye of the World");
            eye.Author.Should().Be("Robert Jordan");
            eye.Isbn.Should().Be("0812511816");
            eye.Isbn13.Should().Be("9780812511819");
            eye.AuthorGoodreadsId.Should().BeNull();
            eye.BookGoodreadsId.Should().BeNull();

            var catcher = result.Single(x => x.EditionGoodreadsId == "5107");
            catcher.Isbn.Should().BeNull();
            catcher.Isbn13.Should().BeNull();

            Mocker.GetMock<IGoodreadsHardcoverResolver>()
                .Verify(x => x.TranslateToHardcover(It.IsAny<IList<ImportListItemInfo>>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never());
        }

        [Test]
        public void should_translate_through_resolver_when_hardcover()
        {
            GivenHardcoverMode(true);

            var translated = new List<ImportListItemInfo> { new ImportListItemInfo { Author = "Robert Jordan", AuthorGoodreadsId = "151072", Book = "The Eye of the World", BookGoodreadsId = "386446" } };
            IList<ImportListItemInfo> received = null;

            Mocker.GetMock<IGoodreadsHardcoverResolver>()
                .Setup(x => x.TranslateToHardcover(It.IsAny<IList<ImportListItemInfo>>(), "hc-key", false, "Goodreads to-read"))
                .Callback<IList<ImportListItemInfo>, string, bool, string>((items, key, dry, name) => received = items)
                .Returns(translated);

            var result = Subject.Fetch();

            result.Should().BeSameAs(translated);
            received.Should().HaveCount(2);
            received.Single(x => x.EditionGoodreadsId == "228665").Isbn13.Should().Be("9780812511819");
            received.Should().OnlyContain(x => x.ImportListId == 3);
        }

        [Test]
        public void should_forward_dry_run_flag_when_hardcover()
        {
            GivenHardcoverMode(true);
            _settings.DryRun = true;

            Mocker.GetMock<IGoodreadsHardcoverResolver>()
                .Setup(x => x.TranslateToHardcover(It.IsAny<IList<ImportListItemInfo>>(), It.IsAny<string>(), true, It.IsAny<string>()))
                .Returns(new List<ImportListItemInfo>());

            Subject.Fetch().Should().BeEmpty();

            Mocker.GetMock<IGoodreadsHardcoverResolver>()
                .Verify(x => x.TranslateToHardcover(It.IsAny<IList<ImportListItemInfo>>(), "hc-key", true, It.IsAny<string>()), Times.Once());
        }
    }
}
