using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Common;
using Microsoft.Playwright;

namespace KMM.Harvester.Extractors.Tortuga.Sites
{
    /// <summary>svitkino.online: власний пошук /search?go=, плеєр tortuga.tw схований у data-b64.</summary>
    public class SvitKino : TortugaSite
    {
        public override string[] Hosts => new[] { "svitkino" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("svitkino.online", true) };
        public override int Order => 3;

        public override bool SupportsImdbSearch => false;

        private static string SearchUrl(string baseDomain, string searchStr) => $"{baseDomain}/search?go={searchStr.Replace(" ", "+")}";

        public override Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
            => DleSearch.GetAsync(client, SearchUrl(baseDomain, searchStr), ct);

        public override string BrowserSearchUrl(string baseDomain, string searchStr) => SearchUrl(baseDomain, searchStr);

        public override List<SearchCard> ParseSearchResults(string content, string baseDomain)
        {
            var allMatches = new List<SearchCard>();
            var seenLinks = new HashSet<string>();

            var skMatches = Regex.Matches(content, @"class=""(?:film-title|title|post-title)""[^>]*>\s*<a href=""([^""]+)"">\s*([^<]+?)\s*(?:<br>\s*<small[^>]*>\s*([^<]+?)\s*</small>)?\s*</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (skMatches.Count == 0) {
                skMatches = Regex.Matches(content, @"href=""(https?:\/\/[^""]+svitkino[^""]+\/(?:film|serial)\/\d+-[^""]+\.html)""[^>]*title=""([^""]+)""", RegexOptions.IgnoreCase);
            }
            foreach (Match m in skMatches) {
                string link = m.Groups[1].Value;
                if (seenLinks.Contains(link)) continue;
                seenLinks.Add(link);

                string rawTitle = m.Groups[2].Value.Trim();
                string rawOrig = m.Groups.Count > 3 && m.Groups[3].Success ? m.Groups[3].Value.Trim() : "";
                allMatches.Add(new SearchCard(link, rawTitle, rawOrig));
            }
            return allMatches;
        }

        // Замість звичайного пошуку плеєра: iframe tortuga.tw закодовані в атрибуті data-b64.
        public override async Task<bool> ExtractPlayersAsync(TortugaExtractor extractor, TortugaPage p)
        {
            bool tortugaLocalFound = false;
            foreach (Match b64m in Regex.Matches(p.PageHtml, @"data-b64=""([^""]+)""")) {
                string decodedUrl = TextUtil.DecodeBase64Safe(b64m.Groups[1].Value);
                if (string.IsNullOrEmpty(decodedUrl)) continue;

                if (decodedUrl.Contains("tortuga.tw")) {
                    HarvesterDB.AddIframeUrl(p.TmdbId, "Tortuga", decodedUrl, p.IsTv);
                    if (await extractor.ProcessIframeAsync(TextUtil.CleanUrl(decodedUrl), p.BaseDomain, p.TmdbId, p.Title, p.Year, p.IsTv)) {
                        AppLogger.Log($"[Tortuga] ✅ Знайдено та розшифровано Base64-iframe на {p.BaseDomain}");
                        tortugaLocalFound = true;
                    }
                }
            }
            return tortugaLocalFound;
        }

        // Без цієї куки сайт (колишній kinoukr) не показує плеєр.
        public override IEnumerable<Cookie> BrowserCookies(Uri uri)
        {
            if (uri.Host.Contains("kinoukr") || uri.Host.Contains("svitkino"))
                yield return new Cookie { Name = "onlyforkinoukr", Value = "1", Domain = uri.Host, Path = "/" };
        }
    }
}
