using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Tortuga
{
    /// <summary>Сторінка фільму, на якій шукається плеєр Tortuga.</summary>
    public class TortugaPage
    {
        public string PageHtml;
        public string BaseDomain;
        public long TmdbId;
        public string Title;
        public int Year;
        public bool IsTv;
    }

    /// <summary>
    /// Сайт, на якому Tortuga шукає плеєр. Тут поведінка звичайного DLE-сайту;
    /// файл у Sites/ перевизначає лише те, чим його сайт відрізняється.
    /// </summary>
    public abstract class TortugaSite : SiteBase
    {
        public static readonly TortugaSite Generic = new GenericTortugaSite();

        public static TortugaSite For(string url) => SiteRegistry<TortugaSite>.Find(url, Generic);

        /// <summary>Чи шукати на сайті за IMDb-ідентифікатором (tt...).</summary>
        public virtual bool SupportsImdbSearch => true;

        /// <summary>Пошук звичайним HTTP-запитом. Повертає HTML або "Cloudflare" при помилці.</summary>
        public virtual Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
            => DleSearch.PostAsync(client, baseDomain, searchStr, ct);

        /// <summary>Адреса пошуку для браузера, якщо сайт показав захист.</summary>
        public virtual string BrowserSearchUrl(string baseDomain, string searchStr)
            => DleSearch.GetUrl(baseDomain, searchStr, withResultFrom: false);

        /// <summary>Чи сторінка — саме той фільм.</summary>
        public virtual bool AcceptPage(PageCheck page) => page.AnyMatch;

        /// <summary>Знаходить і зберігає плеєр зі сторінки фільму. true — плеєр знайдено.</summary>
        public virtual Task<bool> ExtractPlayersAsync(TortugaExtractor extractor, TortugaPage page)
            => extractor.ExtractPlayersFromPageAsync(page);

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

                    var uasTitleMatch = Regex.Match(block, @"class=""(?:th-title|uas-card__title|th-item__title|title|movie-item__title)[^""]*""[^>]*>(.*?)<\/(?:span|div)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    var uasOrigMatch = Regex.Match(block, @"class=""(?:th-title-oname|uas-card__orig|th-item__orig|movie-item__meta)[^""]*""[^>]*>(.*?)<\/(?:span|div)>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

                    if (uasTitleMatch.Success) {
                        rawTitle = Regex.Replace(uasTitleMatch.Groups[1].Value, "<.*?>", "").Trim();
                        if (uasOrigMatch.Success) rawOrig = Regex.Replace(uasOrigMatch.Groups[1].Value, "<.*?>", "").Trim();
                    } else {
                        var titleMatch = Regex.Match(block, @"class=""[^""]*(th-title|movie-item__title)[^""]*""[^>]*>([^<]+)<\/div>", RegexOptions.IgnoreCase);
                        if (titleMatch.Success) rawTitle = titleMatch.Groups[2].Value.Trim();

                        var origTitleMatch = Regex.Match(block, @"class=""[^""]*(th-title-oname|movie-item__meta)[^""]*""[^>]*>([^<]+)<\/div>", RegexOptions.IgnoreCase);
                        if (origTitleMatch.Success) rawOrig = origTitleMatch.Groups[2].Value.Trim();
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

    /// <summary>Будь-яка адреса Tortuga, для якої немає окремого файлу сайту.</summary>
    public sealed class GenericTortugaSite : TortugaSite
    {
        public override string[] Hosts => Array.Empty<string>();
    }
}
