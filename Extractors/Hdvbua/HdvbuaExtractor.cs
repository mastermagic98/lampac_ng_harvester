using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Common;
using KMM.Harvester.Extractors.Hdvbua;

namespace KMM.Harvester.Extractors
{
    /// <summary>
    /// Hdvbua: шукає фільм на сайтах із плеєром hdvbua.
    /// Тут спільний порядок роботи. Усе, що стосується конкретного сайту, лежить
    /// в Extractors/Hdvbua/Sites/*.cs (див. HdvbuaSite), плеєр — в HdvbuaExtractor.Player.cs.
    /// </summary>
    public partial class HdvbuaExtractor : IExtractor {
        private readonly HttpClient _client;
        public HdvbuaExtractor(HttpClient client) { _client = client; }

        private static bool NeedsBrowser(string html) =>
            string.IsNullOrEmpty(html) || html.Contains("Cloudflare") || html.Contains("Just a moment") || html.Contains("DDoS");

        private Task<string> GetHtmlWithPlaywrightAsync(string url) =>
            HeadlessBrowser.GetHtmlAsync(url, HeadlessBrowser.EdgeHeaders(), HeadlessBrowser.LooksLikeChallenge);

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle) {
            if (domain.Contains("enable_balancer")) return false;

            string baseDomain = domain.TrimEnd('/');
            var site = HdvbuaSite.For(baseDomain);
            string searchStr = query;
            bool isImdbSearch = false;

            if ((query == cleanTitle || query.StartsWith("tt")) && !string.IsNullOrEmpty(imdbId) && imdbId.StartsWith("tt")) {
                searchStr = imdbId;
                isImdbSearch = true;
            } else if (query == origTitle && query.Contains(":")) {
                searchStr = query.Split(':')[0].Trim();
            }

            var entry = HarvesterDB.GetEntry(tmdbId, isTv);
            if (entry != null && entry.IframeUrls.TryGetValue("Hdvbua", out string directIframe)) {
                AppLogger.Log($"[Hdvbua] ⚡ Швидке оновлення за прямим посиланням: {directIframe}");
                if (await ProcessIframe(directIframe, baseDomain, tmdbId, title, year, isTv)) {
                    return true;
                }
                AppLogger.Log($"[Hdvbua] ⚠️ Пряме посилання застаріло. Перехід до класичного пошуку...");
            }

            if (isImdbSearch && !site.SupportsImdbSearch) return false;

            bool found = false;

            try {
                _client.DefaultRequestHeaders.Clear();
                _client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                _client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
                _client.DefaultRequestHeaders.Add("Origin", baseDomain);
                _client.DefaultRequestHeaders.Add("Referer", baseDomain + "/");

                string html = "";

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                    try { html = await site.SearchAsync(_client, baseDomain, searchStr, isImdbSearch, cts.Token); }
                    catch { html = "Cloudflare"; }
                }

                if (NeedsBrowser(html)) {
                    AppLogger.Log($"[Hdvbua] 🛡️ Захист на {baseDomain}. Запуск Playwright...");
                    html = await GetHtmlWithPlaywrightAsync(site.BrowserSearchUrl(baseDomain, searchStr));
                }

                if (string.IsNullOrEmpty(html)) {
                    AppLogger.Log($"[Hdvbua] ⚠️ Порожня відповідь при пошуку на {baseDomain}");
                    return false;
                }

                AppLogger.Log($"[Hdvbua] 🌐 Завантажено {html.Length} байт з {baseDomain}");

                string searchMainContent = html;
                int searchAsideIdx = html.IndexOf("<aside");
                if (searchAsideIdx > 0 && site.StripAside) {
                    searchMainContent = html.Substring(0, searchAsideIdx);
                }

                var allMatches = site.ParseSearchResults(searchMainContent, baseDomain);

                AppLogger.Log($"[Hdvbua] 🔗 Знайдено посилань: {allMatches.Count}");

                foreach (var m in allMatches) {
                    try {
                        string urlRaw = m.Link;
                        string url = urlRaw.StartsWith("http") ? urlRaw : baseDomain + urlRaw;

                        if (!isImdbSearch && !TitleMatch.CardMatches(m, cleanTitle, origTitle, title)) continue;

                        AppLogger.Log($"[Hdvbua] 📥 Перевірка сторінки: {url}");
                        string pageHtml = "";

                        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                            try { pageHtml = await _client.GetStringAsync(url, cts.Token); }
                            catch { pageHtml = "Cloudflare"; }
                        }

                        if (NeedsBrowser(pageHtml)) {
                            pageHtml = await GetHtmlWithPlaywrightAsync(url);
                        }

                        string pageMainContent = pageHtml;
                        int asideIdx = pageHtml.IndexOf("<aside");
                        if (asideIdx > 0 && site.StripAside) {
                            pageMainContent = pageHtml.Substring(0, asideIdx);
                        }

                        var check = PageCheck.Build(pageMainContent, pageHtml, cleanTitle, origTitle, title, tmdbId, imdbId, year, isImdbSearch);
                        if (!site.AcceptPage(check)) continue;

                        string safeHtml = Regex.Replace(pageMainContent, @"<div[^>]*id=['""]trailer_place['""][^>]*>.*?<\/div>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);

                        var iframeMatches = Regex.Matches(safeHtml, @"(?:<iframe|<video|<div)[^>]+(?:src|data-src|data-iframe|data-player-url|data-player-backup-url)=['""]([^'""]*(?:hdvbua|uaserials)[^'""]*)['""]", RegexOptions.IgnoreCase);

                        foreach (Match im in iframeMatches) {
                            string src = im.Groups[1].Value;
                            if (src.StartsWith("//")) src = "https:" + src;
                            if (src.Contains("youtube") || src.Contains("trailer") || src.Contains("tr=1")) continue;

                            HarvesterDB.AddIframeUrl(tmdbId, "Hdvbua", src, isTv);

                            if (await ProcessIframe(src, baseDomain, tmdbId, title, year, isTv)) {
                                found = true;
                                AppLogger.Log($"[Hdvbua] ✅ Знайдено плеєр на {baseDomain}");
                                break;
                            }
                        }
                        if (found) break;
                    } catch { continue; }
                }
                return found;
            } catch { return false; }
        }
    }
}
