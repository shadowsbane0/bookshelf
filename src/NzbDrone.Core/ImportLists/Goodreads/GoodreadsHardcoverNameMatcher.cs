using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace NzbDrone.Core.ImportLists.Goodreads
{
    /// <summary>
    /// Name and title normalization / fuzzy scoring used to match Goodreads items to Hardcover records.
    /// </summary>
    public static class GoodreadsHardcoverNameMatcher
    {
        private static readonly HashSet<string> NameSuffixes = new HashSet<string> { "jr", "sr", "ii", "iii", "iv", "dr", "mr", "mrs", "ms", "phd" };
        private static readonly HashSet<string> LeadingArticles = new HashSet<string> { "the", "a", "an" };

        private static readonly Regex TrailingParentheticalRegex = new Regex(@"\s*\([^()]*\)\s*$", RegexOptions.Compiled);
        private static readonly Regex SeriesSuffixRegex = new Regex(@"\s*\((?=[^()]*#)[^()]*\)\s*$", RegexOptions.Compiled);
        private static readonly Regex NonAlphaNumRegex = new Regex(@"[^a-z0-9 ]", RegexOptions.Compiled);
        private static readonly Regex NamePunctuationRegex = new Regex(@"[.\-']", RegexOptions.Compiled);
        private static readonly Regex WhitespaceRegex = new Regex(@"\s+", RegexOptions.Compiled);

        /// <summary>
        /// Removes a trailing Goodreads-style series marker, e.g. "The Republic of Thieves (Gentleman Bastard, #3)".
        /// </summary>
        public static string StripSeriesSuffix(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return title;
            }

            var cleaned = title.Trim();

            // Repeat in case of nested/duplicated markers like "Title (Series, #1) (Other, #2)"
            string previous;
            do
            {
                previous = cleaned;
                cleaned = SeriesSuffixRegex.Replace(cleaned, string.Empty).Trim();
            }
            while (cleaned != previous && cleaned.Length > 0);

            return cleaned.Length > 0 ? cleaned : title.Trim();
        }

        public static string RemoveDiacritics(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var normalized = value.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(normalized.Length);

            foreach (var c in normalized)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    sb.Append(c);
                }
            }

            return sb.ToString().Normalize(NormalizationForm.FormC);
        }

        /// <summary>
        /// Normalizes a person's name: lower-case, no diacritics, "Last, First" flipped to "First Last",
        /// punctuation removed, runs of single-letter initials collapsed ("M. A. Rothman" -> "ma rothman").
        /// </summary>
        public static string NormalizeName(string name)
        {
            var n = RemoveDiacritics(name ?? string.Empty).ToLowerInvariant();

            var comma = n.IndexOf(',');
            if (comma >= 0)
            {
                n = n.Substring(comma + 1) + " " + n.Substring(0, comma);
            }

            n = NamePunctuationRegex.Replace(n, " ");
            n = NonAlphaNumRegex.Replace(n, " ");

            var tokens = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var output = new List<string>();
            var initials = string.Empty;

            foreach (var token in tokens)
            {
                if (token.Length == 1)
                {
                    initials += token;
                    continue;
                }

                if (initials.Length > 0)
                {
                    output.Add(initials);
                    initials = string.Empty;
                }

                output.Add(token);
            }

            if (initials.Length > 0)
            {
                output.Add(initials);
            }

            return string.Join(" ", output.Where(t => !NameSuffixes.Contains(t)));
        }

        /// <summary>
        /// Normalizes a title for comparison (series suffix removed, lower-case, punctuation removed, leading article dropped).
        /// </summary>
        public static string NormalizeTitle(string title)
        {
            var t = RemoveDiacritics(StripSeriesSuffix(title ?? string.Empty)).ToLowerInvariant();
            t = t.Replace("&", " and ");
            t = NonAlphaNumRegex.Replace(t, " ");
            t = WhitespaceRegex.Replace(t, " ").Trim();

            var tokens = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (tokens.Count > 1 && LeadingArticles.Contains(tokens[0]))
            {
                tokens.RemoveAt(0);
            }

            return string.Join(" ", tokens);
        }

        public static double NameScore(string a, string b)
        {
            var na = NormalizeName(a);
            var nb = NormalizeName(b);

            if (na.Length == 0 || nb.Length == 0)
            {
                return 0;
            }

            if (na == nb)
            {
                return 1.0;
            }

            var ta = na.Split(' ');
            var tb = nb.Split(' ');

            if (ta.OrderBy(x => x).SequenceEqual(tb.OrderBy(x => x)))
            {
                return 0.97;
            }

            var score = Similarity(na, nb);

            if (ta[ta.Length - 1] == tb[tb.Length - 1])
            {
                var fa = string.Concat(ta.Take(ta.Length - 1));
                var fb = string.Concat(tb.Take(tb.Length - 1));

                if (fa.Length > 0 && fb.Length > 0 && fa[0] == fb[0])
                {
                    var conflicting = fa.Length > 1 && fb.Length > 1 && fa != fb && !(fa.StartsWith(fb) || fb.StartsWith(fa));
                    score = Math.Max(score, conflicting ? 0.80 : 0.90);
                }
            }
            else if (score < 0.95)
            {
                score = Math.Min(score, 0.74);
            }

            return Math.Round(score, 3);
        }

        /// <summary>
        /// Title similarity; also compares the part before a subtitle colon so "Dune: Deluxe Edition" matches "Dune".
        /// </summary>
        public static double TitleScore(string a, string b)
        {
            var na = NormalizeTitle(a);
            var nb = NormalizeTitle(b);

            if (na.Length == 0 || nb.Length == 0)
            {
                return 0;
            }

            if (na == nb)
            {
                return 1.0;
            }

            var best = Similarity(na, nb);

            var ma = NormalizeTitle(MainTitle(a));
            var mb = NormalizeTitle(MainTitle(b));

            if (ma.Length > 0 && mb.Length > 0)
            {
                if (ma == mb)
                {
                    best = Math.Max(best, 0.95);
                }
                else
                {
                    best = Math.Max(best, Similarity(ma, nb));
                    best = Math.Max(best, Similarity(na, mb));
                }
            }

            return Math.Round(best, 3);
        }

        /// <summary>
        /// The part of a title before a subtitle colon, e.g. "Snow Crash: A Novel" -> "Snow Crash".
        /// </summary>
        public static string MainTitle(string title)
        {
            var stripped = StripSeriesSuffix(title ?? string.Empty);
            var colon = stripped.IndexOf(':');
            return colon > 0 ? stripped.Substring(0, colon) : stripped;
        }

        /// <summary>
        /// Removes one trailing parenthetical of any kind, e.g. "Just Another Judgement Day (in the Nightside)".
        /// </summary>
        public static string StripTrailingParenthetical(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return title;
            }

            var cleaned = TrailingParentheticalRegex.Replace(title.Trim(), string.Empty).Trim();
            return cleaned.Length > 0 ? cleaned : title.Trim();
        }

        public static string Surname(string name)
        {
            var tokens = NormalizeName(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length > 0 ? tokens[tokens.Length - 1] : string.Empty;
        }

        public static bool SameSurname(string a, string b)
        {
            var sa = Surname(a);
            return sa.Length > 1 && sa == Surname(b);
        }

        /// <summary>
        /// True when the shorter normalized title (at least three words) is a word-boundary prefix of the longer one,
        /// e.g. "Just Another Judgement Day" and "Just Another Judgement Day (in the Nightside)". Short titles never qualify,
        /// so "Dune" does not match "Dune Messiah".
        /// </summary>
        public static bool IsWordPrefix(string a, string b)
        {
            var na = NormalizeTitle(a);
            var nb = NormalizeTitle(b);

            if (na.Length == 0 || nb.Length == 0 || na == nb)
            {
                return false;
            }

            var shorter = na.Length < nb.Length ? na : nb;
            var longer = na.Length < nb.Length ? nb : na;

            return shorter.Split(' ').Length >= 3 && longer.StartsWith(shorter + " ", StringComparison.Ordinal);
        }

        /// <summary>
        /// Normalized Levenshtein similarity in [0, 1].
        /// </summary>
        public static double Similarity(string a, string b)
        {
            if (a == b)
            {
                return 1.0;
            }

            if (a.Length == 0 || b.Length == 0)
            {
                return 0;
            }

            var prev = new int[b.Length + 1];
            var curr = new int[b.Length + 1];

            for (var j = 0; j <= b.Length; j++)
            {
                prev[j] = j;
            }

            for (var i = 1; i <= a.Length; i++)
            {
                curr[0] = i;
                for (var j = 1; j <= b.Length; j++)
                {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }

                var tmp = prev;
                prev = curr;
                curr = tmp;
            }

            return 1.0 - ((double)prev[b.Length] / Math.Max(a.Length, b.Length));
        }
    }
}
