using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using Shared.PlaywrightCore;

namespace KMM.Harvester.Extractors
{
    public class FrankoExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public FrankoExtractor(HttpClient client)
        {
            _client = client;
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
                        await page.GotoAsync(url, new Microsoft.Playwright.PageGotoOptions { WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded, Timeout = 30000 });

                        for (int i = 0; i < 30; i++) {
                            await Task.Delay(500);
                            html = await page.ContentAsync();

                            if (!html.Contains("Just a moment") && !html.Contains("cf-browser-verification") && !html.Contains("DDoS-Guard") && !html.Contains("Cloudflare")) {
                                await Task.Delay(1000);
                                html = await page.ContentAsync();
                                break;
                            }

                            if (i % 5 == 0) {
                                try {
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

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            if (string.IsNullOrEmpty(imdbId)) return false;

            try {
                string baseUrl = string.IsNullOrWhiteSpace(domain) ? "https://franko.uacdn.online" : domain.TrimEnd('/');
                string checkUrl = $"{baseUrl}/show/imdb/{imdbId}";
                string html = "";

                using (var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                    try {
                        using var req = new HttpRequestMessage(HttpMethod.Get, checkUrl);
                        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                        req.Headers.TryAddWithoutValidation("Referer", baseUrl + "/");

                        var res = await _client.SendAsync(req, cts.Token);
                        if (res.IsSuccessStatusCode) html = await res.Content.ReadAsStringAsync();
                    } catch { html = "Cloudflare"; }
                }

                if (string.IsNullOrEmpty(html) || html.Contains("Cloudflare") || html.Contains("Just a moment") || html.Contains("DDoS")) {
                    AppLogger.Log($"[Franko] 🛡️ Захист. Запуск Playwright для {imdbId}...");
                    html = await GetHtmlWithPlaywrightAsync(checkUrl);
                }

                if (string.IsNullOrEmpty(html) || html.Contains("404 Not Found") || html.Contains("Video not found")) {
                    return false;
                }

                if (!isTv) {
                    HarvesterDB.AddIframeUrl(tmdbId, "Franko", checkUrl, false);
                    HarvesterDB.AddStream(tmdbId, title, year, $"[FRANKO]{imdbId}", "Franko", false);
                    AppLogger.Log($"[Franko] ✅ Фільм знайдено (IMDb: {imdbId})");
                    return true;
                } else {
                    var voices = new JArray();
                    var voiceObj = new JObject { ["title"] = "Українська" };
                    var foldersArr = new JArray();

                    string tmdbUrl = $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key=4ef0d7355d9ffb5151e987764708ce96&language=uk-UA";
                    var tmdbRes = await _client.GetStringAsync(tmdbUrl);
                    var tmdbJson = JObject.Parse(tmdbRes);
                    var seasons = tmdbJson["seasons"] as JArray;

                    if (seasons != null) {
                        foreach(var s in seasons) {
                            int sNum = s["season_number"]?.Value<int>() ?? 0;
                            if (sNum == 0) continue; 

                            int epCount = s["episode_count"]?.Value<int>() ?? 0;
                            if (epCount == 0) continue;

                            var epArr = new JArray();
                            for (int e = 1; e <= epCount; e++) {
                                epArr.Add(new JObject {
                                    ["title"] = $"Серія {e}",
                                    ["file"] = $"[FRANKO]{imdbId}?s={sNum}&e={e}"
                                });
                            }

                            foldersArr.Add(new JObject {
                                ["title"] = $"{sNum} сезон",
                                ["folder"] = epArr
                            });
                        }
                    }

                    if (foldersArr.Count > 0) {
                        voiceObj["folder"] = foldersArr;
                        voices.Add(voiceObj);
                        HarvesterDB.AddIframeUrl(tmdbId, "Franko", checkUrl, true);
                        HarvesterDB.AddStream(tmdbId, title, year, voices.ToString(Newtonsoft.Json.Formatting.None), "Franko", true);
                        AppLogger.Log($"[Franko] ✅ Серіал знайдено (IMDb: {imdbId}, Сезонів: {foldersArr.Count})");
                        return true;
                    }
                }
            } catch (Exception ex) {
                AppLogger.Log($"[Franko] ❌ Помилка парсингу: {ex.Message}");
            }
            return false;
        }
    }
}
