using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using Microsoft.Playwright;
using Shared.PlaywrightCore;

namespace KMM.Harvester.Extractors.Common
{
    /// <summary>Відкриття сторінки в headless Playwright із NG, коли сайт показує перевірку браузера.</summary>
    public static class HeadlessBrowser
    {
        /// <summary>Заголовки Edge, які шлють Hdvbua і Tortuga.</summary>
        public static Dictionary<string, string> EdgeHeaders() => new Dictionary<string, string> {
            { "sec-ch-ua", "\"Microsoft Edge\";v=\"149\", \"Chromium\";v=\"149\", \"Not)A;Brand\";v=\"24\"" },
            { "sec-ch-ua-mobile", "?0" },
            { "sec-ch-ua-platform", "\"Windows\"" },
            { "upgrade-insecure-requests", "1" },
            { "accept-language", "uk,en;q=0.9,en-GB;q=0.8,en-US;q=0.7" },
            { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36 Edg/149.0.0.0" }
        };

        /// <summary>Проста перевірка "це сторінка захисту" (Hdvbua, Tortuga).</summary>
        public static bool LooksLikeChallenge(string html) =>
            html.Contains("Just a moment") || html.Contains("cf-browser-verification") || html.Contains("DDoS-Guard") || html.Contains("Cloudflare");

        /// <summary>
        /// Відкриває url, до 20 с чекає, поки зникне сторінка захисту, і повертає HTML.
        /// logTag: якщо задано, помилки й непройдений захист пишуться в лог з цим префіксом.
        /// </summary>
        public static async Task<string> GetHtmlAsync(string url, Dictionary<string, string> headers, Func<string, bool> isProtected, IEnumerable<Cookie> cookies = null, string logTag = null)
        {
            string html = "";
            // Один браузер на весь модуль і лише якщо є вільна пам'ять (див. MemoryGuard).
            using var slot = await MemoryGuard.TryEnterBrowserAsync(logTag ?? "[Browser]", TimeSpan.FromSeconds(60));
            if (slot == null) return html;
            using (var browser = new PlaywrightBrowser((string)null)) {
                var page = await browser.NewPageAsync(null, headers, default, false, false, true);
                if (page == null) return html;
                try {
                    await page.AddInitScriptAsync("Object.defineProperty(navigator, 'webdriver', {get: () => undefined});");

                    var cookieList = cookies == null ? null : new List<Cookie>(cookies);
                    if (cookieList != null && cookieList.Count > 0) await page.Context.AddCookiesAsync(cookieList);

                    await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });

                    for (int i = 0; i < 40; i++) {
                        await Task.Delay(500);
                        html = await page.ContentAsync();

                        if (!isProtected(html)) {
                            await Task.Delay(1000);
                            html = await page.ContentAsync();
                            break;
                        }

                        if (i % 5 == 0) {
                            try {
                                foreach (var frame in page.Frames) {
                                    if (frame.Url.Contains("cloudflare") || frame.Url.Contains("challenges")) {
                                        var checkbox = await frame.QuerySelectorAsync("input[type='checkbox'], .cb-c");
                                        if (checkbox != null) {
                                            await checkbox.HoverAsync();
                                            await Task.Delay(200);
                                            await checkbox.ClickAsync(new ElementHandleClickOptions { Force = true });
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
                    if (logTag != null && isProtected(html)) {
                        AppLogger.Log($"{logTag} ⛔ Захист не пройдено за 20 с: {url} (title: '{CfBrowser.GetPageTitle(html)}')");
                    }
                } catch (Exception ex) {
                    if (logTag != null) AppLogger.Log($"{logTag} ⚠️ Playwright: {ex.Message}");
                }
            }
            return html;
        }
    }
}
