using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using Shared.PlaywrightCore;

namespace KMM.Harvester.Extractors {
    public class AshdiExtractor : IExtractor {
        private readonly HttpClient _client;

        public AshdiExtractor(HttpClient client) {
            _client = client;
        }

        private string ExtractJsVar(string html, string varName) {
            var m1 = Regex.Match(html, varName + @"\s*:\s*'((?:\\'|[^'])*)'");
            if (m1.Success) return m1.Groups[1].Value.Replace("\\'", "'");

            var m2 = Regex.Match(html, varName + @"\s*:\s*""((?:\\""|[^""])*)""");
            if (m2.Success) return m2.Groups[1].Value.Replace("\\\"", "\"").Replace("\\/", "/");

            var m3 = Regex.Match(html, varName + @"\s*:\s*(\[.*?\])\s*[,}]", RegexOptions.Singleline);
            if (m3.Success) return m3.Groups[1].Value;

            return "";
        }

        private string DecodeBase64Safe(string base64) {
            try {
                string b64 = base64.Trim().Replace("-", "+").Replace("_", "/");
                string padded = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
                return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            } catch { return ""; }
        }

        private string CleanUrl(string url) {
            if (string.IsNullOrEmpty(url)) return url;
            string clean = url.Trim('\0', '\n', '\r', ' ', '\t', '"', '\'');
            clean = clean.Replace("\\/", "/");
            if (clean.StartsWith("//")) clean = "https:" + clean;
            return clean;
        }

        // Сторінка-заглушка захисту (Cloudflare / DDoS-Guard), а не справжній вміст.
        // Перевіряємо лише специфічні ознаки челенджу: звичайні сторінки за Cloudflare
        // теж містять слова "Cloudflare"/"challenge-platform" (аналітика, jsd-скрипт),
        // і раніше через це справжня сторінка вважалась захистом.
        private static readonly string[] ProtectionMarkers = {
            "<title>Just a moment",
            "cf-browser-verification",
            "cf_chl_opt",
            "id=\"challenge-form\"",
            "Checking your browser",
            "Attention Required! | Cloudflare",
            "<title>DDoS-Guard",
            "ddos-guard/js-challenge"
        };

