using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.ImportLists.Goodreads.Listopia
{
    /// <summary>
    /// Parses public Goodreads Listopia HTML pages (rows marked itemtype="http://schema.org/Book").
    /// </summary>
    public static class GoodreadsListopiaParser
    {
        private static readonly Regex RowStartRegex = new Regex(@"<tr[^>]*itemtype=[""']https?://schema\.org/Book[""'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TitleRegex = new Regex(@"<a[^>]*class=[""'][^""']*\bbookTitle\b[^""']*[""'][^>]*href=[""'](?<href>[^""']+)[""'][^>]*>(?<inner>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex TitleHrefFirstRegex = new Regex(@"<a[^>]*href=[""'](?<href>[^""']*/book/show/[^""']+)[""'][^>]*class=[""'][^""']*\bbookTitle\b[^""']*[""'][^>]*>(?<inner>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex AuthorRegex = new Regex(@"<a[^>]*class=[""'][^""']*\bauthorName\b[^""']*[""'][^>]*href=[""'](?<href>[^""']+)[""'][^>]*>(?<inner>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex BookIdRegex = new Regex(@"/book/show/(?<id>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AuthorIdRegex = new Regex(@"/author/show/(?<id>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TagRegex = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex WhitespaceRegex = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex PaginationRegex = new Regex(@"<div[^>]*class=[""'][^""']*\bpagination\b[^""']*[""'][^>]*>(?<inner>.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex PageParamRegex = new Regex(@"[?&](amp;)?page=(?<page>\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<ImportListItemInfo> ParseBooks(string html)
        {
            var items = new List<ImportListItemInfo>();

            if (string.IsNullOrWhiteSpace(html))
            {
                return items;
            }

            var starts = RowStartRegex.Matches(html).Select(m => m.Index).ToList();

            for (var i = 0; i < starts.Count; i++)
            {
                var end = i + 1 < starts.Count ? starts[i + 1] : html.Length;
                var closing = html.IndexOf("</tr>", starts[i], StringComparison.OrdinalIgnoreCase);
                if (closing > 0 && closing < end)
                {
                    end = closing;
                }

                var row = html.Substring(starts[i], end - starts[i]);
                var item = ParseRow(row);
                if (item != null)
                {
                    items.Add(item);
                }
            }

            return items;
        }

        public static ImportListItemInfo ParseRow(string row)
        {
            var title = TitleRegex.Match(row);
            if (!title.Success)
            {
                title = TitleHrefFirstRegex.Match(row);
            }

            if (!title.Success)
            {
                return null;
            }

            var bookId = BookIdRegex.Match(title.Groups["href"].Value);
            var titleText = CleanText(title.Groups["inner"].Value);

            if (!bookId.Success || string.IsNullOrWhiteSpace(titleText))
            {
                return null;
            }

            var author = AuthorRegex.Match(row);
            string authorName = null;
            string authorId = null;

            if (author.Success)
            {
                authorName = CleanText(author.Groups["inner"].Value);
                var authorIdMatch = AuthorIdRegex.Match(author.Groups["href"].Value);
                authorId = authorIdMatch.Success ? authorIdMatch.Groups["id"].Value : null;
            }

            return new ImportListItemInfo
            {
                Book = GoodreadsHardcoverNameMatcher.StripSeriesSuffix(titleText),
                EditionGoodreadsId = bookId.Groups["id"].Value,
                Author = string.IsNullOrWhiteSpace(authorName) ? null : authorName,
                AuthorGoodreadsId = authorId
            };
        }

        /// <summary>
        /// Highest page number linked from the pagination block (1 when there is no pagination).
        /// </summary>
        public static int ParseMaxPage(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return 1;
            }

            var pagination = PaginationRegex.Match(html);
            if (!pagination.Success)
            {
                return 1;
            }

            var inner = pagination.Groups["inner"].Value;
            var max = 1;

            foreach (Match m in PageParamRegex.Matches(inner))
            {
                if (int.TryParse(m.Groups["page"].Value, out var page))
                {
                    max = Math.Max(max, page);
                }
            }

            foreach (Match m in Regex.Matches(inner, @">\s*(?<page>\d+)\s*<"))
            {
                if (int.TryParse(m.Groups["page"].Value, out var page))
                {
                    max = Math.Max(max, page);
                }
            }

            return max;
        }

        public static string BuildPageUrl(string listUrl, int page)
        {
            var url = listUrl.Trim();
            var hash = url.IndexOf('#');
            if (hash >= 0)
            {
                url = url.Substring(0, hash);
            }

            url = Regex.Replace(url, @"([?&])page=\d+&?", "$1").TrimEnd('?', '&');

            if (page <= 1)
            {
                return url;
            }

            return url + (url.Contains('?') ? "&" : "?") + "page=" + page;
        }

        private static string CleanText(string html)
        {
            var text = TagRegex.Replace(html ?? string.Empty, " ");
            text = WebUtility.HtmlDecode(text);
            return WhitespaceRegex.Replace(text, " ").Trim();
        }
    }
}
