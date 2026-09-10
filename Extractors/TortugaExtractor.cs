using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using Shared.PlaywrightCore;

namespace KMM.Harvester.Extractors
{
    public class TortugaExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public TortugaExtractor(HttpClient client)
        {
            _client = client;
        }

        private string HtmlDecode(string text) {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
        }

        private string CleanUrl(string url) {
            if (string.IsNullOrEmpty(url)) return url;
            string clean = url.Trim('\0', '\n', '\r', ' ', '\t', '"', '\'');
            clean = clean.Replace("\\/", "/");
            if (clean.StartsWith("//")) clean = "https:" + clean;
            return clean;
        }

        private string DecodeBase64Safe(string base64) {
            try {
                string b64 = base64.Trim().Replace("-", "+").Replace("_", "/");
                string padded = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
                return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            } catch { return ""; }
        }

        private string RestoreStandardBase64(string customB64) {
            if (string.IsNullOrEmpty(customB64)) return customB64;
            const string customAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/";
            const string stdAlphabet    = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            var sb = new StringBuilder(customB64.Length);
            foreach (char ch in customB64) {
                int idx = customAlphabet.IndexOf(ch);
                sb.Append(idx >= 0 ? stdAlphabet[idx] : ch);
            }
            return sb.ToString();
        }

        private string TorDecrypt(string encoded) {
            try {
                string cleaned = Regex.Replace(encoded, @"[^A-Za-z0-9\+/]", "");
                int pad = cleaned.Length % 4;
                if (pad > 0) cleaned += new string('=', 4 - pad);

                byte[] decoded = Convert.FromBase64String(cleaned);
                if (decoded.Length < 2) return "";

                int saltChar = decoded[0] & 0xFF;
                byte[] decryptedBytes = new byte[decoded.Length - 1];

                for (int i = 1; i < decoded.Length; i++) {
                    int key = (saltChar + 7 * (i - 1) + 13) % 256;
                    decryptedBytes[i - 1] = (byte)((decoded[i] & 0xFF) ^ key);
                }

                return Encoding.UTF8.GetString(decryptedBytes);
            } catch { return ""; }
        }

        private string ResolveGet2Fun(string encryptedFile) {
            try {
                if (string.IsNullOrEmpty(encryptedFile) || encryptedFile.StartsWith("http") || encryptedFile.StartsWith("[")) return "";
                string b1 = Convert.ToBase64String(Encoding.UTF8.GetBytes(encryptedFile));
                string xl = Convert.ToBase64String(Encoding.UTF8.GetBytes(b1));
                string apiUrl = "https://get2.fun/point/?method=video_link2&xl=" + xl;

                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                var res = client.Send(req);
                if (res.IsSuccessStatusCode) {
                    using var reader = new StreamReader(res.Content.ReadAsStream());
                    string responseText = reader.ReadToEnd().Trim();
                    string d1 = Encoding.UTF8.GetString(Convert.FromBase64String(responseText));
                    return Encoding.UTF8.GetString(Convert.FromBase64String(d1));
                }
            } catch {}
            return "";
        }

