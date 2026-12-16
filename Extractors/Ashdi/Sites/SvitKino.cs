using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Extractors.Common;
using Microsoft.Playwright;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>svitkino.online: власний пошук /search?go=, плеєри сховані в data-b64.</summary>
    public class SvitKino : AshdiSite
    {
        public override string[] Hosts => new[] { "svitkino" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("svitkino.online", false) };
        public override int Order => 3;

        private static string SearchUrl(string baseDomain, string searchStr) => $"{baseDomain}/search?go={searchStr.Replace(" ", "+")}";

        public override Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
            => DleSearch.GetAsync(client, SearchUrl(baseDomain, searchStr), ct);

        public override string BrowserSearchUrl(string baseDomain, string searchStr) => SearchUrl(baseDomain, searchStr);

        public override List<SearchCard> ParseSearchResults(string content, string baseDomain, bool nothingFound)
        {
            var allMatches = new List<SearchCard>();
            var seenLinks = new HashSet<string>();

            var skMatches = Regex.Matches(content, @"class=""(?:film-title|title|post-title)""[^>]*>\s*<a href=""([^""]+)"">\s*([^<]+?)\s*(?:<br>\s*<small[^>]*>\s*([^<]+?)\s*</small>)?\s*</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (skMatches.Count == 0) {
                skMatches = Regex.Matches(content, @"href=""(https?:\/\/[^""]+svitkino[^""]+\/(?:film|serial)\/\d+-[^""]+\.html)""[^>]*title=""([^""]+)""", RegexOptions.IgnoreCase);
            }
            foreach (Match sm in skMatches) {
                string link = sm.Groups[1].Value;
                if (seenLinks.Contains(link)) continue;
                seenLinks.Add(link);

                string rawTitle = sm.Groups[2].Value.Trim();
                string rawOrig = sm.Groups.Count > 3 && sm.Groups[3].Success ? sm.Groups[3].Value.Trim() : "";
                allMatches.Add(new SearchCard(link, rawTitle, rawOrig));
            }
            return allMatches;
        }

        // Плеєри на сторінці закодовані в атрибуті data-b64.
        public override IEnumerable<string> ExtraPlayerUrls(string pageHtml)
        {
            foreach (Match b64m in Regex.Matches(pageHtml, @"data-b64=""([^""]+)""")) {
                string decodedUrl = TextUtil.DecodeBase64Safe(b64m.Groups[1].Value);
                if (!string.IsNullOrEmpty(decodedUrl) && decodedUrl.Contains("ashdi.vip")) yield return decodedUrl;
            }
        }

        // Без цієї куки сайт (колишній kinoukr) не показує плеєр.
        public override IEnumerable<Cookie> BrowserCookies(Uri uri)
        {
            if (uri.Host.Contains("kinoukr") || uri.Host.Contains("svitkino"))
                yield return new Cookie { Name = "onlyforkinoukr", Value = "1", Domain = uri.Host, Path = "/" };
        }
    }
}
