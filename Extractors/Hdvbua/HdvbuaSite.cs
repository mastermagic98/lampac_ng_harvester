using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Hdvbua
{
    /// <summary>
    /// Сайт, на якому Hdvbua шукає плеєр hdvbua. Тут поведінка звичайного DLE-сайту;
    /// файл у Sites/ перевизначає лише те, чим його сайт відрізняється.
    /// </summary>
    public abstract class HdvbuaSite : SiteBase
    {
        public static readonly HdvbuaSite Generic = new GenericHdvbuaSite();

        public static HdvbuaSite For(string url) => SiteRegistry<HdvbuaSite>.Find(url, Generic);

        /// <summary>Чи шукати на сайті за IMDb-ідентифікатором (tt...).</summary>
        public virtual bool SupportsImdbSearch => true;

        /// <summary>Пошук звичайним HTTP-запитом. Повертає HTML або "Cloudflare" при помилці.</summary>
        public virtual Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
            => DleSearch.PostAsync(client, baseDomain, searchStr, ct);

        /// <summary>Адреса пошуку для браузера, якщо сайт показав захист.</summary>
        public virtual string BrowserSearchUrl(string baseDomain, string searchStr)
            => DleSearch.GetUrl(baseDomain, searchStr);

        /// <summary>Чи відрізати бічну колонку (&lt;aside&gt;), щоб не ловити посилання звідти.</summary>
        public virtual bool StripAside => true;

        /// <summary>Чи сторінка — саме той фільм.</summary>
        public virtual bool AcceptPage(PageCheck page) => page.AnyMatch;

        private const string LinkPattern = @"href=""(https?:\/\/[^""]+\/(?:(?:films|series|serials|film|multfilm|serie)\/)?\d+-[^""]+\.html|\/(?:(?:films|series|serials|film|multfilm|serie)\/)?\d+-[^""]+\.html)""";

        /// <summary>Картки з результатів пошуку.</summary>
        public virtual List<SearchCard> ParseSearchResults(string content, string baseDomain)
        {
            var allMatches = new List<SearchCard>();
            var seenLinks = new HashSet<string>();

            var shortItems = Regex.Matches(content, @"class=""(?:short-item|movie-item|th-item)[^>]*>(.*?)<\/div>\s*<\/div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (shortItems.Count > 0) {
                foreach (Match item in shortItems) {
                    string block = item.Groups[1].Value;
                    var linkMatch = Regex.Match(block, LinkPattern);
                    if (!linkMatch.Success) continue;

                    string link = linkMatch.Groups[1].Value;
                    if (seenLinks.Contains(link)) continue;
                    seenLinks.Add(link);

                    string rawTitle = "";
                    string rawOrig = "";

                    var titleMatch = Regex.Match(block, @"class=""(?:th-title|uas-card__title|th-item__title|title|movie-item__title)[^""]*""[^>]*>(.*?)<\/(?:span|div)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    var origTitleMatch = Regex.Match(block, @"class=""(?:th-title-oname|uas-card__orig|th-item__orig|movie-item__meta)[^""]*""[^>]*>(.*?)<\/(?:span|div)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

                    if (titleMatch.Success) {
                        rawTitle = Regex.Replace(titleMatch.Groups[1].Value, "<.*?>", "").Trim();
                        if (origTitleMatch.Success) rawOrig = Regex.Replace(origTitleMatch.Groups[1].Value, "<.*?>", "").Trim();
                    }

                    if (string.IsNullOrEmpty(rawTitle)) {
                        var imgTitleMatch = Regex.Match(block, @"alt=""([^""]+)""");
                        if (imgTitleMatch.Success) rawTitle = imgTitleMatch.Groups[1].Value.Trim();
                    }

                    allMatches.Add(new SearchCard(link, rawTitle, rawOrig));
                }
            } else {
                foreach (Match am in Regex.Matches(content, LinkPattern)) {
                    string link = am.Groups[1].Value;
                    if (link.Contains("tag/") || link.Contains("xfsearch/") || seenLinks.Contains(link)) continue;
                    seenLinks.Add(link);

                    int startIdx = Math.Max(0, am.Index - 250);
                    int length = Math.Min(1500, content.Length - startIdx);
                    string block = content.Substring(startIdx, length);

                    string rawTitle = "";
                    string rawOrig = "";

                    var titleMatch = Regex.Match(block, @"class=""(?:th-title|uas-card__title|th-item__title|title|movie-item__title)[^""]*""[^>]*>(.*?)<\/(?:span|div)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    var origTitleMatch = Regex.Match(block, @"class=""(?:th-title-oname|uas-card__orig|th-item__orig|movie-item__meta)[^""]*""[^>]*>(.*?)<\/(?:span|div)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

                    if (titleMatch.Success) {
                        rawTitle = Regex.Replace(titleMatch.Groups[1].Value, "<.*?>", "").Trim();
                        if (origTitleMatch.Success) rawOrig = Regex.Replace(origTitleMatch.Groups[1].Value, "<.*?>", "").Trim();
                    }

                    if (string.IsNullOrEmpty(rawTitle)) {
                        var tMatch = Regex.Match(block, @"title=""([^""]+)""");
                        if (tMatch.Success) rawTitle = tMatch.Groups[1].Value.Trim();
                    }

                    allMatches.Add(new SearchCard(link, rawTitle, rawOrig));
                }
            }
            return allMatches;
        }
    }

    /// <summary>Будь-яка адреса Hdvbua, для якої немає окремого файлу сайту.</summary>
    public sealed class GenericHdvbuaSite : HdvbuaSite
    {
        public override string[] Hosts => Array.Empty<string>();
    }
}
