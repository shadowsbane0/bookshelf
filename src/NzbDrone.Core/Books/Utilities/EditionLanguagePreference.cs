using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Common.Extensions;

namespace NzbDrone.Core.Books
{
    public static class EditionLanguagePreference
    {
        // English is always the default edition when the metadata source offers one.
        public static bool IsEnglish(Edition edition)
        {
            var language = edition?.Language?.Trim();

            return language.IsNotNullOrWhiteSpace() &&
                   (language.Equals("eng", StringComparison.OrdinalIgnoreCase) ||
                    language.Equals("en", StringComparison.OrdinalIgnoreCase) ||
                    language.Equals("english", StringComparison.OrdinalIgnoreCase) ||
                    language.StartsWith("en-", StringComparison.OrdinalIgnoreCase));
        }

        // Restrict the candidates to English editions when there are any, otherwise keep them all.
        public static List<Edition> PreferEnglish(IEnumerable<Edition> editions)
        {
            var all = editions?.ToList() ?? new List<Edition>();
            var english = all.Where(IsEnglish).ToList();

            return english.Any() ? english : all;
        }
    }
}
