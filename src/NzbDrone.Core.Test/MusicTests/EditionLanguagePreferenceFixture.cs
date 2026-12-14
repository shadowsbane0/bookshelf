using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MusicTests
{
    [TestFixture]
    public class EditionLanguagePreferenceFixture : CoreTest
    {
        private static Edition E(string id, string language, bool monitored = false, decimal popularity = 0)
        {
            return new Edition
            {
                ForeignEditionId = id,
                Language = language,
                Monitored = monitored,
                Ratings = new Ratings { Value = (decimal)popularity, Votes = 1 }
            };
        }

        [TestCase("eng", true)]
        [TestCase("ENG", true)]
        [TestCase("en", true)]
        [TestCase("English", true)]
        [TestCase("en-US", true)]
        [TestCase("fre", false)]
        [TestCase("spa", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void should_detect_english(string language, bool expected)
        {
            EditionLanguagePreference.IsEnglish(E("1", language)).Should().Be(expected);
        }

        [Test]
        public void should_prefer_english_editions_when_present()
        {
            var editions = new List<Edition> { E("fre", "fre"), E("eng", "eng"), E("spa", "spa") };

            EditionLanguagePreference.PreferEnglish(editions).Select(x => x.ForeignEditionId).Should().Equal("eng");
        }

        [Test]
        public void should_keep_all_editions_when_none_are_english()
        {
            var editions = new List<Edition> { E("fre", "fre"), E("spa", "spa") };

            EditionLanguagePreference.PreferEnglish(editions).Should().HaveCount(2);
        }

        [Test]
        public void select_edition_should_prefer_english_over_monitored_foreign_edition()
        {
            var editions = new List<Edition>
            {
                E("fre", "fre", monitored: true, popularity: 100),
                E("eng1", "eng", popularity: 10),
                E("eng2", "eng", popularity: 20)
            };

            AddBookService.SelectEdition(editions, null).ForeignEditionId.Should().Be("eng2");
        }

        [Test]
        public void select_edition_should_keep_requested_edition()
        {
            var editions = new List<Edition>
            {
                E("fre", "fre", monitored: true),
                E("eng", "eng")
            };

            AddBookService.SelectEdition(editions, "fre").ForeignEditionId.Should().Be("fre");
        }

        [Test]
        public void select_edition_should_fall_back_to_current_behavior_without_english()
        {
            var editions = new List<Edition>
            {
                E("fre", "fre", popularity: 5),
                E("spa", "spa", monitored: true, popularity: 1)
            };

            AddBookService.SelectEdition(editions, null).ForeignEditionId.Should().Be("spa");
        }
    }
}
