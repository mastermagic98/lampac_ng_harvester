using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Common;
using KMM.Harvester.Extractors.Tortuga;

namespace KMM.Harvester.Extractors
{
    /// <summary>
    /// Tortuga: шукає фільм на сайтах із плеєром tortuga.tw.
    /// Тут спільний порядок роботи. Усе, що стосується конкретного сайту, лежить
    /// в Extractors/Tortuga/Sites/*.cs (див. TortugaSite), плеєр — в TortugaExtractor.Player.cs,
    /// розшифрування — в TortugaExtractor.Crypto.cs.
    /// </summary>
    public partial class TortugaExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public TortugaExtractor(HttpClient client)
        {
            _client = client;
        }

        private static bool NeedsBrowser(string html) =>
            string.IsNullOrEmpty(html) || html.Contains("Cloudflare") || html.Contains("Just a moment") || html.Contains("DDoS");

        private Task<string> GetHtmlWithPlaywrightAsync(string url) =>
            HeadlessBrowser.GetHtmlAsync(url, HeadlessBrowser.EdgeHeaders(), HeadlessBrowser.LooksLikeChallenge, SiteRegistry<TortugaSite>.BrowserCookies(url));

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            if (domain.Contains("enable_balancer")) return false;

            string baseDomain = domain.TrimEnd('/');
            var site = TortugaSite.For(baseDomain);
            string searchStr = query;
            bool isImdbSearch = false;

            if ((query == cleanTitle || query.StartsWith("tt")) && !string.IsNullOrEmpty(imdbId) && imdbId.StartsWith("tt")) {
                searchStr = imdbId;
                isImdbSearch = true;
            } else if (query == origTitle && query.Contains(":")) {
                searchStr = query.Split(':')[0].Trim();
            }

            if (isImdbSearch && !site.SupportsImdbSearch) return false;
            if (string.IsNullOrWhiteSpace(searchStr)) return false;

            bool found = false;

            try
            {
                _client.DefaultRequestHeaders.Remove("Origin");
                _client.DefaultRequestHeaders.Remove("Referer");
                _client.DefaultRequestHeaders.Add("Origin", baseDomain);
                _client.DefaultRequestHeaders.Add("Referer", baseDomain + "/");

                string html = "";

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                    try { html = await site.SearchAsync(_client, baseDomain, searchStr, isImdbSearch, cts.Token); }
                    catch { html = "Cloudflare"; }
                }

                if (NeedsBrowser(html)) {
                    AppLogger.Log($"[Tortuga] 🛡️ Захист (Cloudflare) на {baseDomain}. Запуск смарт-обходу...");
                    html = await GetHtmlWithPlaywrightAsync(site.BrowserSearchUrl(baseDomain, searchStr));
                }

                if (string.IsNullOrEmpty(html)) return false;

                var allMatches = site.ParseSearchResults(html, baseDomain);

                foreach (var m in allMatches)
                {
                    try {
                        if (!isImdbSearch && !TitleMatch.CardMatches(m, cleanTitle, origTitle, title)) continue;

                        string link = m.Link;
                        string candidateUrl = link.StartsWith("http") ? link : baseDomain + (link.StartsWith("/") ? link : "/" + link);
                        string pageHtml = "";

                        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                            try { pageHtml = await _client.GetStringAsync(candidateUrl, cts.Token); }
                            catch { pageHtml = "Cloudflare"; }
                        }

                        if (NeedsBrowser(pageHtml)) {
                            pageHtml = await GetHtmlWithPlaywrightAsync(candidateUrl);
                        }

                        var check = PageCheck.Build(pageHtml, pageHtml, cleanTitle, origTitle, title, tmdbId, imdbId, year, isImdbSearch);
                        if (!site.AcceptPage(check)) continue;

                        var page = new TortugaPage { PageHtml = pageHtml, BaseDomain = baseDomain, TmdbId = tmdbId, Title = title, Year = year, IsTv = isTv };
                        if (await site.ExtractPlayersAsync(this, page)) {
                            found = true;
                            break;
                        }
                    } catch { continue; }
                }
                return found;
            }
            catch (Exception ex) { AppLogger.Log($"[DIAG Tortuga ФАТАЛЬНА ПОМИЛКА] {ex.Message}"); return false; }
        }
    }
}
