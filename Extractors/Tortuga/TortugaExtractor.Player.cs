using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Common;
using KMM.Harvester.Extractors.Tortuga;

namespace KMM.Harvester.Extractors
{
    // Плеєр Tortuga: розбір iframe і звичайної сторінки фільму. Однаковий для всіх сайтів.
    public partial class TortugaExtractor
    {
        internal async Task<bool> ProcessIframeAsync(string iframeUrl, string baseDomain, long tmdbId, string title, int year, bool isTv) {
            try {
                _client.DefaultRequestHeaders.Remove("Referer");
                _client.DefaultRequestHeaders.Add("Referer", baseDomain + "/");

                string iframeContent = "";
                var resFrame = await _client.GetAsync(iframeUrl);
                if (resFrame.IsSuccessStatusCode) iframeContent = await resFrame.Content.ReadAsStringAsync();

                if (NeedsBrowser(iframeContent)) {
                    AppLogger.Log($"[Tortuga] 🛡️ Захист (Cloudflare) на Iframe. Запуск смарт-обходу...");
                    iframeContent = await GetHtmlWithPlaywrightAsync(iframeUrl);
                }

                string encryptedJson = "";
                var aesMatch = Regex.Match(iframeContent, @"data-tag1\s*=\s*(['""])(.*?)\1", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (aesMatch.Success) encryptedJson = HtmlDecode(aesMatch.Groups[2].Value);
                else {
                    var altMatch = Regex.Match(iframeContent, @"data-tag1[^\{]*(\{.*?\})", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    if (altMatch.Success) encryptedJson = HtmlDecode(altMatch.Groups[1].Value);
                }

                if (!string.IsNullOrEmpty(encryptedJson)) {
                    string decryptedStr = DecryptUaserials(encryptedJson);
                    if (!string.IsNullOrEmpty(decryptedStr)) {
                        if (decryptedStr.StartsWith("http") || decryptedStr.StartsWith("//")) return false;

                        if (decryptedStr.StartsWith("[") || decryptedStr.StartsWith("{")) {
                            HarvesterDB.AddStream(tmdbId, title, year, decryptedStr, "Tortuga", isTv);
                            return true;
                        }
                    }
                }

                var fileMatch = Regex.Match(iframeContent, @"file:\s*(['""])(.*?)\1", RegexOptions.Singleline);
                var subMatch = Regex.Match(iframeContent, @"subtitle:\s*(['""])(.*?)\1", RegexOptions.Singleline);

                if (fileMatch.Success) {
                    string fileData = fileMatch.Groups[2].Value;
                    string subData = subMatch.Success ? subMatch.Groups[2].Value : "";

                    string decFile = DecryptUaserials(fileData);
                    string decSub = DecryptUaserials(subData);

                    if (!string.IsNullOrEmpty(decFile)) {
                        if (!decFile.StartsWith("[") && !decFile.StartsWith("{") && (decFile.ToLower().Contains("/trailers/") || decFile.ToLower().Contains("трейлер"))) return false;

                        if (!decFile.StartsWith("[") && !decFile.StartsWith("{")) {
                            if (!string.IsNullOrEmpty(decSub)) decFile += "|||" + decSub;
                        }

                        HarvesterDB.AddStream(tmdbId, title, year, decFile, "Tortuga", isTv);
                        return true;
                    }
                }

                return false;
            } catch { return false; }
        }

        /// <summary>
        /// Шукає плеєр Tortuga на звичайній сторінці фільму: data-tag1 (зашифровано), iframe#ddd,
        /// iframe tortuga.tw, а також iframe ashdi.vip. Сайт може замінити це своїм способом (TortugaSite.ExtractPlayersAsync).
        /// </summary>
        internal async Task<bool> ExtractPlayersFromPageAsync(TortugaPage p)
        {
            string pageHtml = p.PageHtml;
            string pageMainContent = p.PageHtml;
            string baseDomain = p.BaseDomain;
            long tmdbId = p.TmdbId;
            string title = p.Title;
            int year = p.Year;
            bool isTv = p.IsTv;

            string encryptedJson = "";
            string directIframeUrl = "";
            bool tortugaLocalFound = false;

            var aesMatch = Regex.Match(pageHtml, @"data-tag1\s*=\s*(['""])(.*?)\1", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (aesMatch.Success) {
                encryptedJson = HtmlDecode(aesMatch.Groups[2].Value);
            } else {
                var altMatch = Regex.Match(pageHtml, @"data-tag1[^\{]*(\{.*?\})", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (altMatch.Success) encryptedJson = HtmlDecode(altMatch.Groups[1].Value);
                else {
                    var dddMatch = Regex.Match(pageHtml, @"<iframe[^>]+id=['""]ddd['""][^>]+src=['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
                    if (dddMatch.Success) directIframeUrl = dddMatch.Groups[1].Value;
                    else {
                        var tortugaFrame = Regex.Match(pageHtml, @"<iframe[^>]+src=['""](https?://[^/]*tortuga\.tw/[^'""]+)['""]", RegexOptions.IgnoreCase);
                        if (tortugaFrame.Success) directIframeUrl = tortugaFrame.Groups[1].Value;
                    }
                }
            }

            if (!string.IsNullOrEmpty(encryptedJson))
            {
                string decryptedStr = DecryptUaserials(encryptedJson);

                if (!string.IsNullOrEmpty(decryptedStr))
                {
                    if (decryptedStr.StartsWith("[") && decryptedStr.Contains("tabName")) {
                        try {
                            var tabs = JArray.Parse(decryptedStr);
                            string playerUrl = tabs.FirstOrDefault(x => x["tabName"]?.ToString().ToLower() == "плеєр")?["url"]?.ToString()
                                                ?? tabs[0]["url"]?.ToString();

                            if (!string.IsNullOrEmpty(playerUrl)) {
                                HarvesterDB.AddIframeUrl(tmdbId, "Tortuga", playerUrl, isTv);
                                if (await ProcessIframeAsync(TextUtil.CleanUrl(playerUrl), baseDomain, tmdbId, title, year, isTv)) {
                                    tortugaLocalFound = true;
                                }
                            }
                        } catch {}
                    } else {
                        HarvesterDB.AddStream(tmdbId, title, year, decryptedStr, "Tortuga", isTv);
                        tortugaLocalFound = true;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(directIframeUrl))
            {
                HarvesterDB.AddIframeUrl(tmdbId, "Tortuga", directIframeUrl, isTv);
                if (await ProcessIframeAsync(TextUtil.CleanUrl(directIframeUrl), baseDomain, tmdbId, title, year, isTv)) {
                    AppLogger.Log($"[Tortuga] ✅ Знайдено та розшифровано iframe на {baseDomain}");
                    tortugaLocalFound = true;
                }
            }

            string safeHtml = Regex.Replace(pageMainContent, @"<div[^>]*id=['""]trailer(?:_place|-place)['""][^>]*>.*?<\/div>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var allIframes = Regex.Matches(safeHtml, @"<iframe[^>]+src=['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
            foreach (Match ifm in allIframes) {
                string urlExt = TextUtil.CleanUrl(ifm.Groups[1].Value);
                if (urlExt.Contains("ashdi.vip")) {
                    HarvesterDB.AddIframeUrl(tmdbId, "Tortuga", urlExt, isTv);
                    if (await ProcessIframeAsync(urlExt, baseDomain, tmdbId, title, year, isTv)) {
                        AppLogger.Log($"[Tortuga] ✅ Знайдено iframe на {baseDomain}");
                        tortugaLocalFound = true;
                    }
                }
            }

            return tortugaLocalFound;
        }
    }
}
