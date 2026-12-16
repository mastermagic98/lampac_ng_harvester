using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using Shared.PlaywrightCore;

namespace KMM.Harvester.Extractors {
    public class HdvbuaExtractor : IExtractor {
        private readonly HttpClient _client;
        public HdvbuaExtractor(HttpClient client) { _client = client; }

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

                        await page.GotoAsync(url, new Microsoft.Playwright.PageGotoOptions { WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded, Timeout = 30000 });

                        for (int i = 0; i < 40; i++) {
                            await Task.Delay(500);
                            html = await page.ContentAsync();

                            if (!html.Contains("Just a moment") && !html.Contains("cf-browser-verification") && !html.Contains("DDoS-Guard") && !html.Contains("Cloudflare")) {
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
                    } catch {}
                }
            }
            return html;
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
            if (entry != null && entry.IframeUrls.TryGetValue("Hdvbua", out string directIframe)) {
                AppLogger.Log($"[Hdvbua] ⚡ Швидке оновлення за прямим посиланням: {directIframe}");
                if (await ProcessIframe(directIframe, baseDomain, tmdbId, title, year, isTv)) {
                    return true;
                }
                AppLogger.Log($"[Hdvbua] ⚠️ Пряме посилання застаріло. Перехід до класичного пошуку...");
            }

