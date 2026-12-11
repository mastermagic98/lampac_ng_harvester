using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors
{
    // Плеєр ashdi.vip: однаковий для всіх сайтів, тому окремо від пошуку.
    public partial class AshdiExtractor
    {
        private static string ExtractJsVar(string html, string varName)
        {
            var m1 = Regex.Match(html, varName + @"\s*:\s*'((?:\\'|[^'])*)'");
            if (m1.Success) return m1.Groups[1].Value.Replace("\\'", "'");

            var m2 = Regex.Match(html, varName + @"\s*:\s*""((?:\\""|[^""])*)""");
            if (m2.Success) return m2.Groups[1].Value.Replace("\\\"", "\"").Replace("\\/", "/");

            var m3 = Regex.Match(html, varName + @"\s*:\s*(\[.*?\])\s*[,}]", RegexOptions.Singleline);
            if (m3.Success) return m3.Groups[1].Value;

            return "";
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
    }
}
