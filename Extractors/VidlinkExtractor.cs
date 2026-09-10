using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using Shared.PlaywrightCore;

namespace KMM.Harvester.Extractors
{
    public class VidlinkExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public VidlinkExtractor(HttpClient client)
        {
            _client = client;
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            try {
                string targetId = !string.IsNullOrEmpty(imdbId) ? imdbId : tmdbId.ToString();
                string url = isTv ? $"{domain.TrimEnd('/')}/tv/{targetId}/1/1" : $"{domain.TrimEnd('/')}/movie/{targetId}";

                bool isStreamCaught = false;

                using (var browser = new PlaywrightBrowser((string)null))
                {
                    var headers = new Dictionary<string, string> {
                        { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/125.0.0.0 Safari/537.36" },
                        { "Accept-Language", "uk-UA,uk;q=0.9,en-US;q=0.8,en;q=0.7" },
                        { "Referer", "https://www.google.com/" }
                    };

                    var page = await browser.NewPageAsync(null, headers, default((string, string, string)));
                    if (page != null) {
                        
                        await page.AddInitScriptAsync("Object.defineProperty(navigator, 'webdriver', {get: () => undefined})");

                        page.Request += (_, req) => {
                            string rUrl = req.Url.ToLower();
                            if ((rUrl.Contains(".m3u8") || rUrl.Contains(".mp4")) && !rUrl.Contains("empty")) {
                                isStreamCaught = true;
                            }
                        };

                        await page.RouteAsync("**/*", async route => {
                            if (route.Request.ResourceType == "image") await route.AbortAsync();
                            else await route.ContinueAsync();
                        });

                        // ⚡ РІШЕННЯ: Чекаємо лише DOMContentLoaded. Ігноруємо помилки тайм-ауту ⚡
                        try {
                            await page.GotoAsync(url, new Microsoft.Playwright.PageGotoOptions {
                                WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded,
                                Timeout = 15000
                            });
                        } catch { } // Якщо зависло на 15 секунд — не страшно, радар міг вже спіймати потік!
                        
                        for (int i = 0; i < 18; i++) {
                            await Task.Delay(500);
                            if (isStreamCaught) break;

                            if (i == 5) { 
                                try {
                                    var size = page.ViewportSize;
                                    if (size != null) await page.Mouse.ClickAsync(size.Width / 2, size.Height / 2);
                                } catch {}
                            }
                        }

                        if (!isStreamCaught) {
                            try {
                                string content = await page.ContentAsync();
                                if (!content.Contains("We couldn't find", StringComparison.OrdinalIgnoreCase) && 
                                    content.Contains("jwplayer", StringComparison.OrdinalIgnoreCase)) {
                                    isStreamCaught = true; 
                                }
                            } catch {}
                        }
                    }
                }

                if (!isStreamCaught) {
                    AppLogger.Log($"[VidLink] 🚫 Контент {targetId} не віддав потік. Пропуск.");
                    return false;
                }

                HarvesterDB.AddIframeUrl(tmdbId, "VidLink", url, isTv);
                HarvesterDB.AddStream(tmdbId, title, year, $"[VIDLINK]{(isTv ? "tv" : "movie")}/{targetId}", "VidLink", isTv);
                return true;
            } catch (Exception ex) {
                AppLogger.Log($"[VidLink] ⚠️ Помилка: {ex.Message}");
                return false;
            }
        }
    }
}