            if (baseDomain.Contains("eneyida") && isImdbSearch) return false;
            // uakino.com.ua знаходить за IMDb ID лише без префікса "tt" (аудит 16.12.2026)
            if (isImdbSearch && baseDomain.Contains("uakino.com.ua") && searchStr.StartsWith("tt")) searchStr = searchStr.Substring(2);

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
                        if (baseDomain.Contains("uaserials") && isImdbSearch) {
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
                    } catch { html = "Cloudflare"; }
                }

                if (string.IsNullOrEmpty(html) || html.Contains("Cloudflare") || html.Contains("Just a moment") || html.Contains("DDoS")) {
                    AppLogger.Log($"[Hdvbua] 🛡️ Захист на {baseDomain}. Запуск Playwright...");
                    string pwUrl = $"{baseDomain}/index.php?do=search&subaction=search&search_start=0&full_search=0&result_from=1&story={Uri.EscapeDataString(searchStr)}"; 
                    html = await GetHtmlWithPlaywrightAsync(pwUrl);
                }

                if (string.IsNullOrEmpty(html)) {
                    AppLogger.Log($"[Hdvbua] ⚠️ Порожня відповідь при пошуку на {baseDomain}");
                    return false;
                }

                AppLogger.Log($"[Hdvbua] 🌐 Завантажено {html.Length} байт з {baseDomain}");

                string searchMainContent = html;
                int searchAsideIdx = html.IndexOf("<aside");
                if (searchAsideIdx > 0 && !baseDomain.Contains("uaserials")) {
                    searchMainContent = html.Substring(0, searchAsideIdx);
                }

                var allMatches = new List<Tuple<string, string, string>>();
                var seenLinks = new HashSet<string>();

                var shortItems = Regex.Matches(searchMainContent, @"class=""(?:short-item|movie-item|th-item)[^>]*>(.*?)<\/div>\s*<\/div>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                
                if (shortItems.Count > 0) {
                    foreach (Match item in shortItems) {
                        string block = item.Groups[1].Value;
                        var linkMatch = Regex.Match(block, @"href=""(https?:\/\/[^""]+\/(?:(?:films|series|serials|film|multfilm|serie)\/)?\d+-[^""]+\.html|\/(?:(?:films|series|serials|film|multfilm|serie)\/)?\d+-[^""]+\.html)""");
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

                        allMatches.Add(new Tuple<string, string, string>(link, rawTitle, rawOrig));
                    }
                } else {
                    var anchorMatches = Regex.Matches(searchMainContent, @"href=""(https?:\/\/[^""]+\/(?:(?:films|series|serials|film|multfilm|serie)\/)?\d+-[^""]+\.html|\/(?:(?:films|series|serials|film|multfilm|serie)\/)?\d+-[^""]+\.html)""");
                    foreach (Match am in anchorMatches) {
                        string link = am.Groups[1].Value;
                        if (link.Contains("tag/") || link.Contains("xfsearch/") || seenLinks.Contains(link)) continue;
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
                            var tMatch = Regex.Match(block, @"title=""([^""]+)""");
                            if (tMatch.Success) rawTitle = tMatch.Groups[1].Value.Trim();
                        }

                        allMatches.Add(new Tuple<string, string, string>(link, rawTitle, rawOrig));
                    }
                }

                AppLogger.Log($"[Hdvbua] 🔗 Знайдено посилань: {allMatches.Count}");

                foreach (var m in allMatches) {
                    try {
                        string urlRaw = m.Item1;
                        string url = urlRaw.StartsWith("http") ? urlRaw : baseDomain + urlRaw;
                        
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

                        AppLogger.Log($"[Hdvbua] 📥 Перевірка сторінки: {url}");
                        string pageHtml = "";

                        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                            try { pageHtml = await _client.GetStringAsync(url, cts.Token); }
                            catch { pageHtml = "Cloudflare"; }
                        }

                        if (string.IsNullOrEmpty(pageHtml) || pageHtml.Contains("Cloudflare") || pageHtml.Contains("Just a moment") || pageHtml.Contains("DDoS")) {
                            pageHtml = await GetHtmlWithPlaywrightAsync(url);
                        }

                        string pageMainContent = pageHtml;
                        int asideIdx = pageHtml.IndexOf("<aside");
                        if (asideIdx > 0 && !baseDomain.Contains("uaserials")) {
                            pageMainContent = pageHtml.Substring(0, asideIdx);
                        }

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
                        } else if (baseDomain.Contains("uaserials")) {
                            if (isImdbSearch && !isImdbMatch) continue;
                            if (!isImdbMatch && !isTitleMatch) continue;
                        } else {
                            if (!isTmdbMatch && !isImdbMatch && !isTitleMatch) continue;
                        }

                        string safeHtml = Regex.Replace(pageMainContent, @"<div[^>]*id=['""]trailer_place['""][^>]*>.*?<\/div>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);

                        var iframeMatches = Regex.Matches(safeHtml, @"(?:<iframe|<video|<div)[^>]+(?:src|data-src|data-iframe)=['""]([^'""]*(?:hdvbua|uaserials)[^'""]*)['""]", RegexOptions.IgnoreCase);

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

        private async Task<bool> ProcessIframe(string src, string baseDomain, long tmdbId, string title, int year, bool isTv) {
            try {
                _client.DefaultRequestHeaders.Remove("Referer");
                _client.DefaultRequestHeaders.Add("Referer", baseDomain + "/");

                string iframeHtml = "";

                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6))) {
                    try {
                        var resFrame = await _client.GetAsync(src, cts.Token);
                        if (resFrame.IsSuccessStatusCode) {
                            iframeHtml = await resFrame.Content.ReadAsStringAsync();
                        }
                    } catch { iframeHtml = "Cloudflare"; }
                }

                if (string.IsNullOrEmpty(iframeHtml) || iframeHtml.Contains("Cloudflare") || iframeHtml.Contains("Just a moment") || iframeHtml.Contains("DDoS")) {
                    AppLogger.Log($"[Hdvbua] 🛡️ Захист на Iframe. Запуск Playwright...");
                    iframeHtml = await GetHtmlWithPlaywrightAsync(src);
                }

                string dec = "";

                int idx = iframeHtml.IndexOf("file:");
                if (idx > -1) {
                    int qIdx1 = iframeHtml.IndexOf('\'', idx);
                    int qIdx2 = iframeHtml.IndexOf('"', idx);
                    int startQuote = (qIdx1 != -1 && (qIdx2 == -1 || qIdx1 < qIdx2)) ? qIdx1 : qIdx2;

                    if (startQuote != -1) {
                        char quoteChar = iframeHtml[startQuote];
                        int endQuote = iframeHtml.IndexOf(quoteChar, startQuote + 1);
                        while (endQuote != -1 && iframeHtml[endQuote - 1] == '\\') {
                            endQuote = iframeHtml.IndexOf(quoteChar, endQuote + 1);
                        }
                        if (endQuote != -1) dec = iframeHtml.Substring(startQuote + 1, endQuote - startQuote - 1).Replace("\\'", "'").Replace("\\\"", "\"").Replace("\\/", "/");
                    }
                }

                if (string.IsNullOrEmpty(dec)) {
                    var arrMatch = Regex.Match(iframeHtml, @"file:\s*(\[.*?\])\s*[,}]", RegexOptions.Singleline);
                    if (arrMatch.Success) dec = arrMatch.Groups[1].Value;
                }

                if (!string.IsNullOrEmpty(dec)) {
                    if (!dec.StartsWith("[")) {
                        var subM = Regex.Match(iframeHtml, @"subtitle:\s*(['""])(.*?)\1", RegexOptions.Singleline);
                        if (subM.Success) dec += "|||" + subM.Groups[2].Value;
                    }

                    if (dec.StartsWith("[{") || dec.StartsWith("http")) {
                        HarvesterDB.AddStream(tmdbId, title, year, dec, "Hdvbua", isTv);
                        return true;
                    }
                }
                return false;
            } catch { return false; }
        }
    }
}
