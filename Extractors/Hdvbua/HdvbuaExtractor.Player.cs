using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors
{
    // Плеєр hdvbua: однаковий для всіх сайтів, тому окремо від пошуку.
    public partial class HdvbuaExtractor
    {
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

                if (NeedsBrowser(iframeHtml)) {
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