        private string DecryptUaserials(string encryptedText, string password = "297796CCB81D255125")
        {
            try {
                if (string.IsNullOrEmpty(encryptedText)) return encryptedText;

                if (encryptedText.TrimStart().StartsWith("{") && encryptedText.Contains("ciphertext") && encryptedText.Contains("salt")) {
                    var d = JObject.Parse(encryptedText);
                    string saltHex = d["salt"]?.ToString() ?? d["s"]?.ToString();
                    string ivHex = d["iv"]?.ToString();
                    string ctBase64 = d["ciphertext"]?.ToString();

                    if (!string.IsNullOrEmpty(saltHex) && !string.IsNullOrEmpty(ivHex) && !string.IsNullOrEmpty(ctBase64)) {
                        byte[] salt = Enumerable.Range(0, saltHex.Length / 2).Select(x => Convert.ToByte(saltHex.Substring(x * 2, 2), 16)).ToArray();
                        byte[] iv = Enumerable.Range(0, ivHex.Length / 2).Select(x => Convert.ToByte(ivHex.Substring(x * 2, 2), 16)).ToArray();
                        byte[] ct = Convert.FromBase64String(ctBase64);
                        byte[] passBytes = Encoding.UTF8.GetBytes(password);

                        byte[] key;
                        using (var rfc2898 = new Rfc2898DeriveBytes(passBytes, salt, 999, HashAlgorithmName.SHA512)) { key = rfc2898.GetBytes(32); }
                        using (var aes = Aes.Create()) {
                            aes.KeySize = 256; aes.BlockSize = 128; aes.Key = key; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                            using (var ms = new MemoryStream(ct))
                            using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                            using (var sr = new StreamReader(cs)) { return sr.ReadToEnd().Trim(); }
                        }
                    }
                }

                string stdBase64 = RestoreStandardBase64(encryptedText);
                byte[] cipherData = Convert.FromBase64String(stdBase64);
                if (cipherData.Length >= 16 && Encoding.UTF8.GetString(cipherData, 0, 8) == "Salted__") {
                    byte[] salt = new byte[8];
                    Array.Copy(cipherData, 8, salt, 0, 8);
                    byte[] passBytes = Encoding.UTF8.GetBytes(password);
                    byte[] key = new byte[32]; byte[] iv = new byte[16];

                    byte[] currentHash = new byte[0]; List<byte> keyIvBytes = new List<byte>();
                    using (var md5 = MD5.Create()) {
                        while (keyIvBytes.Count < 48) {
                            byte[] input = new byte[currentHash.Length + passBytes.Length + salt.Length];
                            Buffer.BlockCopy(currentHash, 0, input, 0, currentHash.Length);
                            Buffer.BlockCopy(passBytes, 0, input, currentHash.Length, passBytes.Length);
                            Buffer.BlockCopy(salt, 0, input, currentHash.Length + passBytes.Length, salt.Length);
                            currentHash = md5.ComputeHash(input); keyIvBytes.AddRange(currentHash);
                        }
                    }
                    keyIvBytes.CopyTo(0, key, 0, 32); keyIvBytes.CopyTo(32, iv, 0, 16);

                    using (var aes = Aes.Create()) {
                        aes.KeySize = 256; aes.BlockSize = 128; aes.Key = key; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                        using (var ms = new MemoryStream(cipherData, 16, cipherData.Length - 16))
                        using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                        using (var sr = new StreamReader(cs)) { return sr.ReadToEnd().Trim(); }
                    }
                }
            } catch { }

            string torResult = TorDecrypt(encryptedText);
            if (!string.IsNullOrEmpty(torResult) && (torResult.StartsWith("http") || torResult.StartsWith("["))) {
                return CleanUrl(torResult);
            }

            string g2 = ResolveGet2Fun(encryptedText);
            if (!string.IsNullOrEmpty(g2)) return CleanUrl(g2);

            return encryptedText;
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

        private async Task<bool> ProcessIframeAsync(string iframeUrl, string baseDomain, long tmdbId, string title, int year, bool isTv) {
            try {
                _client.DefaultRequestHeaders.Remove("Referer");
                _client.DefaultRequestHeaders.Add("Referer", baseDomain + "/");

                string iframeContent = "";
                var resFrame = await _client.GetAsync(iframeUrl);
                if (resFrame.IsSuccessStatusCode) iframeContent = await resFrame.Content.ReadAsStringAsync();

                if (string.IsNullOrEmpty(iframeContent) || iframeContent.Contains("Cloudflare") || iframeContent.Contains("Just a moment") || iframeContent.Contains("DDoS")) {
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

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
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

            if ((baseDomain.Contains("uaserials") || baseDomain.Contains("svitkino")) && isImdbSearch) return false;
            if (string.IsNullOrWhiteSpace(searchStr)) return false;

            bool found = false;

            try
            {
                _client.DefaultRequestHeaders.Remove("Origin");
                _client.DefaultRequestHeaders.Remove("Referer");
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

                if (string.IsNullOrEmpty(html) || html.Contains("Cloudflare") || html.Contains("Just a moment") || html.Contains("DDoS")) {
                    AppLogger.Log($"[Tortuga] 🛡️ Захист (Cloudflare) на {baseDomain}. Запуск смарт-обходу...");
                    string pwUrl = baseDomain.Contains("svitkino")
                        ? $"{baseDomain}/search?go={searchStr.Replace(" ", "+")}"
                        : $"{baseDomain}/index.php?do=search&subaction=search&search_start=0&full_search=0&story={Uri.EscapeDataString(searchStr)}"; 
                    html = await GetHtmlWithPlaywrightAsync(pwUrl);
                }

                if (string.IsNullOrEmpty(html)) return false;

                string searchMainContent = html;

                var allMatches = new List<Tuple<string, string, string>>();
                var seenLinks = new HashSet<string>();

                if (baseDomain.Contains("svitkino")) {
                    var skMatches = Regex.Matches(searchMainContent, @"class=""(?:film-title|title|post-title)""[^>]*>\s*<a href=""([^""]+)"">\s*([^<]+?)\s*(?:<br>\s*<small[^>]*>\s*([^<]+?)\s*</small>)?\s*</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    if (skMatches.Count == 0) {
                        skMatches = Regex.Matches(searchMainContent, @"href=""(https?:\/\/[^""]+svitkino[^""]+\/(?:film|serial)\/\d+-[^""]+\.html)""[^>]*title=""([^""]+)""", RegexOptions.IgnoreCase);
                    }
                    foreach (Match m in skMatches) {
                        string link = m.Groups[1].Value;
                        if (seenLinks.Contains(link)) continue;
                        seenLinks.Add(link);

                        string rawTitle = m.Groups[2].Value.Trim();
                        string rawOrig = m.Groups.Count > 3 && m.Groups[3].Success ? m.Groups[3].Value.Trim() : "";
                        allMatches.Add(new Tuple<string, string, string>(link, rawTitle, rawOrig));
                    }
                }
                else {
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
                }

                foreach (var m in allMatches)
                {
                    try {
                        string link = m.Item1;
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

                        if (isMatch)
                        {
                            string candidateUrl = link.StartsWith("http") ? link : baseDomain + (link.StartsWith("/") ? link : "/" + link);
                            string pageHtml = "";

                            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                                try { pageHtml = await _client.GetStringAsync(candidateUrl, cts.Token); }
                                catch { pageHtml = "Cloudflare"; }
                            }

                            if (string.IsNullOrEmpty(pageHtml) || pageHtml.Contains("Cloudflare") || pageHtml.Contains("Just a moment") || pageHtml.Contains("DDoS")) {
                                pageHtml = await GetHtmlWithPlaywrightAsync(candidateUrl);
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

                            if (baseDomain.Contains("svitkino")) {
                                var b64Matches = Regex.Matches(pageHtml, @"data-b64=""([^""]+)""");
                                bool tortugaLocalFound = false;

                                foreach (Match b64m in b64Matches) {
                                    string decodedUrl = DecodeBase64Safe(b64m.Groups[1].Value);
                                    if (string.IsNullOrEmpty(decodedUrl)) continue;

                                    if (decodedUrl.Contains("tortuga.tw")) {
                                        HarvesterDB.AddIframeUrl(tmdbId, "Tortuga", decodedUrl, isTv);
                                        if (await ProcessIframeAsync(CleanUrl(decodedUrl), baseDomain, tmdbId, title, year, isTv)) {
                                            AppLogger.Log($"[Tortuga] ✅ Знайдено та розшифровано Base64-iframe на {baseDomain}");
                                            tortugaLocalFound = true;
                                        }
                                    }
                                }
                                if (tortugaLocalFound) {
                                    found = true;
                                    break;
                                }
                            }
                            else {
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
                                                    if (await ProcessIframeAsync(CleanUrl(playerUrl), baseDomain, tmdbId, title, year, isTv)) {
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
                                    if (await ProcessIframeAsync(CleanUrl(directIframeUrl), baseDomain, tmdbId, title, year, isTv)) {
                                        AppLogger.Log($"[Tortuga] ✅ Знайдено та розшифровано iframe на {baseDomain}");
                                        tortugaLocalFound = true;
                                    }
                                }

                                string safeHtml = Regex.Replace(pageMainContent, @"<div[^>]*id=['""]trailer(?:_place|-place)['""][^>]*>.*?<\/div>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                                var allIframes = Regex.Matches(safeHtml, @"<iframe[^>]+src=['""]([^'""]+)['""]", RegexOptions.IgnoreCase);
                                foreach (Match ifm in allIframes) {
                                    string urlExt = CleanUrl(ifm.Groups[1].Value);
                                    if (urlExt.Contains("ashdi.vip")) {
                                        HarvesterDB.AddIframeUrl(tmdbId, "Tortuga", urlExt, isTv);
                                        if (await ProcessIframeAsync(urlExt, baseDomain, tmdbId, title, year, isTv)) {
                                            AppLogger.Log($"[Tortuga] ✅ Знайдено iframe на {baseDomain}");
                                            tortugaLocalFound = true;
                                        }
                                    }
                                }

                                if (tortugaLocalFound) {
                                    found = true;
                                    break;
                                }
                            }
                        }
                    } catch { continue; }
                }
                return found;
            }
            catch (Exception ex) { AppLogger.Log($"[DIAG Tortuga ФАТАЛЬНА ПОМИЛКА] {ex.Message}"); return false; }
        }
    }
}
