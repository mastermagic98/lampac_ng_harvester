using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using System.Linq;
using KMM.Harvester.Core;
using Shared.PlaywrightCore;

namespace KMM.Harvester.Extractors
{
    public class UaflixExtractor : IExtractor
    {
        private readonly HttpClient _client;
        public UaflixExtractor(HttpClient client) { _client = client; }

        private async Task<string> GetHtmlWithPlaywrightAsync(string url) {
            string html = "";
            var dictHeaders = new Dictionary<string, string> {
                { "sec-ch-ua", "\"Microsoft Edge\";v=\"149\", \"Chromium\";v=\"149\"" },
                { "sec-ch-ua-platform", "\"Windows\"" },
                { "upgrade-insecure-requests", "1" },
                { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36" }
            };

            using (var browser = new PlaywrightBrowser((string)null)) {
                var page = await browser.NewPageAsync(null, dictHeaders, default, false, false, true);
                if (page != null) {
                    try {
                        await page.AddInitScriptAsync("Object.defineProperty(navigator, 'webdriver', {get: () => undefined});");
                        await page.GotoAsync(url, new Microsoft.Playwright.PageGotoOptions { WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded, Timeout = 30000 });

                        for (int i = 0; i < 30; i++) {
                            await Task.Delay(500);
                            html = await page.ContentAsync();
                            if (!html.Contains("Just a moment") && !html.Contains("cf-browser-verification") && !html.Contains("DDoS")) {
                                await Task.Delay(1000);
                                html = await page.ContentAsync();
                                break;
                            }
                        }
                    } catch {}
                }
            }
            return html;
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            string baseDomain = domain.TrimEnd('/');
            string searchStr = query;
            bool found = false;

            if (searchStr.StartsWith("tt")) {
                AppLogger.Log($"[UAflix] 🚫 Не підтримує пошук за IMDB. Пропускаємо.");
                return false;
            }

            try
            {
                string html = "";
                string searchUrl = $"{baseDomain}/index.php?do=search";
                
                using (var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                    try {
                        var formParams = new List<KeyValuePair<string, string>> {
                            new KeyValuePair<string, string>("do", "search"),
                            new KeyValuePair<string, string>("subaction", "search"),
                            new KeyValuePair<string, string>("story", searchStr),
                            new KeyValuePair<string, string>("search_start", "0"),
                            new KeyValuePair<string, string>("full_search", "0"),
                            new KeyValuePair<string, string>("result_from", "1")
                        };
                        var searchRes = await _client.PostAsync(searchUrl, new FormUrlEncodedContent(formParams), cts.Token);
                        if (searchRes.IsSuccessStatusCode) html = await searchRes.Content.ReadAsStringAsync();
                    } catch { html = "Cloudflare"; }
                }

                if (string.IsNullOrEmpty(html) || html.Contains("Cloudflare") || html.Contains("Just a moment") || html.Contains("DDoS")) {
                    AppLogger.Log($"[UAflix] 🛡️ Захист. Запуск Playwright...");
                    string pwUrl = $"{baseDomain}/index.php?do=search&subaction=search&search_start=0&full_search=0&result_from=1&story={Uri.EscapeDataString(searchStr)}";
                    html = await GetHtmlWithPlaywrightAsync(pwUrl);
                }

                if (string.IsNullOrEmpty(html)) return false;

                string searchMainContent = html;
                int searchAsideIdx = html.IndexOf("<aside");
                if (searchAsideIdx > 0) searchMainContent = html.Substring(0, searchAsideIdx);

                var links = Regex.Matches(searchMainContent, $@"href=""(https?://{new Uri(baseDomain).Host}/(?:[0-9]+-[^""]+\.html|serials/[^/]+/|films/[^/]+/|film/[^""]+\.html|serie/[^""]+\.html|cartoon/[^""]+\.html))""", RegexOptions.IgnoreCase)
                    .Cast<Match>().Select(m => m.Groups[1].Value).Distinct().Take(5);

                foreach (string url in links) {
                    try {
                        string pageHtml = "";
                        using (var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                            try { pageHtml = await _client.GetStringAsync(url, cts.Token); }
                            catch { pageHtml = "Cloudflare"; }
                        }

                        if (string.IsNullOrEmpty(pageHtml) || pageHtml.Contains("Cloudflare") || pageHtml.Contains("Just a moment")) {
                            pageHtml = await GetHtmlWithPlaywrightAsync(url);
                        }

                        string decodedHtml = System.Net.WebUtility.HtmlDecode(pageHtml).ToLower();
                        string cleanHtml = Regex.Replace(decodedHtml, "<.*?>", " ");
                        cleanHtml = Regex.Replace(cleanHtml, @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

                        string t1 = string.IsNullOrEmpty(cleanTitle) ? "" : Regex.Replace(System.Net.WebUtility.HtmlDecode(cleanTitle).ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");
                        string t2 = string.IsNullOrEmpty(origTitle) ? "" : Regex.Replace(System.Net.WebUtility.HtmlDecode(origTitle).ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");
                        string t3 = string.IsNullOrEmpty(title) ? "" : Regex.Replace(System.Net.WebUtility.HtmlDecode(title).ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

                        bool isTitleMatch = (!string.IsNullOrEmpty(t1) && cleanHtml.Contains(t1)) ||
                                            (!string.IsNullOrEmpty(t2) && cleanHtml.Contains(t2)) ||
                                            (!string.IsNullOrEmpty(t3) && cleanHtml.Contains(t3));

                        bool isYearMatch = year > 0 && (pageHtml.Contains($">{year}<") || pageHtml.Contains($">{year - 1}<") || pageHtml.Contains($">{year + 1}<") || pageHtml.Contains($"year/{year}"));

                        if (!isTitleMatch || (year > 0 && !isYearMatch)) continue;

                        if (!isTv) {
                            // Шукаємо будь-який плеєр (їхній vod, ashdi, tortuga)
                            var ifm = Regex.Match(pageHtml, @"<iframe[^>]+src=""(https?://[^""]+)""");
                            if (ifm.Success && !ifm.Groups[1].Value.Contains("youtube")) {
                                string iframeUrl = ifm.Groups[1].Value;
                                HarvesterDB.AddIframeUrl(tmdbId, "UAflix", iframeUrl, isTv);
                                
                                // Якщо це їхній внутрішній плеєр
                                if (iframeUrl.Contains("vod")) {
                                    string iHtml = await GetHtmlWithPlaywrightAsync(iframeUrl);
                                    var fM = Regex.Match(iHtml, @"file:\s*(['""])(.*?)\1", RegexOptions.Singleline);
                                    if (fM.Success) {
                                        HarvesterDB.AddStream(tmdbId, title, year, fM.Groups[2].Value, "UAflix", isTv);
                                        found = true;
                                        AppLogger.Log($"[UAflix] ✅ Фільм (Внутрішній плеєр) знайдено на {baseDomain}");
                                    }
                                } else {
                                    // Якщо це зовнішній iframe
                                    HarvesterDB.AddStream(tmdbId, title, year, iframeUrl, "UAflix", isTv);
                                    found = true;
                                    AppLogger.Log($"[UAflix] ✅ Фільм (Iframe плеєр) знайдено на {baseDomain}");
                                }
                            }
                        } else {
                            try {
                                string tmdbUrl = $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key=4ef0d7355d9ffb5151e987764708ce96";
                                var tmdbData = JObject.Parse(await _client.GetStringAsync(tmdbUrl));
                                var seasons = tmdbData["seasons"] as JArray;
                                if (seasons != null) {
                                    JArray result = new JArray();
                                    foreach(var sData in seasons) {
                                        int sNum = sData["season_number"]?.Value<int>() ?? 0; if (sNum == 0) continue;
                                        int epCount = sData["episode_count"]?.Value<int>() ?? 0;
                                        JArray eps = new JArray();
                                        for (int eNum = 1; eNum <= epCount; eNum++) {
                                            string epUrl = $"{url.TrimEnd('/')}/season-{sNum:D2}-episode-{eNum:D2}/";
                                            eps.Add(new JObject{ ["title"] = $"{eNum} серія", ["file"] = $"[UAFLIX_URL]{epUrl}" });
                                        }
                                        result.Add(new JObject{ ["title"] = $"{sNum} сезон", ["folder"] = new JArray{ new JObject{ ["title"] = "За замовчуванням", ["folder"] = eps } } });
                                    }
                                    if (result.Count > 0) {
                                        HarvesterDB.AddStream(tmdbId, title, year, result.ToString(Newtonsoft.Json.Formatting.None), "UAflix", true);
                                        found = true;
                                        AppLogger.Log($"[UAflix] ✅ Серіал знайдено на {baseDomain}");
                                    }
                                }
                            } catch (Exception ex) { AppLogger.Log($"[UAflix] TMDB Error: {ex.Message}"); }
                        }
                    } catch (Exception ex) { AppLogger.Log($"[ПОМИЛКА UAflix URL] {url}: {ex.Message}"); }
                }
            }
            catch (Exception ex) { AppLogger.Log($"[ПОМИЛКА UAflix] {ex.Message}"); }
            return found;
        }
    }
}
