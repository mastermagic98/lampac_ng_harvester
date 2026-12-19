using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Ashdi
{
    /// <summary>
    /// Сайт, на якому ASHDI шукає плеєр ashdi.vip. Тут поведінка звичайного DLE-сайту;
    /// файл у Sites/ перевизначає лише те, чим його сайт відрізняється.
    /// Адреса, для якої немає файлу в Sites/, обробляється саме так, як описано тут.
    /// </summary>
    public abstract class AshdiSite : SiteBase
    {
        /// <summary>Сайт за замовчуванням для адрес без власного файлу.</summary>
        public static readonly AshdiSite Generic = new GenericAshdiSite();

        public static AshdiSite For(string url) => SiteRegistry<AshdiSite>.Find(url, Generic);

        /// <summary>Чи шукати на сайті за IMDb-ідентифікатором (tt...).</summary>
        public virtual bool SupportsImdbSearch => false;

        /// <summary>Пошук звичайним HTTP-запитом. Повертає HTML або "Cloudflare" при помилці.</summary>
        public virtual Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
            => DleSearch.PostAsync(client, baseDomain, searchStr, ct);

        /// <summary>Адреса пошуку для браузера, якщо сайт показав захист.</summary>
        public virtual string BrowserSearchUrl(string baseDomain, string searchStr)
            => DleSearch.GetUrl(baseDomain, searchStr);

        /// <summary>Чи може серіал лежати на сторінці з /film/ у шляху.</summary>
        public virtual bool AllowFilmPagesForTv => false;

        /// <summary>Чи сторінка — саме той фільм (за назвою, TMDB, IMDb, роком).</summary>
        public virtual bool AcceptPage(PageCheck page) => page.AnyMatch;

        /// <summary>
        /// Сайт віддає плеєр Ashdi через свій API (Makhno, Kinostrain), а не через пошук DLE.
        /// Тоді замість пошуку викликається ResolveDirectAsync.
        /// </summary>
        public virtual bool IsDirect => false;

        /// <summary>Плеєр через API сайту. null — не знайдено. Викликається лише коли IsDirect.</summary>
        public virtual Task<AshdiDirectResult> ResolveDirectAsync(HttpClient client, string baseDomain, AshdiQuery q, CancellationToken ct)
            => Task.FromResult<AshdiDirectResult>(null);

        /// <summary>Додаткові адреси плеєрів зі сторінки, які пробуються перед звичайними iframe.</summary>
        public virtual IEnumerable<string> ExtraPlayerUrls(string pageHtml) => Enumerable.Empty<string>();

        // ---------------- Розбір результатів пошуку DLE ----------------

        // Посилання на сторінку фільму/серіалу DLE: /{розділ}/{id}-{slug}.html або /{id}-{slug}.html,
        // відносне чи абсолютне. Розділ довільний (filmy, serialy, anime, doramy, multfilm...).
        protected static readonly Regex ContentLinkRegex = new Regex(
            @"href=[""']((?:https?:)?(?://[^""'/\s]+)?/(?:[\w-]+/)*\d+-[^""'/?#\s]+\.html)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        protected static readonly string[] NonContentSections = { "/novyny/", "/news/", "/tag/", "/xfsearch/", "/user/", "/page/", "/statti/", "/blog/" };

        protected static bool IsContentLink(string link, string baseDomain)
        {
            string lower = link.ToLowerInvariant();
            foreach (var s in NonContentSections) if (lower.Contains(s)) return false;
            if (lower.StartsWith("http") || lower.StartsWith("//")) {
                try {
                    var host = new Uri(lower.StartsWith("//") ? "https:" + lower : lower).Host.Replace("www.", "");
                    var baseHost = new Uri(baseDomain).Host.Replace("www.", "");
                    if (!host.Equals(baseHost, StringComparison.OrdinalIgnoreCase)) return false;
                } catch { return false; }
            }
            return true;
        }

        /// <summary>Картки з результатів пошуку (content — уже без шапки, від #dle-content).</summary>
        public virtual List<SearchCard> ParseSearchResults(string content, string baseDomain, bool nothingFound)
        {
            var allMatches = new List<SearchCard>();
            var seenLinks = new HashSet<string>();

            var shortItems = Regex.Matches(content, @"class=""(?:short-item|movie-item|th-item)[^>]*>(.*?)<\/div>\s*<\/div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

            foreach (Match item in shortItems) {
                string block = item.Groups[1].Value;
                var linkMatch = ContentLinkRegex.Match(block);
                if (!linkMatch.Success) continue;

                string link = linkMatch.Groups[1].Value;
                if (!IsContentLink(link, baseDomain) || seenLinks.Contains(link)) continue;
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

            // Картки не розпізнано (змінилась верстка) — беремо всі посилання на сторінки фільмів.
            if (allMatches.Count == 0 && !nothingFound) {
                foreach (Match am in ContentLinkRegex.Matches(content)) {
                    string link = am.Groups[1].Value;
                    if (!IsContentLink(link, baseDomain) || seenLinks.Contains(link)) continue;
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
                        // Текст самого посилання (напр. "Венздей 8.1 Венздей 2022 · США").
                        int aEnd = content.IndexOf("</a>", am.Index, StringComparison.OrdinalIgnoreCase);
                        int tagEnd = content.IndexOf('>', am.Index);
                        if (aEnd > 0 && tagEnd > 0 && tagEnd < aEnd && aEnd - tagEnd < 3000) {
                            string inner = Regex.Replace(content.Substring(tagEnd + 1, aEnd - tagEnd - 1), "<.*?>", " ", RegexOptions.Singleline);
                            inner = Regex.Replace(System.Net.WebUtility.HtmlDecode(inner), @"\s+", " ").Trim();
                            if (!string.IsNullOrEmpty(inner)) rawTitle = inner;
                        }
                    }

                    if (string.IsNullOrEmpty(rawTitle)) {
                        var tMatch = Regex.Match(block, @"(?:title|alt)=""([^""]+)""");
                        if (tMatch.Success) rawTitle = tMatch.Groups[1].Value.Trim();
                    }

                    allMatches.Add(new SearchCard(link, rawTitle, rawOrig));
                }
            }

            return allMatches;
        }
    }

    /// <summary>Будь-яка адреса ASHDI, для якої немає окремого файлу сайту.</summary>
    public sealed class GenericAshdiSite : AshdiSite
    {
        public override string[] Hosts => Array.Empty<string>();
    }
}