        private static bool IsProtectionPage(string html) {
            if (string.IsNullOrEmpty(html) || html == "Cloudflare") return true;
            foreach (var marker in ProtectionMarkers) {
                if (html.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static string GetPageTitle(string html) {
            var m = Regex.Match(html ?? "", @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : "";
        }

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

        // Посилання на сторінку фільму/серіалу DLE: /{розділ}/{id}-{slug}.html або /{id}-{slug}.html,
        // відносне чи абсолютне. Розділ довільний (filmy, serialy, anime, doramy, multfilm...).
        private static readonly Regex ContentLinkRegex = new Regex(
            @"href=[""']((?:https?:)?(?://[^""'/\s]+)?/(?:[\w-]+/)*\d+-[^""'/?#\s]+\.html)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] NonContentSections = { "/novyny/", "/news/", "/tag/", "/xfsearch/", "/user/", "/page/", "/statti/", "/blog/" };

        private static bool IsContentLink(string link, string baseDomain) {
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

        private async Task<string> GetHtmlWithPlaywrightAsync(string url) {
            string html = "";
            var dictHeaders = new Dictionary<string, string> {
                { "sec-ch-ua", "\"Microsoft Edge\";v=\"149\", \"Chromium\";v=\"149\", \"Not)A;Brand\";v=\"24\"" },
                { "sec-ch-ua-mobile", "?0" },
                { "sec-ch-ua-platform", "\"Windows\"" },
                { "upgrade-insecure-requests", "1" },
                { "accept-language", "uk,en;q=0.9,en-GB;q=0.8,en-US;q=0.7" },
                { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36 Edg/149.0.0.0" }
            };

            using (var browser = new PlaywrightBrowser((string)null)) {
                var page = await browser.NewPageAsync(null, dictHeaders, default, false, false, true);
                if (page != null) {
                    try {
                        await page.AddInitScriptAsync("Object.defineProperty(navigator, 'webdriver', {get: () => undefined});");

                        var uri = new Uri(url);
                        if (uri.Host.Contains("kinoukr") || uri.Host.Contains("svitkino")) {
                            await page.Context.AddCookiesAsync(new[] {
                                new Microsoft.Playwright.Cookie { Name = "onlyforkinoukr", Value = "1", Domain = uri.Host, Path = "/" }
                            });
                        }

                        await page.GotoAsync(url, new Microsoft.Playwright.PageGotoOptions { WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded, Timeout = 30000 });

                        for (int i = 0; i < 40; i++) {
                            await Task.Delay(500);
                            html = await page.ContentAsync();

                            if (!IsProtectionPage(html)) {
                                await Task.Delay(1000);
                                html = await page.ContentAsync();
                                break;
                            }

                            if (i % 5 == 0) {
                                try {
                                    var frames = page.Frames;
                                    foreach (var frame in frames) {
                                        if (frame.Url.Contains("cloudflare") || frame.Url.Contains("challenges")) {
                                            var checkbox = await frame.QuerySelectorAsync("input[type='checkbox'], .cb-c");
                                            if (checkbox != null) {
                                                await checkbox.HoverAsync();
                                                await Task.Delay(200);
                                                await checkbox.ClickAsync(new Microsoft.Playwright.ElementHandleClickOptions { Force = true });
                                            }
                                        }
                                    }

                                    var size = page.ViewportSize;
                                    if (size != null) {
                                        await page.Mouse.MoveAsync(size.Width / 2, size.Height / 2 + 10);
                                        await page.Mouse.ClickAsync(size.Width / 2, size.Height / 2 + 10);
                                    }
                                } catch {}
                            }
                        }
                        if (IsProtectionPage(html)) {
                            AppLogger.Log($"[ASHDI] ⛔ Захист не пройдено за 20 с: {url} (title: '{GetPageTitle(html)}')");
                        }
                    } catch (Exception ex) {
                        AppLogger.Log($"[ASHDI] ⚠️ Playwright: {ex.Message}");
                    }
                }
            }
            return html;
        }

        public async Task<bool> ExtractFromIframeAsync(string iframeUrl, long tmdbId, string title, int year, bool isTv)
        {
            try
            {
                _client.DefaultRequestHeaders.Remove("sec-fetch-dest");
                _client.DefaultRequestHeaders.Add("sec-fetch-dest", "iframe");
                _client.DefaultRequestHeaders.Remove("sec-fetch-site");
                _client.DefaultRequestHeaders.Add("sec-fetch-site", "cross-site");

                string iframeContent = "";

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6))) {
                    try {
                        var resFrame = await _client.GetAsync(iframeUrl, cts.Token);
                        if (resFrame.IsSuccessStatusCode) {
                            iframeContent = await resFrame.Content.ReadAsStringAsync();
                        }
                    } catch { iframeContent = "Cloudflare"; }
                }

                if (IsProtectionPage(iframeContent)) {
                    AppLogger.Log($"[ASHDI] 🛡️ Захист на Iframe. Запуск смарт-обходу...");
                    iframeContent = await GetHtmlWithPlaywrightAsync(iframeUrl);
                }

                string fileData = ExtractJsVar(iframeContent, "file");
                string subData = ExtractJsVar(iframeContent, "subtitle");

                if (!string.IsNullOrEmpty(fileData)) {
                    if (fileData.StartsWith("[") || fileData.StartsWith("{")) {
                        try {
                            JToken.Parse(fileData);
                            HarvesterDB.AddStream(tmdbId, title, year, fileData, "ASHDI", isTv);
                            return true;
                        } catch {
                            HarvesterDB.AddStream(tmdbId, title, year, iframeUrl, "ASHDI", isTv);
                            return true;
                        }
                    } else {
                        string combined = fileData;
                        if (!string.IsNullOrEmpty(subData)) {
                            combined += "|||" + subData;
                        }
                        HarvesterDB.AddStream(tmdbId, title, year, combined, "ASHDI", isTv);
                        return true;
                    }
                }
                else {
                    HarvesterDB.AddStream(tmdbId, title, year, iframeUrl, "ASHDI", isTv);
                    return true;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[ASHDI Помилка] {ex.Message}");
                return false;
            }
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle) {
            if (domain.Contains("enable_balancer")) return false;

            string baseDomain = domain.TrimEnd('/');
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

            if (isImdbSearch && !baseDomain.Contains("ukrflix") && !baseDomain.Contains("uatut") && !baseDomain.Contains("uaserials")) {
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
                string searchUrl = "";

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                    try {
                        if (baseDomain.Contains("svitkino")) {
                            searchUrl = $"{baseDomain}/search?go={searchStr.Replace(" ", "+")}";
                            var searchRes = await _client.GetAsync(searchUrl, cts.Token);
                            if (searchRes.IsSuccessStatusCode) html = await searchRes.Content.ReadAsStringAsync();
                            else html = "Cloudflare";
                        }
                        else if (baseDomain.Contains("uaserials")) {
                            if (isImdbSearch) {
                                searchUrl = $"{baseDomain}/index.php?do=search&subaction=search&search_start=0&full_search=0&result_from=1&story={Uri.EscapeDataString(searchStr)}";
                                var searchRes = await _client.GetAsync(searchUrl, cts.Token);
                                if (searchRes.IsSuccessStatusCode) html = await searchRes.Content.ReadAsStringAsync();
                                else html = "Cloudflare";
                            } else {
                                searchUrl = $"{baseDomain}/index.php?do=search";
                                var formParams = new List<KeyValuePair<string, string>> {
                                    new KeyValuePair<string, string>("do", "search"),
                                    new KeyValuePair<string, string>("subaction", "search"),
                                    new KeyValuePair<string, string>("story", searchStr),
                                    new KeyValuePair<string, string>("search_start", "0"),
                                    new KeyValuePair<string, string>("full_search", "0"),
                                    new KeyValuePair<string, string>("result_from", "1")
                                };
                                var res = await _client.PostAsync(searchUrl, new FormUrlEncodedContent(formParams), cts.Token);
                                if (res.IsSuccessStatusCode) html = await res.Content.ReadAsStringAsync();
                                else html = "Cloudflare";
                            }
                        }
                        else {
                            searchUrl = $"{baseDomain}/index.php?do=search";
                            var formParams = new List<KeyValuePair<string, string>> {
                                new KeyValuePair<string, string>("do", "search"),
                                new KeyValuePair<string, string>("subaction", "search"),
                                new KeyValuePair<string, string>("story", searchStr),
                                new KeyValuePair<string, string>("search_start", "0"),
                                new KeyValuePair<string, string>("full_search", "0"),
                                new KeyValuePair<string, string>("result_from", "1")
                            };
                            var res = await _client.PostAsync(searchUrl, new FormUrlEncodedContent(formParams), cts.Token);
                            if (res.IsSuccessStatusCode) html = await res.Content.ReadAsStringAsync();
                            else html = "Cloudflare";
                        }
                    } catch { html = "Cloudflare"; }
                }

                if (IsProtectionPage(html)) {
                    AppLogger.Log($"[ASHDI] 🛡️ Захист на {baseDomain}. Запуск Playwright...");
                    string pwUrl = baseDomain.Contains("svitkino")
                        ? $"{baseDomain}/search?go={searchStr.Replace(" ", "+")}"
                        : $"{baseDomain}/index.php?do=search&subaction=search&search_start=0&full_search=0&result_from=1&story={Uri.EscapeDataString(searchStr)}"; 
                    html = await GetHtmlWithPlaywrightAsync(pwUrl);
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

                var allMatches = new List<Tuple<string, string, string>>();
                var seenLinks = new HashSet<string>();

                if (baseDomain.Contains("svitkino")) {
                    var skMatches = Regex.Matches(searchMainContent, @"class=""(?:film-title|title|post-title)""[^>]*>\s*<a href=""([^""]+)"">\s*([^<]+?)\s*(?:<br>\s*<small[^>]*>\s*([^<]+?)\s*</small>)?\s*</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    if (skMatches.Count == 0) {
                        skMatches = Regex.Matches(searchMainContent, @"href=""(https?:\/\/[^""]+svitkino[^""]+\/(?:film|serial)\/\d+-[^""]+\.html)""[^>]*title=""([^""]+)""", RegexOptions.IgnoreCase);
                    }
                    foreach (Match sm in skMatches) {
                        string link = sm.Groups[1].Value;
                        if (seenLinks.Contains(link)) continue;
                        seenLinks.Add(link);

                        string rawTitle = sm.Groups[2].Value.Trim();
                        string rawOrig = sm.Groups.Count > 3 && sm.Groups[3].Success ? sm.Groups[3].Value.Trim() : "";
                        allMatches.Add(new Tuple<string, string, string>(link, rawTitle, rawOrig));
                    }
                }
                else {
                    var shortItems = Regex.Matches(searchMainContent, @"class=""(?:short-item|movie-item|th-item)[^>]*>(.*?)<\/div>\s*<\/div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    
                    if (shortItems.Count > 0) {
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

                            allMatches.Add(new Tuple<string, string, string>(link, rawTitle, rawOrig));
                        }
                    }

                    // Картки не розпізнано (змінилась верстка) — беремо всі посилання на сторінки фільмів.
                    if (allMatches.Count == 0 && !nothingFound) {
                        var anchorMatches = ContentLinkRegex.Matches(searchMainContent);
                        foreach (Match am in anchorMatches) {
                            string link = am.Groups[1].Value;
                            if (!IsContentLink(link, baseDomain) || seenLinks.Contains(link)) continue;
                            seenLinks.Add(link);

                            int startIdx = Math.Max(0, am.Index - 250);
                            int length = Math.Min(1500, searchMainContent.Length - startIdx);
                            string block = searchMainContent.Substring(startIdx, length);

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
                                int aEnd = searchMainContent.IndexOf("</a>", am.Index, StringComparison.OrdinalIgnoreCase);
                                int tagEnd = searchMainContent.IndexOf('>', am.Index);
                                if (aEnd > 0 && tagEnd > 0 && tagEnd < aEnd && aEnd - tagEnd < 3000) {
                                    string inner = Regex.Replace(searchMainContent.Substring(tagEnd + 1, aEnd - tagEnd - 1), "<.*?>", " ", RegexOptions.Singleline);
                                    inner = Regex.Replace(System.Net.WebUtility.HtmlDecode(inner), @"\s+", " ").Trim();
                                    if (!string.IsNullOrEmpty(inner)) rawTitle = inner;
                                }
                            }

                            if (string.IsNullOrEmpty(rawTitle)) {
                                var tMatch = Regex.Match(block, @"(?:title|alt)=""([^""]+)""");
                                if (tMatch.Success) rawTitle = tMatch.Groups[1].Value.Trim();
                            }

                            allMatches.Add(new Tuple<string, string, string>(link, rawTitle, rawOrig));
                        }
                    }
                }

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
                        string urlRaw = m.Item1;
                        string url = urlRaw.StartsWith("http") ? urlRaw : urlRaw.StartsWith("//") ? "https:" + urlRaw : baseDomain + urlRaw;

                        if (isTv) {
                            if (url.Contains("/film/") || url.Contains("/films/") || url.Contains("/multfilm/")) {
                                if (!baseDomain.Contains("ukrflix") && !baseDomain.Contains("uaserials")) continue;
                            }
                        } else {
                            if (url.Contains("/serie/") || url.Contains("/series/") || url.Contains("/serials/") || url.Contains("/serial/") || url.Contains("/serialy/") || url.Contains("/cartoon/series/")) continue;
                        }

                        string resTitle = Regex.Replace(m.Item2, "<.*?>", string.Empty).ToLower().Trim();
                        string resOrigTitle = Regex.Replace(m.Item3, "<.*?>", string.Empty).ToLower().Trim();

                        bool isMatch = false;

                        if (isImdbSearch) {
                            isMatch = true; 
                        } else {
                            string t1 = (cleanTitle ?? "").ToLower().Trim();
                            string t2 = (origTitle ?? "").ToLower().Trim();
                            string t3 = (title ?? "").ToLower().Trim();

                            if (!string.IsNullOrEmpty(t1) && (resTitle == t1 || resOrigTitle == t1)) isMatch = true;
                            else if (!string.IsNullOrEmpty(t2) && (resTitle == t2 || resOrigTitle == t2)) isMatch = true;
                            else if (!string.IsNullOrEmpty(t3) && (resTitle == t3 || resOrigTitle == t3)) isMatch = true;

                            if (!isMatch) {
                                string r1 = Regex.Replace(resTitle, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");
                                string r2 = Regex.Replace(resOrigTitle, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");
                                string f1 = Regex.Replace(t1, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");
                                string f2 = Regex.Replace(t2, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");

                                if ((!string.IsNullOrEmpty(f1) && (r1 == f1 || r2 == f1 || r1.Contains(f1) || r2.Contains(f1))) ||
                                    (!string.IsNullOrEmpty(f2) && (r1 == f2 || r2 == f2 || r1.Contains(f2) || r2.Contains(f2))))
                                {
                                    isMatch = true;
                                }
                            }
                        }

                        if (!isMatch) continue;

                        AppLogger.Log($"[ASHDI] 📥 Перевірка сторінки: {url}");
                        string pageHtml = "";

                        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                            try { pageHtml = await _client.GetStringAsync(url, cts.Token); }
                            catch { pageHtml = "Cloudflare"; }
                        }

                        if (IsProtectionPage(pageHtml)) {
                            pageHtml = await GetHtmlWithPlaywrightAsync(url);
                        }

                        string pageMainContent = pageHtml;

                        string decodedHtml = System.Net.WebUtility.HtmlDecode(pageMainContent);
                        string cleanHtml = Regex.Replace(decodedHtml, "<.*?>", " ").ToLower();
                        cleanHtml = Regex.Replace(cleanHtml, @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

                        string t1_m = string.IsNullOrEmpty(cleanTitle) ? "" : Regex.Replace(System.Net.WebUtility.HtmlDecode(cleanTitle).ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");
                        string t2_m = string.IsNullOrEmpty(origTitle) ? "" : Regex.Replace(System.Net.WebUtility.HtmlDecode(origTitle).ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");
                        string t3_m = string.IsNullOrEmpty(title) ? "" : Regex.Replace(System.Net.WebUtility.HtmlDecode(title).ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

                        bool isTitleMatch = (!string.IsNullOrEmpty(t1_m) && cleanHtml.Contains(t1_m)) ||
                                            (!string.IsNullOrEmpty(t2_m) && cleanHtml.Contains(t2_m)) ||
                                            (!string.IsNullOrEmpty(t3_m) && cleanHtml.Contains(t3_m));

                        bool isTmdbMatch = tmdbId > 0 && pageHtml.Contains(tmdbId.ToString());
                        bool isImdbMatch = !string.IsNullOrEmpty(imdbId) && pageHtml.Contains(imdbId);
                        bool isYearMatch = year > 0 && (pageHtml.Contains($">{year}<") || pageHtml.Contains($">{year - 1}<") || pageHtml.Contains($">{year + 1}<") || pageHtml.Contains($"year/{year}"));

                        if (baseDomain.Contains("eneyida")) {
                            if (!isTitleMatch) continue;
                            if (year > 0 && !isYearMatch) continue;
                        } else if (baseDomain.Contains("uaserials") || baseDomain.Contains("kinotron")) {
                            if (isImdbSearch && !isImdbMatch) continue;
                            if (!isImdbMatch && !isTitleMatch) continue;
                        } else {
                            if (!isTmdbMatch && !isImdbMatch && !isTitleMatch) continue;
                        }

                        string safeHtml = Regex.Replace(pageMainContent, @"<div[^>]*id=['""]trailer(?:_place|-place)['""][^>]*>.*?<\/div>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);

                        var iframeMatches = Regex.Matches(safeHtml, @"(?:<iframe|<video|<div)[^>]+(?:src|data-src|data-iframe)=['""]([^'""]*(?:ashdi)[^'""]*)['""]", RegexOptions.IgnoreCase);

                        if (iframeMatches.Count == 0 && baseDomain.Contains("ukrflix")) {
                            var embedMatch = Regex.Match(pageHtml, @"""embedUrl""\s*:\s*""([^""]+ashdi\.vip[^""]+)""");
                            if (embedMatch.Success) {
                                string iframeUrl = embedMatch.Groups[1].Value.Replace("\\/", "/");
                                HarvesterDB.AddIframeUrl(tmdbId, "ASHDI", iframeUrl, isTv);

                                if (await ExtractFromIframeAsync(iframeUrl, tmdbId, title, year, isTv)) {
                                    found = true;
                                    AppLogger.Log($"[ASHDI] ✅ Знайдено плеєр на {baseDomain}");
                                    break;
                                }
                            }
                        }

                        if (baseDomain.Contains("svitkino")) {
                            var b64Matches = Regex.Matches(pageHtml, @"data-b64=""([^""]+)""");
                            bool localAshdiFound = false;

                            foreach (Match b64m in b64Matches) {
                                string decodedUrl = DecodeBase64Safe(b64m.Groups[1].Value);
                                if (string.IsNullOrEmpty(decodedUrl)) continue;

                                if (decodedUrl.Contains("ashdi.vip")) {
                                    HarvesterDB.AddIframeUrl(tmdbId, "ASHDI", decodedUrl, isTv);
                                    if (await ExtractFromIframeAsync(decodedUrl, tmdbId, title, year, isTv)) {
                                        AppLogger.Log($"[ASHDI] ✅ Знайдено Base64-iframe від Ashdi на {baseDomain}");
                                        localAshdiFound = true;
                                    }
                                }
                            }
                            if (localAshdiFound) {
                                found = true;
                                break;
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
