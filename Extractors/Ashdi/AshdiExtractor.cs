using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Ashdi;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors
{
    /// <summary>
    /// ASHDI: шукає фільм на сайтах із плеєром ashdi.vip.
    /// Тут спільний порядок роботи. Усе, що стосується конкретного сайту, лежить
    /// в Extractors/Ashdi/Sites/*.cs (див. AshdiSite), плеєр — в AshdiExtractor.Player.cs.
    /// </summary>
    public partial class AshdiExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public AshdiExtractor(HttpClient client) {
            _client = client;
        }

        private static bool IsProtectionPage(string html) => CfBrowser.IsProtectionPage(html);

        private static string GetPageTitle(string html) => CfBrowser.GetPageTitle(html);

        private static bool IsNothingFoundPage(string html) {
            if (string.IsNullOrEmpty(html)) return false;
            return html.IndexOf("не дав жодних результатів", StringComparison.OrdinalIgnoreCase) >= 0
                || html.IndexOf("не дал никаких результатов", StringComparison.OrdinalIgnoreCase) >= 0
                || html.IndexOf("нічого не знайдено", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // Зберігає сторінку пошуку, на якій не знайшлося посилань, щоб її можна було переглянути.
        private static string SaveDebugHtml(string baseDomain, string html) {
            try {
                string dir = "database/Harvester/debug";
                if (!System.IO.Directory.Exists(dir)) System.IO.Directory.CreateDirectory(dir);
                string host = Regex.Replace(new Uri(baseDomain).Host, @"[^\w\.-]", "_");
                string path = System.IO.Path.Combine(dir, $"ashdi_search_{host}.html");
                System.IO.File.WriteAllText(path, html ?? "", Encoding.UTF8);
                return path;
            } catch { return null; }
        }

        private async Task<string> GetHtmlWithPlaywrightAsync(string url) {
            // Спершу headed Chrome у Xvfb: він проходить Cloudflare Turnstile і пам'ятає cf_clearance.
            string cfHtml = await CfBrowser.GetHtmlAsync(url, 45, "[ASHDI]");
            if (cfHtml != null) return cfHtml;

            // Запасний шлях: headless Playwright із NG.
            // User-Agent і sec-ch-ua не підміняємо: розбіжність із реальним браузером Cloudflare бачить одразу.
            var dictHeaders = new Dictionary<string, string> {
                { "accept-language", "uk,en;q=0.9,en-GB;q=0.8,en-US;q=0.7" }
            };
            return await HeadlessBrowser.GetHtmlAsync(url, dictHeaders, IsProtectionPage, SiteRegistry<AshdiSite>.BrowserCookies(url), "[ASHDI]");
        }

        // Сайти з API (Makhno, Kinostrain): пошук DLE не потрібен, сайт сам каже, де плеєр.
        private async Task<bool> ExtractDirectAsync(AshdiSite site, string baseDomain, AshdiQuery q) {
            if (q.IsImdbSearch && !site.SupportsImdbSearch) return false;
            if (!q.IsImdbSearch && string.IsNullOrWhiteSpace(q.Query)) return false;

            AshdiDirectResult res;
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20))) {
                try { res = await site.ResolveDirectAsync(_client, baseDomain, q, cts.Token); }
                catch (Exception ex) {
                    AppLogger.Log($"[ASHDI] ⚠️ {baseDomain}: {ex.Message}");
                    return false;
                }
            }
            if (res == null) return false;

            if (!string.IsNullOrEmpty(res.StreamJson)) {
                HarvesterDB.AddStream(q.TmdbId, q.Title, q.Year, res.StreamJson, "ASHDI", q.IsTv);
                AppLogger.Log($"[ASHDI] ✅ Знайдено через API {baseDomain}{(string.IsNullOrEmpty(res.Summary) ? "" : $" ({res.Summary})")}");
                return true;
            }

            if (!string.IsNullOrEmpty(res.PlayerUrl)) {
                HarvesterDB.AddIframeUrl(q.TmdbId, "ASHDI", res.PlayerUrl, q.IsTv);
                if (await ExtractFromIframeAsync(res.PlayerUrl, q.TmdbId, q.Title, q.Year, q.IsTv)) {
                    AppLogger.Log($"[ASHDI] ✅ Знайдено плеєр через {baseDomain}: {res.PlayerUrl}");
                    return true;
                }
            }
            return false;
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle) {
            if (domain.Contains("enable_balancer")) return false;

            string baseDomain = domain.TrimEnd('/');
            var site = AshdiSite.For(baseDomain);
            string searchStr = query;
            bool isImdbSearch = false;

            if ((query == cleanTitle || query.StartsWith("tt")) && !string.IsNullOrEmpty(imdbId) && imdbId.StartsWith("tt")) {
                searchStr = imdbId;
                isImdbSearch = true;
            } else if (query == origTitle && query.Contains(":")) {
                searchStr = query.Split(':')[0].Trim();
            }

            var entry = HarvesterDB.GetEntry(tmdbId, isTv);
            if (entry != null && entry.IframeUrls.TryGetValue("ASHDI", out string directIframe)) {
                AppLogger.Log($"[ASHDI] ⚡ Швидке оновлення за прямим посиланням: {directIframe}");
                if (await ExtractFromIframeAsync(directIframe, tmdbId, title, year, isTv)) {
                    return true;
                }
                AppLogger.Log($"[ASHDI] ⚠️ Пряме посилання застаріло. Перехід до класичного пошуку...");
            }

            if (site.IsDirect) {
                return await ExtractDirectAsync(site, baseDomain, new AshdiQuery {
                    Query = searchStr, IsImdbSearch = isImdbSearch, ImdbId = imdbId, TmdbId = tmdbId,
                    Title = title, OrigTitle = origTitle, CleanTitle = cleanTitle, Year = year, IsTv = isTv
                });
            }

            if (isImdbSearch && !site.SupportsImdbSearch) {
                return false;
            }

            if (string.IsNullOrWhiteSpace(searchStr)) return false;

            bool found = false;

            try {
                _client.DefaultRequestHeaders.Clear();
                _client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                _client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
                _client.DefaultRequestHeaders.Add("Origin", baseDomain);
                _client.DefaultRequestHeaders.Add("Referer", baseDomain + "/");

                string html = "";

                // Сайт уже показував перевірку Cloudflare: HttpClient її не пройде, одразу йдемо браузером.
                if (CfBrowser.IsKnownProtected(baseDomain)) html = "Cloudflare";
                else using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                    try { html = await site.SearchAsync(_client, baseDomain, searchStr, isImdbSearch, cts.Token); }
                    catch { html = "Cloudflare"; }
                }

                if (IsProtectionPage(html)) {
                    AppLogger.Log($"[ASHDI] 🛡️ Захист на {baseDomain}. Запуск Playwright...");
                    html = await GetHtmlWithPlaywrightAsync(site.BrowserSearchUrl(baseDomain, searchStr));
                }

                if (string.IsNullOrEmpty(html)) {
                    AppLogger.Log($"[ASHDI] ⚠️ Порожня відповідь при пошуку на {baseDomain}");
                    return false;
                }

                if (IsProtectionPage(html)) {
                    string dbg = SaveDebugHtml(baseDomain, html);
                    AppLogger.Log($"[ASHDI] ⛔ {baseDomain} віддав сторінку захисту замість результатів пошуку ({html.Length} байт, title: '{GetPageTitle(html)}'){(dbg != null ? $". Збережено: {dbg}" : "")}");
                    return false;
                }

                AppLogger.Log($"[ASHDI] 🌐 Завантажено {html.Length} байт з {baseDomain} (title: '{GetPageTitle(html)}')");

                bool nothingFound = IsNothingFoundPage(html);

                // Результати пошуку DLE лежать у #dle-content: відкидаємо шапку й меню, щоб не ловити чужі посилання.
                string searchMainContent = html;
                int dleIdx = html.IndexOf("id=\"dle-content\"", StringComparison.OrdinalIgnoreCase);
                if (dleIdx < 0) dleIdx = html.IndexOf("id='dle-content'", StringComparison.OrdinalIgnoreCase);
                if (dleIdx > 0) searchMainContent = html.Substring(dleIdx);

                var allMatches = site.ParseSearchResults(searchMainContent, baseDomain, nothingFound);

                AppLogger.Log($"[ASHDI] 🔗 Знайдено посилань: {allMatches.Count}");

                if (allMatches.Count == 0) {
                    if (nothingFound) {
                        AppLogger.Log($"[ASHDI] 🔍 {baseDomain}: сайт відповів, що за запитом '{searchStr}' нічого не знайдено");
                    } else {
                        string dbg = SaveDebugHtml(baseDomain, html);
                        if (dbg != null) AppLogger.Log($"[ASHDI] 💾 Сторінку пошуку збережено для аналізу: {dbg}");
                    }
                }

                // Пошук за IMDb не фільтрує за назвою: обмежуємо кількість сторінок, щоб не обходити весь сайдбар.
                if (isImdbSearch && allMatches.Count > 6) allMatches = allMatches.Take(6).ToList();

                foreach (var m in allMatches) {
                    try {
                        string urlRaw = m.Link;
                        string url = urlRaw.StartsWith("http") ? urlRaw : urlRaw.StartsWith("//") ? "https:" + urlRaw : baseDomain + urlRaw;

                        if (isTv) {
                            if (url.Contains("/film/") || url.Contains("/films/") || url.Contains("/multfilm/")) {
                                if (!site.AllowFilmPagesForTv) continue;
                            }
                        } else {
                            if (url.Contains("/serie/") || url.Contains("/series/") || url.Contains("/serials/") || url.Contains("/serial/") || url.Contains("/serialy/") || url.Contains("/cartoon/series/")) continue;
                        }

                        if (!isImdbSearch && !TitleMatch.CardMatches(m, cleanTitle, origTitle, title)) continue;

                        AppLogger.Log($"[ASHDI] 📥 Перевірка сторінки: {url}");
                        string pageHtml = "";

                        // Сайт уже показував перевірку Cloudflare: HttpClient її не пройде, одразу йдемо браузером.
                        if (CfBrowser.IsKnownProtected(url)) pageHtml = "Cloudflare";
                        else using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                            try { pageHtml = await _client.GetStringAsync(url, cts.Token); }
                            catch { pageHtml = "Cloudflare"; }
                        }

                        if (IsProtectionPage(pageHtml)) {
                            pageHtml = await GetHtmlWithPlaywrightAsync(url);
                        }

                        var check = PageCheck.Build(pageHtml, pageHtml, cleanTitle, origTitle, title, tmdbId, imdbId, year, isImdbSearch);
                        if (!site.AcceptPage(check)) continue;

                        // Плеєри, які сайт ховає по-своєму (напр. data-b64 на svitkino).
                        bool localAshdiFound = false;
                        foreach (string playerUrl in site.ExtraPlayerUrls(pageHtml)) {
                            HarvesterDB.AddIframeUrl(tmdbId, "ASHDI", playerUrl, isTv);
                            if (await ExtractFromIframeAsync(playerUrl, tmdbId, title, year, isTv)) {
                                AppLogger.Log($"[ASHDI] ✅ Знайдено Base64-iframe від Ashdi на {baseDomain}");
                                localAshdiFound = true;
                            }
                        }
                        if (localAshdiFound) {
                            found = true;
                            break;
                        }

                        string safeHtml = Regex.Replace(pageHtml, @"<div[^>]*id=['""]trailer(?:_place|-place)['""][^>]*>.*?<\/div>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                        var iframeMatches = Regex.Matches(safeHtml, @"(?:<iframe|<video|<div)[^>]+(?:src|data-src|data-iframe)=['""]([^'""]*(?:ashdi)[^'""]*)['""]", RegexOptions.IgnoreCase);

                        if (iframeMatches.Count == 0) {
                            // uaserials.fun та ін.: посилання в JSON-LD "embedUrl"; uakino.eu: у <textarea class="uakino-embed__source">
                            var embedMatch = Regex.Match(pageHtml, @"""embedUrl""\s*:\s*""([^""]+ashdi\.vip[^""]+)""");
                            if (!embedMatch.Success) embedMatch = Regex.Match(pageHtml, @"<textarea[^>]*>\s*((?:https?:)?\/\/ashdi\.vip\/[^<\s]+)\s*<\/textarea>", RegexOptions.IgnoreCase);
                            if (embedMatch.Success) {
                                string iframeUrl = embedMatch.Groups[1].Value.Replace("\\/", "/");
                                if (iframeUrl.StartsWith("//")) iframeUrl = "https:" + iframeUrl;
                                HarvesterDB.AddIframeUrl(tmdbId, "ASHDI", iframeUrl, isTv);
                                if (await ExtractFromIframeAsync(iframeUrl, tmdbId, title, year, isTv)) {
                                    AppLogger.Log($"[ASHDI] ✅ Знайдено плеєр (embedUrl) на {baseDomain}");
                                    found = true;
                                    break;
                                }
                            }
                        }

                        foreach (Match im in iframeMatches) {
                            string src = im.Groups[1].Value;
                            if (src.StartsWith("//")) src = "https:" + src;
                            if (src.Contains("youtube") || src.Contains("trailer") || src.Contains("tr=1")) continue;

                            HarvesterDB.AddIframeUrl(tmdbId, "ASHDI", src, isTv);

                            if (await ExtractFromIframeAsync(src, tmdbId, title, year, isTv)) {
                                found = true;
                                AppLogger.Log($"[ASHDI] ✅ Знайдено плеєр на {baseDomain}");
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
