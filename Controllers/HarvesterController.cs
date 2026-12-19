using System;
using System.IO;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Shared;
using Shared.Attributes;
using Shared.Models;
using Shared.Models.Base;
using Shared.Models.Templates;
using Shared.Models.Online.Settings;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using System.Linq;
using KMM.Harvester.Core;
using Shared.PlaywrightCore;
using System.Security.Cryptography;
using System.Collections.Concurrent;

namespace KMM.Harvester.Controllers
{
    public class HarvesterController : BaseOnlineController
    {
        public HarvesterController() : base(ModInit.TortugaSettings) { }

        private class ParseEp { public string Name; public string FileUrl; public string SubUrl; public string UaserialsUrl; }
        private class ParseSn { public string Name; public List<ParseEp> Eps = new List<ParseEp>(); }
        private class ParseVc { public string Name; public List<ParseSn> Sns = new List<ParseSn>(); }

        private static readonly ConcurrentDictionary<string, string> _uakinoState = new ConcurrentDictionary<string, string>();
        private static readonly HttpClient _proxyClient = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(25) };

        private bool HasAllowedBalancers(MediaItem entry, Dictionary<string, bool> uakinoCfg) => GetAvailableBalancers(entry, uakinoCfg).Count > 0;

        // Балансери, які віртуальне джерело kmm_uakino може віддати для цього запису (стабільний порядок).
        private static List<string> GetAvailableBalancers(MediaItem entry, Dictionary<string, bool> uakinoCfg) {
            var list = new List<string>();
            if (entry == null) return list;
            foreach (var bal in entry.Balancers) {
                if (HarvesterDB.IsVirtualProvider(bal.Key) || string.IsNullOrWhiteSpace(bal.Value)) continue;
                string v = bal.Value.Trim(); if (v == "NOT_FOUND" || v == "[]" || v == "{}") continue;
                var bCfgKey = HarvesterConfig.Sites.Keys.FirstOrDefault(k => k.Equals(bal.Key, StringComparison.OrdinalIgnoreCase));
                if (bCfgKey != null && HarvesterConfig.Sites[bCfgKey].TryGetValue("enable_balancer", out bool en) && !en) continue;
                var allowKey = uakinoCfg.Keys.FirstOrDefault(k => k.Equals("allow_" + bal.Key, StringComparison.OrdinalIgnoreCase));
                if (allowKey != null && !uakinoCfg[allowKey]) continue;
                list.Add(bal.Key);
            }
            return list.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static Dictionary<string, bool> UakinoConfig() => HarvesterConfig.Sites.ContainsKey("UAkinoTV") ? HarvesterConfig.Sites["UAkinoTV"] : new Dictionary<string, bool>();

        // Переводить kmm_uakino для цієї картки на наступний знайдений балансер; повертає його назву.
        private static string AdvanceUakino(long id, bool isTv, List<string> available) {
            if (available.Count == 0) return null;
            string cycleKey = $"{id}_{isTv}";
            int cur = _uakinoState.TryGetValue(cycleKey, out string last) ? available.FindIndex(x => x.Equals(last, StringComparison.OrdinalIgnoreCase)) : -1;
            string next = available[(cur + 1) % available.Count];
            _uakinoState[cycleKey] = next;
            return next;
        }

        private string HtmlEncode(string text) { return string.IsNullOrEmpty(text) ? text : text.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("'", "&#39;").Replace("<", "&lt;").Replace(">", "&gt;"); }
        private string JsonAttributeEncode(string text) { return string.IsNullOrEmpty(text) ? text : text.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("'", "&#39;"); }
        private string CleanUrl(string url) { if (string.IsNullOrEmpty(url)) return url; string clean = url.Trim('\0', '\n', '\r', ' ', '\t', '"', '\'').Replace("\\/", "/"); if (clean.StartsWith("//")) clean = "https:" + clean; return clean; }

        private string TorDecrypt(string encoded) {
            try {
                string cleaned = Regex.Replace(encoded, "[^A-Za-z0-9\\+/]", "");
                int pad = cleaned.Length % 4; if (pad > 0) cleaned += new string('=', 4 - pad);
                byte[] decoded = Convert.FromBase64String(cleaned);
                if (decoded.Length < 2) return "";
                int saltChar = decoded[0] & 0xFF; byte[] decryptedBytes = new byte[decoded.Length - 1];
                for (int i = 1; i < decoded.Length; i++) decryptedBytes[i - 1] = (byte)((decoded[i] & 0xFF) ^ ((saltChar + 7 * (i - 1) + 13) % 256));
                return Encoding.UTF8.GetString(decryptedBytes);
            } catch { return ""; }
        }

        private string ResolveGet2Fun(string encryptedFile) {
            try {
                if (string.IsNullOrEmpty(encryptedFile) || encryptedFile.StartsWith("http") || encryptedFile.StartsWith("[")) return "";
                string xl = Convert.ToBase64String(Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(encryptedFile))));
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://get2.fun/point/?method=video_link2&xl=" + xl);
                req.Headers.Add("User-Agent", "Mozilla/5.0");
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var res = client.Send(req);
                if (res.IsSuccessStatusCode) {
                    using var reader = new StreamReader(res.Content.ReadAsStream());
                    return Encoding.UTF8.GetString(Convert.FromBase64String(Encoding.UTF8.GetString(Convert.FromBase64String(reader.ReadToEnd().Trim()))));
                }
            } catch {} return "";
        }

        private string DecryptUaserials(string encryptedText, string password = "297796CCB81D255125") {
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
                        using (var rfc2898 = new Rfc2898DeriveBytes(Encoding.UTF8.GetBytes(password), salt, 999, HashAlgorithmName.SHA512))
                        using (var aes = Aes.Create()) {
                            aes.KeySize = 256; aes.BlockSize = 128; aes.Key = rfc2898.GetBytes(32); aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                            using (var ms = new MemoryStream(ct)) using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                            using (var sr = new StreamReader(cs)) return sr.ReadToEnd().Trim();
                        }
                    }
                }
                string stdBase64 = string.IsNullOrEmpty(encryptedText) ? encryptedText : new string(encryptedText.Select(c => "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/".IndexOf(c) >= 0 ? "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"["abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/".IndexOf(c)] : c).ToArray());
                byte[] cipherData = Convert.FromBase64String(stdBase64);
                if (cipherData.Length >= 16 && Encoding.UTF8.GetString(cipherData, 0, 8) == "Salted__") {
                    byte[] salt = new byte[8]; Array.Copy(cipherData, 8, salt, 0, 8);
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
                        using (var ms = new MemoryStream(cipherData, 16, cipherData.Length - 16)) using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                        using (var sr = new StreamReader(cs)) return sr.ReadToEnd().Trim();
                    }
                }
            } catch { }
            string torResult = TorDecrypt(encryptedText);
            if (!string.IsNullOrEmpty(torResult) && (torResult.StartsWith("http") || torResult.StartsWith("["))) return CleanUrl(torResult);
            string g2 = ResolveGet2Fun(encryptedText);
            if (!string.IsNullOrEmpty(g2)) return CleanUrl(g2);
            return encryptedText;
        }

        private bool IsValidJson(string str) {
            if (string.IsNullOrWhiteSpace(str)) return false; str = str.Trim();
            if ((str.StartsWith("[") && str.EndsWith("]")) || (str.StartsWith("{") && str.EndsWith("}"))) {
                try { JToken.Parse(str); return true; } catch { return false; }
            }
            return false;
        }

        private string GetReferer(string curProvider) {
            var custom = CustomBalancers.Find(curProvider);
            if (custom != null) return custom.GetReferer();
            if (curProvider.Contains("ASHDI", StringComparison.OrdinalIgnoreCase) || curProvider.Equals("AnimeON", StringComparison.OrdinalIgnoreCase) || curProvider.Equals("Mikai", StringComparison.OrdinalIgnoreCase)) return "https://ashdi.vip/";
            if (curProvider.Equals("BamBoo", StringComparison.OrdinalIgnoreCase)) return "https://bambooua.com/";
            if (curProvider.Equals("UFDub", StringComparison.OrdinalIgnoreCase)) return KMM.Harvester.Extractors.Anime.UFDubExtractor.PlayerReferer;
            if (curProvider.Contains("UAflix", StringComparison.OrdinalIgnoreCase)) return "https://zetvideo.net/";
            if (curProvider.Contains("Hdvbua", StringComparison.OrdinalIgnoreCase)) return "https://hdvbua.pro/";
            if (curProvider.Contains("VidLink", StringComparison.OrdinalIgnoreCase)) return "https://vidlink.pro/";
            if (curProvider.Contains("1plus1", StringComparison.OrdinalIgnoreCase)) return "https://1plus1.video/";
            if (curProvider.Contains("Teleportal", StringComparison.OrdinalIgnoreCase)) return "https://teleportal.ua/";
            if (curProvider.Contains("Uaserials", StringComparison.OrdinalIgnoreCase)) return "https://uaserials.com/";
            if (curProvider.Contains("Liveam", StringComparison.OrdinalIgnoreCase)) return "https://liveam.tv/";
            if (curProvider.Contains("Franko", StringComparison.OrdinalIgnoreCase)) return "https://franko.uacdn.online/";
            if (curProvider.Contains("MoviesTape", StringComparison.OrdinalIgnoreCase)) return "https://moviestape.lat/";
            if (curProvider.Contains("DTube", StringComparison.OrdinalIgnoreCase)) return "https://d.tube/";
            return "https://tortuga.tw/";
        }

        private string GetDynamicReferer(string url, string defaultReferer) {
            if (string.IsNullOrEmpty(url)) return defaultReferer;
            if (url.Contains("ashdi.vip", StringComparison.OrdinalIgnoreCase)) return "https://ashdi.vip/";
            if (url.Contains("bambooua.com", StringComparison.OrdinalIgnoreCase)) return "https://bambooua.com/";
            if (url.Contains("ufdub.com", StringComparison.OrdinalIgnoreCase)) return KMM.Harvester.Extractors.Anime.UFDubExtractor.PlayerReferer;
            if (url.Contains("kinovezha.tv", StringComparison.OrdinalIgnoreCase)) return "https://kinovezha.tv/";
            if (url.Contains("svitkino.online", StringComparison.OrdinalIgnoreCase)) return "https://svitkino.online/";
            if (url.Contains("tortuga.tw", StringComparison.OrdinalIgnoreCase)) return "https://tortuga.tw/";
            if (url.Contains("zetvideo.net", StringComparison.OrdinalIgnoreCase)) return "https://zetvideo.net/";
            if (url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)) return "https://www.youtube.com/";
            if (url.Contains("uacdn.online", StringComparison.OrdinalIgnoreCase) || url.Contains("franko", StringComparison.OrdinalIgnoreCase)) return "https://franko.uacdn.online/";
            return defaultReferer;
        }

        // Підпис якості — лише текст: плагін Online екранує поле якості, тож HTML показувався б як сирий код.
        private static string BuildQualityLabel(string providerName, string quality) => $"{providerName} · {quality}";

        private string GetCleanVoiceName(string voiceName) {
            if (string.IsNullOrWhiteSpace(voiceName) || voiceName == "За замовчуванням" || voiceName.ToLower() == "неизвестно" || voiceName.ToLower() == "невідомо") return " ";
            return voiceName;
        }

        private SubtitleTpl GetSubtitlesTpl(string subtitleStr, string referer) {
            if (string.IsNullOrEmpty(subtitleStr)) return null;
            var tpl = new SubtitleTpl();
            foreach(Match m in Regex.Matches(subtitleStr, "\\[([^\\]]+)\\]([^,\\[]+)")) {
                string subUrl = m.Groups[2].Value.Trim();
                if (subUrl.StartsWith("//")) subUrl = "https:" + subUrl;
                tpl.Append(m.Groups[1].Value, SafeHostStreamProxy(subUrl, referer));
            }
            return tpl;
        }

        private List<(string url, string voice, string sub)> ParseTortugaFileString(string fileString, string defaultVoice, string defaultSub) {
            var result = new List<(string url, string voice, string sub)>();
            if (string.IsNullOrEmpty(fileString)) return result;
            if (fileString.StartsWith("[YOUTUBE]") || fileString.StartsWith("[VIDLINK]") || fileString.StartsWith("[FRANKO]") || fileString.StartsWith("[TELEPORTAL_HASH]") || fileString.StartsWith("[1PLUS1_EMBED]") || fileString.StartsWith("[UAFLIX_URL]") || fileString.StartsWith("[UAFIX_LINK]") || IsVodMarker(fileString)) {
                result.Add((fileString, defaultVoice, defaultSub)); return result;
            }
            if (fileString.Contains("http") || fileString.Contains("//")) {
                var matches = Regex.Matches(fileString, "(?:\\{([^}]+)\\})?((?:https?:)?//[^,;()]+)(?:\\(subtitle:([^)]*)\\))?", RegexOptions.IgnoreCase);
                if (matches.Count > 0) {
                    foreach(Match m in matches) result.Add((m.Groups[2].Value.Trim(), m.Groups[1].Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value) ? m.Groups[1].Value.Trim() : defaultVoice, m.Groups[3].Success && !string.IsNullOrWhiteSpace(m.Groups[3].Value) ? m.Groups[3].Value.Trim() : defaultSub));
                    return result;
                }
            }
            result.Add((fileString.Trim(), defaultVoice, defaultSub)); return result;
        }

        private string SafeHostStreamProxy(string url, string referer, List<HeadersModel> extraHeaders) {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (extraHeaders != null) { foreach (var h in extraHeaders) { dict[h.name] = h.val; } }
            return SafeHostStreamProxy(url, referer, dict);
        }

        private string SafeHostStreamProxy(string url, string referer, Dictionary<string, string> extraHeaders = null) {
            if (string.IsNullOrEmpty(url)) return url;
            if (url.StartsWith("//")) url = "https:" + url;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { "Referer", referer }, { "Origin", referer.TrimEnd('/') }, { "User-Agent", "Mozilla/5.0" } };
            if (extraHeaders != null) foreach (var h in extraHeaders) headers[h.Key] = h.Value;
            string ext = url.Contains(".mp4") ? "mp4" : (url.Contains(".vtt") ? "vtt" : (url.Contains(".srt") ? "srt" : "m3u8"));
            try {
                var proxyLinkType = Type.GetType("Shared.Models.Proxy.ProxyLink, Shared") ?? Type.GetType("Shared.Services.ProxyLink, Shared") ?? Type.GetType("Shared.Engine.Online.ProxyLink, Shared");
                if (proxyLinkType != null) {
                    var encryptMethod = proxyLinkType.GetMethod("Encrypt", new[] { typeof(string), typeof(string), typeof(Dictionary<string, string>) });
                    if (encryptMethod != null) {
                        string enc = (string)encryptMethod.Invoke(null, new object[] { url, HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? "", headers });
                        string resUrl = Request.Scheme + "://" + Request.Host.Value + "/proxy/" + enc;
                        if (!resUrl.Contains("#.")) resUrl += "#." + ext;
                        return resUrl;
                    }
                }
                foreach(var m in typeof(BaseOnlineController).GetMethods().Where(m => m.Name == "HostStreamProxy")) {
                    var p = m.GetParameters();
                    if (p.Length == 2 && p[1].ParameterType == typeof(Dictionary<string, string>)) { string resUrl = (string)m.Invoke(this, new object[] { url, headers }); if (!resUrl.Contains("#.")) resUrl += "#." + ext; return resUrl; }
                    if (p.Length == 3 && p[2].ParameterType == typeof(Dictionary<string, string>)) { string resUrl = (string)m.Invoke(this, new object[] { url, null, headers }); if (!resUrl.Contains("#.")) resUrl += "#." + ext; return resUrl; }
                }
            } catch { }
            string fallbackUrl = HostStreamProxy(url);
            if (!fallbackUrl.Contains("#.") && fallbackUrl.Contains("/proxy/")) fallbackUrl += "#." + ext;
            return fallbackUrl;
        }

        private (string finalStreamUrl, StreamQualityTpl sq, string actionType, string actualReferer) ProcessVideoUrl(string fileUrl, string providerName, string defaultReferer, string title) {
            var sq = new StreamQualityTpl(); string finalStreamUrl = ""; string actionType = "play"; string mainReferer = defaultReferer;
            string host = Request.Scheme + "://" + Request.Host.Value;
            fileUrl = Regex.Replace(fileUrl, "^\\{[^}]+\\}", "").Trim();
            if (fileUrl.StartsWith("//")) fileUrl = "https:" + fileUrl;
            if (!fileUrl.Contains("http") && !fileUrl.StartsWith("[")) return ("", sq, "play", mainReferer);
            if (fileUrl.StartsWith("[YOUTUBE]")) { string ytUrl = fileUrl.Replace("[YOUTUBE]", ""); sq.Append(ytUrl, BuildQualityLabel(providerName, "Auto")); return (ytUrl, sq, "play", "https://www.youtube.com/"); }
            if (fileUrl.StartsWith("[FRANKO]")) { string callLink = host + "/harvester/franko/video?info=" + Uri.EscapeDataString(fileUrl.Replace("[FRANKO]", "")) + "&title=" + Uri.EscapeDataString(title) + "&play=true#.m3u8"; sq.Append(callLink, BuildQualityLabel(providerName, "1080p")); return (callLink, sq, "play", "https://franko.uacdn.online/"); }
            if (fileUrl.StartsWith("[TELEPORTAL_HASH]")) { string callLink = host + "/harvester/teleportal/play/" + fileUrl.Replace("[TELEPORTAL_HASH]", "") + "/playlist.m3u8"; sq.Append(callLink, BuildQualityLabel(providerName, "Auto")); return (callLink, sq, "play", "https://teleportal.ua/"); }
            if (fileUrl.StartsWith("[1PLUS1_EMBED]")) { string callLink = host + "/harvester/1plus1/play/" + fileUrl.Replace("[1PLUS1_EMBED]", "") + "/playlist.m3u8"; sq.Append(callLink, BuildQualityLabel(providerName, "Auto")); return (callLink, sq, "play", "https://1plus1.video/"); }
            if (fileUrl.StartsWith("[UAFLIX_URL]") || fileUrl.StartsWith("[UAFIX_LINK]")) { string callLink = host + "/harvester/zetvideo/video?url=" + Uri.EscapeDataString(fileUrl.Replace("[UAFLIX_URL]", "").Replace("[UAFIX_LINK]", "")) + "&play=true#.m3u8"; sq.Append(callLink, BuildQualityLabel(providerName, "Auto")); return (callLink, sq, "play", "https://zetvideo.net/"); }
            if (IsVodMarker(fileUrl)) { string callLink = host + "/harvester/vod/video?u=" + Uri.EscapeDataString(fileUrl) + "&play=true#.m3u8"; sq.Append(callLink, BuildQualityLabel(providerName, "1080p")); return (callLink, sq, "play", "https://ashdi.vip/"); }
            if (fileUrl.Contains("zetvideo") && !fileUrl.Contains(".m3u8") && !fileUrl.Contains(".mp4")) { string callLink = host + "/harvester/zetvideo/video?url=" + Uri.EscapeDataString(fileUrl) + "&play=true#.m3u8"; sq.Append(callLink, BuildQualityLabel(providerName, "Auto")); return (callLink, sq, "play", "https://zetvideo.net/"); }
            if (fileUrl.StartsWith("[")) {
                foreach (Match m in Regex.Matches(fileUrl, "\\[([^\\]]+)\\]([^,]+)")) {
                    string qUrl = m.Groups[2].Value.Trim(); if (qUrl.StartsWith("//")) qUrl = "https:" + qUrl;
                    string actualRef = GetDynamicReferer(qUrl, defaultReferer); string proxied = SafeHostStreamProxy(qUrl, actualRef);
                    sq.Append(proxied, BuildQualityLabel(providerName, m.Groups[1].Value));
                    if (string.IsNullOrEmpty(finalStreamUrl)) { finalStreamUrl = proxied; mainReferer = actualRef; }
                }
            } else {
                mainReferer = GetDynamicReferer(fileUrl, defaultReferer); finalStreamUrl = SafeHostStreamProxy(fileUrl, mainReferer);
                string rawQuality = providerName.Equals("MoviesTape", StringComparison.OrdinalIgnoreCase) ? "SD" : (fileUrl.Contains("2160") || fileUrl.ToLower().Contains("4k") ? "2160p" : (fileUrl.Contains("720") ? "720p" : "1080p"));
                sq.Append(finalStreamUrl, BuildQualityLabel(providerName, rawQuality));
            }
            return (finalStreamUrl, sq, actionType, mainReferer);
        }

        [HttpGet]
        [Route("lite/kmm_uakino/count")]
        public async Task<ActionResult> GetUakinoCount(long id, string title, string original_title, int year, int serial, string imdb_id)
        {
            bool isTv = serial > 0;
            var entry = HarvesterDB.GetEntry(id, isTv);
            var uakinoCfg = UakinoConfig();

            if (!HasAllowedBalancers(entry, uakinoCfg)) {
                var searchTask = KMM.Harvester.SearchEngine.BruteForcer.SearchAsync(title ?? original_title, original_title, year, id, isTv, imdb_id, null, null);
                if (await Task.WhenAny(searchTask, Task.Delay(2500)) == searchTask) { }
                entry = HarvesterDB.GetEntry(id, isTv);
            }
            var available = GetAvailableBalancers(entry, uakinoCfg);
            string current = _uakinoState.TryGetValue($"{id}_{isTv}", out string cur) && available.Any(x => x.Equals(cur, StringComparison.OrdinalIgnoreCase)) ? cur : available.FirstOrDefault();
            int c = available.Count;
            return Json(new { count = c, current, index = current == null ? 0 : available.FindIndex(x => x.Equals(current, StringComparison.OrdinalIgnoreCase)) + 1 });
        }

        // Кнопка «Оновити» клієнтського плагіна: спершу цей запит, потім перезапуск онлайн-компонента.
        [HttpGet]
        [Route("lite/kmm_uakino/next")]
        public ActionResult NextUakino(long id, int serial)
        {
            bool isTv = serial > 0;
            HarvesterConfig.Load();
            var available = GetAvailableBalancers(HarvesterDB.GetEntry(id, isTv), UakinoConfig());
            string next = AdvanceUakino(id, isTv, available);
            return Json(new { count = available.Count, current = next, index = next == null ? 0 : available.IndexOf(next) + 1 });
        }

        [HttpGet]
        [Route("lite/kmm_{source}")]
        public async Task<ActionResult> Index(string source, long id, string imdb_id, long kinopoisk_id, string title, string original_title, string original_language, int year, int serial, string account_email, string t, int s = -1, int e = -1, bool play = false, bool rjson = false, string href = null, bool checksearch = false)
        {
            string host = Request.Scheme + "://" + Request.Host.Value;
            if (checksearch) { if (serial > 0) return Content("{\"type\":\"season\"}", "application/json; charset=utf-8"); return Content("data-json=", "text/plain; charset=utf-8"); }
            try {
                string searchTitle = title ?? original_title; bool isTv = serial > 0; HarvesterConfig.Load();
                string curProvider = "Tortuga"; bool isUakinoAggregator = false;

                if (source.Equals("uakino", StringComparison.OrdinalIgnoreCase) || source.Equals("uakinotv", StringComparison.OrdinalIgnoreCase)) { curProvider = "UAkinoTV"; isUakinoAggregator = true; }
                else if (source.Contains("animeon", StringComparison.OrdinalIgnoreCase)) curProvider = "AnimeON";
                else if (source.Contains("mikai", StringComparison.OrdinalIgnoreCase)) curProvider = "Mikai";
                else if (source.Contains("bamboo", StringComparison.OrdinalIgnoreCase)) curProvider = "BamBoo";
                else if (source.Contains("ufdub", StringComparison.OrdinalIgnoreCase)) curProvider = "UFDub";
                else if (source.Contains("ashdi", StringComparison.OrdinalIgnoreCase)) curProvider = "ASHDI";
                else if (source.Contains("uaflix", StringComparison.OrdinalIgnoreCase)) curProvider = "UAflix";
                else if (source.Contains("hdvbua", StringComparison.OrdinalIgnoreCase)) curProvider = "Hdvbua";
                else if (source.Contains("vidlink", StringComparison.OrdinalIgnoreCase)) curProvider = "VidLink";
                else if (source.Contains("uaserials", StringComparison.OrdinalIgnoreCase)) curProvider = "Uaserials";
                else if (source.Contains("liveam", StringComparison.OrdinalIgnoreCase)) curProvider = "Liveam";
                else if (source.Contains("franko", StringComparison.OrdinalIgnoreCase)) curProvider = "Franko";
                else if (source.Contains("moviestape", StringComparison.OrdinalIgnoreCase)) curProvider = "MoviesTape";
                else if (source.Contains("dtube", StringComparison.OrdinalIgnoreCase)) curProvider = "DTube";
                else if (source.Contains("1plus1", StringComparison.OrdinalIgnoreCase)) curProvider = "1plus1";
                else if (source.Contains("teleportal", StringComparison.OrdinalIgnoreCase)) curProvider = "Teleportal";
                var customBalancer = CustomBalancers.FindBySource(source);
                if (customBalancer != null) curProvider = customBalancer.Name;

                if (HarvesterConfig.Sites.TryGetValue(curProvider, out var siteConfig) && siteConfig.TryGetValue("enable_balancer", out bool isEnabled) && !isEnabled) return Content("", "text/html; charset=utf-8");

                if (isUakinoAggregator) {
                    var entryAg = HarvesterDB.GetEntry(id, isTv);
                    var uakinoCfg = UakinoConfig();

                    if (!HasAllowedBalancers(entryAg, uakinoCfg)) {
                        await KMM.Harvester.SearchEngine.BruteForcer.SearchAsync(searchTitle, original_title, year, id, isTv, imdb_id, null, null);
                        entryAg = HarvesterDB.GetEntry(id, isTv);
                    }

                    var availableBalancers = GetAvailableBalancers(entryAg, uakinoCfg);
                    if (availableBalancers.Count == 0) return Content("", "text/html; charset=utf-8");

                    string cycleKey = $"{id}_{isTv}";
                    string prov = Request.Query["prov"].ToString();
                    bool isRootRequest = s == -1 && e == -1 && string.IsNullOrEmpty(t) && string.IsNullOrEmpty(href);
                    // Запасний шлях для кнопки «Оновити»: кореневий запит з update=true (або kmm_next=1) без prov — наступне джерело.
                    if (isRootRequest && string.IsNullOrEmpty(prov) && (Request.Query["update"] == "true" || Request.Query["kmm_next"] == "1"))
                        AdvanceUakino(id, isTv, availableBalancers);

                    int startIdx = 0;
                    string wanted = !string.IsNullOrEmpty(prov) ? prov : (_uakinoState.TryGetValue(cycleKey, out string lastProv) ? lastProv : null);
                    if (!string.IsNullOrEmpty(wanted)) { int wi = availableBalancers.FindIndex(x => x.Equals(wanted, StringComparison.OrdinalIgnoreCase)); if (wi >= 0) startIdx = wi; }

                    // Сезони/серії/озвучки несуть prov у посиланні: віддаємо саме той балансер, без перебору.
                    // Кореневий запит: якщо обраний балансер нічого не віддав, пробуємо наступні.
                    bool pinned = !isRootRequest && !string.IsNullOrEmpty(prov);
                    int attempts = pinned ? 1 : availableBalancers.Count;
                    for (int k = 0; k < attempts; k++) {
                        int ci = (startIdx + k) % availableBalancers.Count;
                        string candidate = availableBalancers[ci];
                        string provQuery = "&prov=" + Uri.EscapeDataString(candidate);
                        var res = await RenderBalancer(candidate, source, id, isTv, serial, searchTitle, original_title, year, imdb_id, s, e, t, rjson, host, provQuery);
                        if (!(res is ContentResult cr) || string.IsNullOrWhiteSpace(cr.Content)) continue;
                        if (!rjson && !cr.Content.Contains("videos__item")) continue;
                        if (!pinned) _uakinoState[cycleKey] = candidate;
                        // Окремого рядка «Джерело N/M» більше немає: перемикання — кнопкою «Оновити» плагіна.
                        return res;
                    }
                    return Content("", "text/html; charset=utf-8");
                }

                return await RenderBalancer(curProvider, source, id, isTv, serial, searchTitle, original_title, year, imdb_id, s, e, t, rjson, host, "");
            } catch (Exception) { return Content("", "text/html; charset=utf-8"); }
        }

        private async Task<ActionResult> RenderBalancer(string curProvider, string source, long id, bool isTv, int serial, string searchTitle, string original_title, int year, string imdb_id, int s, int e, string t, bool rjson, string host, string provQuery)
        {
            try {
                var entry = HarvesterDB.GetEntry(id, isTv);
                bool needsSearch = false; string targetSearchBalancer = curProvider; string forcedCategory = KMM.Harvester.SearchEngine.BruteForcer.GetBalancerCategory(curProvider);

                if (entry == null) { needsSearch = true; targetSearchBalancer = null; forcedCategory = null; } 
                else if (!entry.Balancers.ContainsKey(curProvider)) needsSearch = true;
                else if (entry.Balancers[curProvider] == "NOT_FOUND") { if ((DateTime.Now - entry.UpdatedAt).TotalDays >= 7) { needsSearch = true; targetSearchBalancer = null; forcedCategory = null; } }

                if (needsSearch) {
                    await KMM.Harvester.SearchEngine.BruteForcer.SearchAsync(searchTitle, original_title, year, id, isTv, imdb_id, forcedCategory, targetSearchBalancer);
                    entry = HarvesterDB.GetEntry(id, isTv);
                }

                if (entry == null || !entry.Balancers.ContainsKey(curProvider) || string.IsNullOrWhiteSpace(entry.Balancers[curProvider]) || entry.Balancers[curProvider].Trim() == "NOT_FOUND") return Content("", "text/html; charset=utf-8");

                string rawData = entry.Balancers[curProvider];
                if (rawData.StartsWith("[") && rawData.Contains("tabName")) {
                    try {
                        var tabs = JArray.Parse(rawData); string pUrl = tabs.FirstOrDefault(x => x["tabName"]?.ToString().ToLower() == "плеєр")?["url"]?.ToString() ?? tabs[0]["url"]?.ToString();
                        if (!string.IsNullOrEmpty(pUrl)) {
                            using var req = new HttpRequestMessage(HttpMethod.Get, pUrl); req.Headers.Add("User-Agent", "Mozilla/5.0"); req.Headers.Add("Referer", "https://tortuga.tw/");
                            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) }; var res = await client.SendAsync(req);
                            string fContent = await res.Content.ReadAsStringAsync(); var fileMatch = Regex.Match(fContent, "file:\\s*(['\"])(.*?)\\1");
                            if (fileMatch.Success) {
                                string dec = ResolveGet2Fun(fileMatch.Groups[2].Value); if (string.IsNullOrEmpty(dec)) dec = DecryptUaserials(fileMatch.Groups[2].Value);
                                if (!string.IsNullOrEmpty(dec)) { rawData = dec; HarvesterDB.AddStream(id, searchTitle, year, dec, curProvider, isTv); }
                            }
                        }
                    } catch {}
                }

                bool isSerialArray = false;
                if (IsValidJson(rawData)) { isSerialArray = true; if (!isTv && !Regex.IsMatch(rawData, "сезон|season|серія|episode|folder|playlist", RegexOptions.IgnoreCase)) isSerialArray = false; }

                if (isSerialArray) {
                    JToken parsed = JToken.Parse(rawData); JArray rawParsed = parsed is JObject ? new JArray(parsed) : (JArray)parsed;
                    if ((curProvider.Equals("Tortuga", StringComparison.OrdinalIgnoreCase) || curProvider.Equals("Uaserials", StringComparison.OrdinalIgnoreCase)) && rawParsed.Count > 0 && rawParsed[0]["seasons"] == null && rawParsed[0]["url"] != null) {
                        string iframeUrl = rawParsed[0]["url"]?.ToString(); if (iframeUrl.StartsWith("//")) iframeUrl = "https:" + iframeUrl;
                        var fetched = await FetchUaserialsIframeAsync(iframeUrl);
                        if (!string.IsNullOrEmpty(fetched.m3u8)) { rawData = fetched.m3u8; isSerialArray = false; } else return Content("", "text/html; charset=utf-8");
                    }
                }

                if (isSerialArray) return await ProcessNativeSerial(rawData, id, searchTitle, s, e, t, curProvider, source, entry, rjson, host, provQuery);

                StringBuilder htmlResponseBuilder = new StringBuilder(); htmlResponseBuilder.Append("<div class=\"videos__line\">");
                string baseReferer = GetReferer(curProvider);
                JToken movieSegs = isTv ? null : await SkipSegments.ForMovieAsync(id, imdb_id ?? entry?.ImdbId, TimeSpan.FromSeconds(2.5));
                string itemClass = isTv ? "videos__season" : "videos__movie";


                if (IsValidJson(rawData)) {
                    JArray rawParsed = JToken.Parse(rawData) is JObject obj ? new JArray(obj) : (JArray)JToken.Parse(rawData);
                    foreach (var item in rawParsed) {
                        string vName = item["title"]?.ToString() ?? "За замовчуванням"; string vFile = item["file"]?.ToString(); string vSub = item["subtitle"]?.ToString();
                        if (string.IsNullOrEmpty(vFile) && item["folder"] is JArray fArr && fArr.Count > 0) { vFile = fArr[0]["file"]?.ToString(); vSub = fArr[0]["subtitle"]?.ToString(); }
                        if (curProvider.Equals("Tortuga", StringComparison.OrdinalIgnoreCase) || curProvider.Equals("Uaserials", StringComparison.OrdinalIgnoreCase)) {
                            if (!string.IsNullOrEmpty(vFile) && !vFile.Contains("http") && !vFile.StartsWith("[")) vFile = DecryptUaserials(vFile);
                            if (!string.IsNullOrEmpty(vSub) && !vSub.Contains("http") && !vSub.StartsWith("[")) vSub = DecryptUaserials(vSub);
                        }
                        if (!string.IsNullOrEmpty(vFile)) {
                            foreach (var track in ParseTortugaFileString(vFile, vName, vSub)) {
                                string cleanUrl = track.url.Replace("\\/", "/"); if (string.IsNullOrEmpty(cleanUrl)) continue; if (cleanUrl.StartsWith("//")) cleanUrl = "https:" + cleanUrl;
                                var mediaInfo = ProcessVideoUrl(cleanUrl, curProvider, baseReferer, searchTitle);
                                if (string.IsNullOrEmpty(mediaInfo.finalStreamUrl)) continue;
                                var pObjReg = JObject.Parse(VideoTpl.ToJson(mediaInfo.actionType, mediaInfo.finalStreamUrl, searchTitle, subtitles: GetSubtitlesTpl(track.sub?.Replace("\\/", "/"), baseReferer), streamquality: mediaInfo.sq, hls_manifest_timeout: 20000));
                                pObjReg["title"] = track.voice; pObjReg["file"] = mediaInfo.finalStreamUrl;
                                if (movieSegs != null) pObjReg["segments"] = movieSegs.DeepClone();
                                htmlResponseBuilder.Append($"<div class=\"videos__item {itemClass} selector\" data-json='{JsonAttributeEncode(pObjReg.ToString(Newtonsoft.Json.Formatting.None))}'><div class=\"videos__item-title\">{HtmlEncode(track.voice)}</div></div>");
                            }
                        }
                    }
                } else {
                    string finalUrl = rawData.Replace("\\/", "/"), subtitleStr = "";
                    if (finalUrl.Contains("|||")) { var parts = finalUrl.Split(new[] { "|||" }, StringSplitOptions.None); finalUrl = parts[0]; subtitleStr = parts[1].Replace("\\/", "/"); }
                    finalUrl = Regex.Replace(finalUrl, "^\\{[^}]+\\}", "").Trim();
                    if (curProvider.Equals("Tortuga", StringComparison.OrdinalIgnoreCase) || curProvider.Equals("Uaserials", StringComparison.OrdinalIgnoreCase)) {
                        if (!string.IsNullOrEmpty(finalUrl) && !finalUrl.Contains("http") && !finalUrl.StartsWith("[")) finalUrl = DecryptUaserials(finalUrl);
                        if (!string.IsNullOrEmpty(subtitleStr) && !subtitleStr.Contains("http") && !subtitleStr.StartsWith("[")) subtitleStr = DecryptUaserials(subtitleStr);
                    }
                    if (!string.IsNullOrEmpty(finalUrl)) {
                        if (finalUrl.StartsWith("//")) finalUrl = "https:" + finalUrl;
                        foreach (var track in ParseTortugaFileString(finalUrl, searchTitle, subtitleStr)) {
                            string trackUrl = track.url; if (trackUrl.StartsWith("//")) trackUrl = "https:" + trackUrl;
                            var mediaInfo = ProcessVideoUrl(trackUrl, curProvider, baseReferer, searchTitle);
                            if (string.IsNullOrEmpty(mediaInfo.finalStreamUrl)) continue;
                            var singlePlayObj = JObject.Parse(VideoTpl.ToJson(mediaInfo.actionType, mediaInfo.finalStreamUrl, searchTitle, subtitles: GetSubtitlesTpl(track.sub, baseReferer), streamquality: mediaInfo.sq, hls_manifest_timeout: 20000));
                            singlePlayObj["title"] = track.voice; singlePlayObj["file"] = mediaInfo.finalStreamUrl;
                            if (movieSegs != null) singlePlayObj["segments"] = movieSegs.DeepClone();
                            htmlResponseBuilder.Append($"<div class=\"videos__item {itemClass} selector\" data-json='{JsonAttributeEncode(singlePlayObj.ToString(Newtonsoft.Json.Formatting.None))}'><div class=\"videos__item-title\">{HtmlEncode(track.voice)}</div></div>");
                        }
                    }
                }
                htmlResponseBuilder.Append("</div>");
                return Content(htmlResponseBuilder.ToString(), "text/html; charset=utf-8");
            } catch (Exception) { return Content("", "text/html; charset=utf-8"); }
        }

        private async Task<ActionResult> ProcessNativeSerial(string data, long id, string title, int s, int e, string activeVoice, string providerName, string sourceKey, MediaItem entry, bool rjson, string host, string provQuery)
        {
            try {
                if (!IsValidJson(data)) return Content("", "text/html; charset=utf-8");
                JToken parsedData = JToken.Parse(data); JArray rawParsed = parsedData is JObject ? new JArray(parsedData) : (JArray)parsedData;
                var voices = new Dictionary<string, ParseVc>();
                ParseVc getV(string n) { n = string.IsNullOrWhiteSpace(n) ? "За замовчуванням" : n.Trim(); if (!voices.ContainsKey(n)) voices[n] = new ParseVc{Name=n}; return voices[n]; }
                ParseSn getS(ParseVc v, string n) { n = string.IsNullOrWhiteSpace(n) ? "1 сезон" : n.Trim(); var sn = v.Sns.FirstOrDefault(x=>x.Name==n); if(sn==null){sn=new ParseSn{Name=n}; v.Sns.Add(sn);} return sn; }

                void ParseNode(JToken node, string currentVoice, string currentSeason) {
                    if (node is JArray arr) { foreach (var item in arr) ParseNode(item, currentVoice, currentSeason); } 
                    else if (node is JObject obj) {
                        string tTitle = obj["title"]?.ToString() ?? obj["comment"]?.ToString() ?? "";
                        string file = obj["file"]?.ToString() ?? obj["url"]?.ToString() ?? obj["link"]?.ToString();
                        string sub = obj["subtitle"]?.ToString();
                        if (providerName.Equals("Tortuga", StringComparison.OrdinalIgnoreCase) || providerName.Equals("Uaserials", StringComparison.OrdinalIgnoreCase)) {
                             if (!string.IsNullOrEmpty(file) && !file.Contains("http") && !file.StartsWith("[")) file = DecryptUaserials(file);
                             if (!string.IsNullOrEmpty(sub) && !sub.Contains("http") && !sub.StartsWith("[")) sub = DecryptUaserials(sub);
                        }
                        if (!string.IsNullOrEmpty(file)) {
                            if (IsValidJson(file)) { ParseNode(JToken.Parse(file), currentVoice, currentSeason); return; }
                            string eName = !string.IsNullOrWhiteSpace(tTitle) ? tTitle : "Епізод";
                            foreach (var track in ParseTortugaFileString(file, currentVoice, sub)) {
                                var vc = getV(track.voice); var sn = getS(vc, currentSeason); string specificEName = eName;
                                if (sn.Eps.Any(x => x.Name == specificEName)) specificEName = specificEName + " (" + (sn.Eps.Count + 1) + ")";
                                sn.Eps.Add(new ParseEp { Name = specificEName, FileUrl = track.url, SubUrl = track.sub });
                            }
                        } else {
                            var folder = obj["folder"] ?? obj["playlist"] ?? obj["seasons"] ?? obj["episodes"];
                            if (folder != null) {
                                if (Regex.IsMatch(tTitle, "сезон|season", RegexOptions.IgnoreCase)) ParseNode(folder, currentVoice, tTitle);
                                else ParseNode(folder, currentVoice == "За замовчуванням" ? tTitle : currentVoice + " " + tTitle, currentSeason);
                            }
                        }
                    }
                }

                ParseNode(rawParsed, "За замовчуванням", "1 сезон");
                var voiceList = voices.Values.Where(v => v.Sns.Any(season => season.Eps.Count > 0)).ToList();
                if (voiceList.Count == 0) return Content("", "text/html; charset=utf-8");

                int maxSeasonsFound = 0; int maxEpisodesFound = 0;
                foreach (var v in voiceList) {
                    v.Sns = v.Sns.Where(season => season.Eps.Count > 0).ToList();
                    if (v.Sns.Count > maxSeasonsFound) maxSeasonsFound = v.Sns.Count;
                    foreach(var sns in v.Sns) if (sns.Eps.Count > maxEpisodesFound) maxEpisodesFound = sns.Eps.Count;
                }

                if (entry != null) {
                    bool needSave = false;
                    if (entry.ParsedMaxSeason < maxSeasonsFound) { entry.ParsedMaxSeason = maxSeasonsFound; needSave = true; }
                    if (entry.ParsedMaxEpisode < maxEpisodesFound) { entry.ParsedMaxEpisode = maxEpisodesFound; needSave = true; }
                    if (needSave) HarvesterDB.SaveToFile();
                }

                if (string.IsNullOrEmpty(activeVoice) || !voices.ContainsKey(activeVoice)) activeVoice = voiceList[0].Name;
                var selectedVoice = voices[activeVoice]; bool hasMultipleVoices = voiceList.Count > 1 || voiceList[0].Name != "За замовчуванням";

                VoiceTpl vtpl = new VoiceTpl();
                if (hasMultipleVoices) foreach (var v in voiceList) vtpl.Append(v.Name, activeVoice == v.Name, host + "/lite/kmm_" + sourceKey + "?id=" + id + "&title=" + Uri.EscapeDataString(title) + "&serial=1&t=" + Uri.EscapeDataString(v.Name) + provQuery);

                if (s == -1) {
                    var tpl = hasMultipleVoices ? new SeasonTpl(vtpl) : new SeasonTpl();
                    for (int i = 0; i < selectedVoice.Sns.Count; i++) {
                        var m = Regex.Match(selectedVoice.Sns[i].Name, "(?:(\\d+)\\s*(?:сезон|season))", RegexOptions.IgnoreCase);
                        int parsedSeasonNum = (m.Success && int.TryParse(m.Groups[1].Value, out int sn)) ? sn : (i + 1);
                        tpl.Append(selectedVoice.Sns[i].Name, host + "/lite/kmm_" + sourceKey + "?id=" + id + "&title=" + Uri.EscapeDataString(title) + "&serial=1&s=" + i + (hasMultipleVoices ? "&t=" + Uri.EscapeDataString(activeVoice) : "") + provQuery, parsedSeasonNum);
                    }
                    return Content(rjson ? tpl.ToJson() : tpl.ToHtml(), "text/html; charset=utf-8");
                }

                string baseReferer = GetReferer(providerName);
                if (e == -1) {
                    var epsArray = new JArray(); StringBuilder htmlBuilder = new StringBuilder();
                    if (hasMultipleVoices) htmlBuilder.Append(vtpl.ToHtml());
                    htmlBuilder.Append("<div class=\"videos__line\">");

                    if (s < selectedVoice.Sns.Count) {
                        var season = selectedVoice.Sns[s];
                        var mS = Regex.Match(season.Name, "(?:(\\d+)\\s*(?:сезон|season))", RegexOptions.IgnoreCase);
                        int parsedSeasonNum = (mS.Success && int.TryParse(mS.Groups[1].Value, out int sn)) ? sn : (s + 1);

                        // Кнопка «Пропустити інтро»: TheIntroDB / AniSkip за номерами серій, не довше 2.5 с (далі — з кешу).
                        int EpNum(int i) { var m = Regex.Match(season.Eps[i].Name, "(?:(\\d+)\\s*(?:серія|episode))", RegexOptions.IgnoreCase); return (m.Success && int.TryParse(m.Groups[1].Value, out int n)) ? n : (i + 1); }
                        var skipSegs = await SkipSegments.ForEpisodesAsync(id, entry?.ImdbId, parsedSeasonNum, Enumerable.Range(0, season.Eps.Count).Select(EpNum), TimeSpan.FromSeconds(2.5));

                        for (int i = 0; i < season.Eps.Count; i++) {
                            var ep = season.Eps[i];
                            var mE = Regex.Match(ep.Name, "(?:(\\d+)\\s*(?:серія|episode))", RegexOptions.IgnoreCase);
                            int parsedEpNum = (mE.Success && int.TryParse(mE.Groups[1].Value, out int en)) ? en : (i + 1);

                            if (!string.IsNullOrEmpty(ep.FileUrl)) {
                                string fixedFileUrl = ep.FileUrl.Replace("\\/", "/");
                                fixedFileUrl = Regex.Replace(fixedFileUrl, "^\\{[^}]+\\}", "").Trim();
                                if (fixedFileUrl.StartsWith("//")) fixedFileUrl = "https:" + fixedFileUrl;

                                var mediaInfo = ProcessVideoUrl(fixedFileUrl, providerName, baseReferer, title);
                                if (string.IsNullOrEmpty(mediaInfo.finalStreamUrl)) continue;

                                var eObjReg = JObject.Parse(VideoTpl.ToJson(mediaInfo.actionType, mediaInfo.finalStreamUrl, ep.Name, subtitles: GetSubtitlesTpl(ep.SubUrl, baseReferer), streamquality: mediaInfo.sq, hls_manifest_timeout: 90000));
                                eObjReg["title"] = ep.Name; eObjReg["season"] = parsedSeasonNum; eObjReg["episode"] = parsedEpNum; eObjReg["file"] = mediaInfo.finalStreamUrl;
                                if (skipSegs.TryGetValue(parsedEpNum, out var seg)) eObjReg["segments"] = seg;
                                string vNameClean = GetCleanVoiceName(activeVoice);
                                if (!string.IsNullOrEmpty(vNameClean)) { eObjReg["voice_name"] = vNameClean; eObjReg["translation"] = vNameClean; }

                                epsArray.Add(eObjReg);
                                htmlBuilder.Append($"<div class=\"videos__item videos__episode selector\" data-json='{JsonAttributeEncode(eObjReg.ToString(Newtonsoft.Json.Formatting.None))}'><div class=\"videos__item-title\">{HtmlEncode(ep.Name)}</div></div>");
                            }
                        }
                    }
                    htmlBuilder.Append("</div>");
                    return Content(rjson ? epsArray.ToString() : htmlBuilder.ToString(), "text/html; charset=utf-8");
                }
                return Content("", "text/html; charset=utf-8");
            } catch (Exception) { return Content("", "text/html; charset=utf-8"); }
        }

        [HttpGet, Staticache(manually: true)]
        [Route("harvester/zetvideo/video")]
        public async Task<ActionResult> VideoZetvideo(string url, bool play = false)
        {
            if (string.IsNullOrEmpty(url)) return NotFound();
            string finalUrl = ""; string referer = "https://zetvideo.net/";
            try {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                string html = await client.GetStringAsync(url);
                var iframeMatch = Regex.Match(html, "(?:<iframe|<video|<div)[^>]+(?:src|data-src|data-iframe)=['\"]([^'\"]*zetvideo\\.net[^'\"]*)['\"]", RegexOptions.IgnoreCase);
                if (iframeMatch.Success) {
                    string src = iframeMatch.Groups[1].Value; if (src.StartsWith("//")) src = "https:" + src;
                    client.DefaultRequestHeaders.Remove("Referer"); client.DefaultRequestHeaders.Add("Referer", url);
                    html = await client.GetStringAsync(src); url = src; 
                }
                var fMatch = Regex.Match(html, "file:\\s*['\"](.*?)['\"]", RegexOptions.Singleline);
                if (fMatch.Success) {
                    finalUrl = fMatch.Groups[1].Value;
                    if (finalUrl == "index.m3u8" || finalUrl.StartsWith("index.m3u8")) {
                        string baseDir = url.Substring(0, url.LastIndexOf('/') + 1); finalUrl = baseDir + finalUrl;
                    }
                }
            } catch { }

            if (string.IsNullOrEmpty(finalUrl)) {
                 var result = await universal_playwright_resolver(url, "zetvideo"); finalUrl = result.url;
            }

            if (string.IsNullOrEmpty(finalUrl)) { if (play) return NotFound(); return Content("{}", "application/json"); }
            string streamUrl = Request.Scheme + "://" + Request.Host.Value + "/harvester/pstream?url=" + Uri.EscapeDataString(finalUrl) + "&refererBase=" + Uri.EscapeDataString(referer) + "#.m3u8";
            if (play) return Redirect(streamUrl);
            Response.Headers.TryAdd("Access-Control-Allow-Origin", "*");
            var epObj = JObject.Parse(VideoTpl.ToJson("play", streamUrl, "UAflix", httpContext: HttpContext));
            epObj["file"] = streamUrl; epObj["hls_type"] = "hlsjs"; epObj["hls_manifest_timeout"] = 120000; epObj["subtitles"] = new JArray();
            return Content(epObj.ToString(Newtonsoft.Json.Formatting.None), "application/json; charset=utf-8");
        }

        private static bool IsVodMarker(string f) => !string.IsNullOrEmpty(f) && (f.StartsWith(KMM.Harvester.Extractors.Anime.MikaiExtractor.Marker) || f.StartsWith(KMM.Harvester.Extractors.Anime.AnimeOnExtractor.Marker));

        private static readonly HttpClient _vodClient = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(10) };

        /// <summary>
        /// Серії AnimeON / Mikai: у базі лежить мітка, а не потік. Тут мітка → сторінка ashdi.vip/vod → m3u8.
        /// Результат кешується на 3 години, щоб перемотування і повтори не смикали джерело.
        /// </summary>
        [HttpGet]
        [Route("harvester/vod/video")]
        public async Task<ActionResult> VideoVod(string u, bool play = false)
        {
            if (string.IsNullOrEmpty(u)) return NotFound();
            u = u.Replace("#.m3u8", "");
            string cacheKey = "kmm_vod:" + u;
            if (!hybridCache.TryGetValue(cacheKey, out string streamUrl)) {
                string vod = null;
                HarvesterConfig.Load();
                if (u.StartsWith(KMM.Harvester.Extractors.Anime.MikaiExtractor.Marker)) vod = u.Substring(KMM.Harvester.Extractors.Anime.MikaiExtractor.Marker.Length);
                else if (u.StartsWith(KMM.Harvester.Extractors.Anime.AnimeOnExtractor.Marker))
                    vod = await KMM.Harvester.Extractors.Anime.AnimeOnExtractor.EpisodeVodUrlAsync(_vodClient, VodHost("AnimeON", "https://animeon.club"), u.Substring(KMM.Harvester.Extractors.Anime.AnimeOnExtractor.Marker.Length));

                bool moon = KMM.Harvester.Extractors.Anime.MoonAnime.IsMoonUrl(vod);
                if (!string.IsNullOrEmpty(vod)) {
                    if (vod.Contains(".m3u8") || vod.Contains(".mp4")) streamUrl = vod;
                    else if (moon) streamUrl = (await KMM.Harvester.Extractors.Anime.MoonAnime.ResolveAsync(vod)).file;
                    else streamUrl = (await KMM.Harvester.Extractors.Anime.AshdiVod.ResolveAsync(vod)).file;
                }
                if (string.IsNullOrEmpty(streamUrl)) { AppLogger.Log($"[VOD] ❌ Не вдалося отримати потік: {u}"); if (play) return NotFound(); return Content("{}", "application/json"); }
                // Посилання Moon підписане й живе близько 2 годин, тож кешуємо його коротше.
                hybridCache.Set(cacheKey, streamUrl, DateTime.Now.AddHours(moon ? 0.75 : 3));
            }

            string streamReferer = streamUrl.Contains("moonanime", StringComparison.OrdinalIgnoreCase) ? KMM.Harvester.Extractors.Anime.MoonAnime.Referer : GetDynamicReferer(streamUrl, "https://ashdi.vip/");
            string proxied = SafeHostStreamProxy(streamUrl, streamReferer);
            if (play) return Redirect(proxied);
            Response.Headers.TryAdd("Access-Control-Allow-Origin", "*");
            var epObj = JObject.Parse(VideoTpl.ToJson("play", proxied, "VOD", httpContext: HttpContext));
            epObj["file"] = proxied;
            return Content(epObj.ToString(Newtonsoft.Json.Formatting.None), "application/json; charset=utf-8");
        }

        /// <summary>Адреса джерела з налаштувань (перший увімкнений сайт балансера) або типова.</summary>
        private static string VodHost(string balancer, string fallback) {
            if (HarvesterConfig.Sites.TryGetValue(balancer, out var sites)) {
                var key = sites.Where(x => x.Value && HarvesterDomains.IsSiteKey(x.Key)).Select(x => x.Key).FirstOrDefault();
                if (key != null) return HarvesterDomains.GetCandidates(key).FirstOrDefault() ?? HarvesterDomains.DefaultUrl(key);
            }
            return fallback;
        }

        [HttpGet, Staticache(manually: true)]
        [Route("harvester/franko/video")]
        public async Task<ActionResult> VideoFranko(string info, string title = "", bool play = false)
        {
            if (info.Contains("#.m3u8")) info = info.Replace("#.m3u8", "");
            string imdbId = info; string season = "null"; string episode = "null";
            if (info.Contains("?s=")) { var qParts = info.Split("?s="); imdbId = qParts[0]; if (qParts.Length > 1 && qParts[1].Contains("&e=")) { var seParts = qParts[1].Split("&e="); season = seParts[0]; episode = seParts[1]; } } 
            else if (info.Contains("_")) { var parts = info.Split('_'); imdbId = parts[0]; season = parts.Length == 3 ? parts[1] : "null"; episode = parts.Length == 3 ? parts[2] : "null"; }

            string domain = "https://franko.uacdn.online";
            string pageUrl = season != "null" && episode != "null" ? $"{domain}/show/imdb/{imdbId}?autoplay=1&season={season}&episode={episode}" : $"{domain}/show/imdb/{imdbId}?autoplay=1";
            string fileUrl = ""; string capturedCookies = ""; string capturedUa = "";

            try {
                using var handler = new HttpClientHandler { UseCookies = true, AutomaticDecompression = DecompressionMethods.All };
                using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Referer", domain + "/show/imdb/" + imdbId);
                string html = await client.GetStringAsync(pageUrl);
                int vId = 0; int tId = 0;
                var payloadMatch = Regex.Match(html, @"window\.__PLAYER_PAYLOAD__\s*=\s*(\{.*?\});", RegexOptions.Singleline);
                if (payloadMatch.Success) {
                    try { var pl = JObject.Parse(payloadMatch.Groups[1].Value); vId = pl["id"]?.Value<int>() ?? 0; tId = pl["translate"]?.Value<int>() ?? 0; if (tId == 0 && pl["translations"] is JArray trs && trs.Count > 0) tId = trs[0]["id"]?.Value<int>() ?? 0; } catch {}
                }
                if (vId == 0) int.TryParse(Regex.Match(html, @"['""]?id['""]?\s*:\s*(\d+)").Groups[1].Value, out vId);
                if (tId == 0) int.TryParse(Regex.Match(html, @"['""]?(?:translate|translation(?:_id)?)['""]?\s*:\s*(\d+)").Groups[1].Value, out tId);

                if (vId > 0 && tId > 0) {
                    var cookies = handler.CookieContainer.GetCookies(new Uri(domain));
                    var cookieList = new List<string>(); foreach (Cookie c in cookies) cookieList.Add($"{c.Name}={c.Value}");
                    capturedCookies = string.Join("; ", cookieList); capturedUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
                    var payload = new JObject { ["id"] = vId, ["translation"] = tId, ["translate"] = tId, ["season_number"] = season == "null" ? null : (int?)int.Parse(season), ["episode_number"] = episode == "null" ? null : (int?)int.Parse(episode), ["season"] = season == "null" ? null : (int?)int.Parse(season), ["episode"] = episode == "null" ? null : (int?)int.Parse(episode), ["force_cdn"] = "", ["turnstile_token"] = "" };
                    using var req = new HttpRequestMessage(HttpMethod.Post, $"{domain}/api/player/files");
                    req.Headers.Add("Referer", pageUrl); req.Headers.Add("Origin", domain); req.Headers.Add("X-Requested-With", "XMLHttpRequest"); req.Headers.Add("Accept", "application/json, text/javascript, */*; q=0.01");
                    req.Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json");
                    var res = await client.SendAsync(req);
                    if (res.IsSuccessStatusCode) { var resStr = await res.Content.ReadAsStringAsync(); if (resStr.StartsWith("{")) { var json = JObject.Parse(resStr); fileUrl = json["file"]?.ToString() ?? json["url"]?.ToString() ?? json["media"]?.ToString(); } }
                }
            } catch (Exception ex) { AppLogger.Log($"[Franko Помилка] {ex.Message}"); }

            string memKey = "";
            if (string.IsNullOrEmpty(fileUrl)) {
                var result = await universal_playwright_resolver(pageUrl, "franko");
                if (string.IsNullOrEmpty(result.url)) { if (play) return NotFound(); return Content("{}", "application/json"); }
                fileUrl = result.url; memKey = result.memKey;
            } else {
                memKey = "franko_http_" + Guid.NewGuid().ToString("N");
                hybridCache.Set(memKey, (fileUrl, new List<HeadersModel> { new HeadersModel("Cookie", capturedCookies), new HeadersModel("User-Agent", capturedUa) }), cacheTime(240));
            }

            string finalStreamUrl = Request.Scheme + "://" + Request.Host.Value + "/harvester/pstream?url=" + Uri.EscapeDataString(fileUrl) + "&memKey=" + Uri.EscapeDataString(memKey) + "&refererBase=" + Uri.EscapeDataString(domain) + "#.m3u8";
            if (play) return Redirect(finalStreamUrl);
            Response.Headers.TryAdd("Access-Control-Allow-Origin", "*");
            var epObj = JObject.Parse(VideoTpl.ToJson("play", finalStreamUrl, "Franko.UACDN", httpContext: HttpContext));
            epObj["file"] = finalStreamUrl; epObj["hls_type"] = "hlsjs"; epObj["hls_manifest_timeout"] = 120000; epObj["subtitles"] = new JArray();
            return Content(epObj.ToString(Newtonsoft.Json.Formatting.None), "application/json; charset=utf-8");
        }

        [HttpGet]
        [Route("harvester/pstream")]
        public async Task StreamPlaywright()
        {
            try {
                Response.Headers.TryAdd("Access-Control-Allow-Origin", "*");
                string rawQuery = Request.QueryString.Value;
                if (string.IsNullOrEmpty(rawQuery) || !rawQuery.Contains("url=")) { Response.StatusCode = 404; return; }

                int urlIdx = rawQuery.IndexOf("url=") + 4; int memKeyIdx = rawQuery.IndexOf("&memKey="); int refIdx = rawQuery.IndexOf("&refererBase=");
                int endUrlIdx = memKeyIdx != -1 ? memKeyIdx : (refIdx != -1 ? refIdx : rawQuery.Length);
                string decodedUrl = Uri.UnescapeDataString(rawQuery.Substring(urlIdx, endUrlIdx - urlIdx));
                string hostUrl = Request.Scheme + "://" + Request.Host.Value;
                if (decodedUrl.StartsWith(hostUrl + "/ext/")) decodedUrl = decodedUrl.Replace(hostUrl + "/ext/", "https://");

                string memKey = memKeyIdx != -1 ? Uri.UnescapeDataString(rawQuery.Substring(memKeyIdx + 8, (refIdx != -1 ? refIdx - (memKeyIdx + 8) : rawQuery.Length - (memKeyIdx + 8)))) : "";
                string refererBase = refIdx != -1 ? Uri.UnescapeDataString(rawQuery.Substring(refIdx + 13)) : "";
                string authParams = decodedUrl.IndexOf("?") != -1 ? decodedUrl.Substring(decodedUrl.IndexOf("?")) : "";

                using var request = new HttpRequestMessage(HttpMethod.Get, decodedUrl);
                string clientIp = HttpContext.Connection.RemoteIpAddress?.ToString();
                if (!string.IsNullOrEmpty(clientIp) && clientIp != "::1" && clientIp != "127.0.0.1") { request.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp); request.Headers.TryAddWithoutValidation("X-Real-IP", clientIp); }

                if (!string.IsNullOrEmpty(memKey) && hybridCache.TryGetValue(memKey, out (string _, List<HeadersModel> headers) cache)) {
                    foreach (var h in cache.headers) {
                        string hn = h.name.ToLower();
                        if (hn is "user-agent" or "cookie" or "accept" or "accept-language" or "referer" or "origin" or "sec-ch-ua" or "sec-ch-ua-mobile" or "sec-ch-ua-platform") request.Headers.TryAddWithoutValidation(h.name, h.val);
                    }
                } else request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                if (!request.Headers.Contains("Referer") && !string.IsNullOrEmpty(refererBase)) request.Headers.TryAddWithoutValidation("Referer", refererBase);
                if (!request.Headers.Contains("Origin") && !string.IsNullOrEmpty(refererBase)) request.Headers.TryAddWithoutValidation("Origin", refererBase.TrimEnd('/'));

                if (decodedUrl.Contains("subterraneansyllogism") || decodedUrl.Contains("cloudorchestranova") || decodedUrl.Contains("cloudnestra")) { request.Headers.Remove("Referer"); request.Headers.Remove("Origin"); request.Headers.TryAddWithoutValidation("Referer", "https://cloudnestra.com/"); request.Headers.TryAddWithoutValidation("Origin", "https://cloudnestra.com"); }
                else if (decodedUrl.Contains("factorios.live") || decodedUrl.Contains("uacdn") || decodedUrl.Contains("ashdi.vip")) { request.Headers.Remove("X-Forwarded-For"); request.Headers.Remove("X-Real-IP"); request.Headers.Remove("Referer"); request.Headers.Remove("Origin"); request.Headers.TryAddWithoutValidation("Referer", "https://franko.uacdn.online/"); request.Headers.TryAddWithoutValidation("Origin", "https://franko.uacdn.online"); }

                if (Request.Headers.ContainsKey("Range")) request.Headers.TryAddWithoutValidation("Range", Request.Headers["Range"].ToString());
                using var response = await _proxyClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, HttpContext.RequestAborted);
                if (!response.IsSuccessStatusCode) { Response.StatusCode = (int)response.StatusCode; return; }

                if (decodedUrl.Contains(".m3u8") || decodedUrl.Contains(".m3u")) {
                    string text = await response.Content.ReadAsStringAsync(); Uri uri = new Uri(decodedUrl); string basePath = decodedUrl.Substring(0, decodedUrl.LastIndexOf('/') + 1);
                    var lines = text.Split('\n');
                    for (int i = 0; i < lines.Length; i++) {
                        string line = lines[i].TrimEnd('\r'); string trimmed = line.Trim();
                        if (string.IsNullOrEmpty(trimmed)) { lines[i] = line; continue; }
                        if (trimmed.StartsWith("#")) {
                            lines[i] = Regex.Replace(line, "URI=\"([^\"]+)\"", match => {
                                string urlInner = match.Groups[1].Value; if (urlInner.Contains("/harvester/pstream") || urlInner.StartsWith("data:")) return match.Value;
                                string fullUrl = urlInner.StartsWith("/") ? uri.Scheme + "://" + uri.Host + urlInner : (!urlInner.StartsWith("http") ? basePath + urlInner : urlInner);
                                if (!fullUrl.Contains("?") && !string.IsNullOrEmpty(authParams)) fullUrl += authParams;
                                return "URI=\"" + hostUrl + "/harvester/pstream?url=" + Uri.EscapeDataString(fullUrl) + "&memKey=" + Uri.EscapeDataString(memKey) + "&refererBase=" + Uri.EscapeDataString(refererBase) + "#" + (fullUrl.Contains(".m3u") ? ".m3u8" : (fullUrl.Contains(".key") ? ".key" : ".ts")) + "\"";
                            });
                        } else {
                            if (trimmed.Contains("/harvester/pstream") || trimmed.StartsWith("data:")) { lines[i] = line; continue; }
                            string fullUrl = trimmed.StartsWith("/") ? uri.Scheme + "://" + uri.Host + trimmed : (!trimmed.StartsWith("http") ? basePath + trimmed : trimmed);
                            if (!fullUrl.Contains("?") && !string.IsNullOrEmpty(authParams)) fullUrl += authParams;
                            lines[i] = hostUrl + "/harvester/pstream?url=" + Uri.EscapeDataString(fullUrl) + "&memKey=" + Uri.EscapeDataString(memKey) + "&refererBase=" + Uri.EscapeDataString(refererBase) + "#" + (fullUrl.Contains(".m3u") ? ".m3u8" : (fullUrl.Contains(".key") ? ".key" : ".ts"));
                        }
                    }
                    Response.ContentType = "application/vnd.apple.mpegurl"; var outBytes = Encoding.UTF8.GetBytes(string.Join("\n", lines)); await Response.Body.WriteAsync(outBytes, 0, outBytes.Length, HttpContext.RequestAborted);
                } else {
                    Response.StatusCode = (int)response.StatusCode;
                    if (response.Content.Headers.ContentLength.HasValue) Response.ContentLength = response.Content.Headers.ContentLength.Value;
                    if (response.Content.Headers.ContentRange != null) Response.Headers["Content-Range"] = response.Content.Headers.ContentRange.ToString();
                    if (response.Headers.AcceptRanges != null) Response.Headers["Accept-Ranges"] = response.Headers.AcceptRanges.ToString();
                    Response.ContentType = response.Content.Headers.ContentType?.MediaType ?? (decodedUrl.Contains(".ts") || decodedUrl.Contains(".js") || decodedUrl.Contains(".jpg") || decodedUrl.Contains(".jpeg") ? "video/mp2t" : (decodedUrl.Contains(".vtt") ? "text/vtt" : (decodedUrl.Contains(".srt") ? "text/plain" : "video/mp4")));
                    using var sourceStream = await response.Content.ReadAsStreamAsync(); await sourceStream.CopyToAsync(Response.Body, 1048576, HttpContext.RequestAborted);
                }
            } catch { if (!Response.HasStarted) Response.StatusCode = 500; }
        }

        async Task<(string url, string memKey)> universal_playwright_resolver(string uri, string prefix)
        {
            if (string.IsNullOrEmpty(uri)) return default;
            try {
                string memKey = prefix + ":magic_session_v42:" + uri;
                if (!hybridCache.TryGetValue(memKey, out (string url, List<HeadersModel> headers) cache)) {
                    var dictHeaders = httpHeaders(ModInit.VidLinkSettings)?.ToDictionary() ?? new Dictionary<string, string>();
                    string foundUrl = ""; var foundHeaders = new List<HeadersModel>();
                    using (var browser = new PlaywrightBrowser((string)null)) {
                        var page = await browser.NewPageAsync(ModInit.VidLinkSettings?.plugin, dictHeaders, proxy_data, false, false, true);
                        if (page == null) return default;
                        await page.AddInitScriptAsync("Object.defineProperty(navigator, 'webdriver', {get: () => undefined});");
                        page.Response += async (_, response) => { try { if (response.Url.Contains("/api/player/files") && response.Request.Method == "POST") { var json = JObject.Parse(await response.TextAsync()); string fUrl = json["file"]?.ToString(); if (!string.IsNullOrEmpty(fUrl)) browser.SetPageResult(fUrl); } } catch { } };
                        page.Request += (_, req) => { string rUrl = req.Url.ToLower(); if ((rUrl.Contains(".m3u8") || rUrl.Contains(".mp4")) && !rUrl.Contains("empty") && !rUrl.Contains("vast") && !rUrl.Contains("ad_") && !rUrl.Contains("banner")) if (!browser.IsCompleted) browser.SetPageResult(req.Url); };
                        await page.RouteAsync("**/*", async route => {
                            try {
                                if (browser.IsCompleted || Regex.IsMatch(route.Request.Url.Split('?')[0], "\\.(woff2?|vtt|srt|css|ico|jpg|jpeg|png|gif)$")) { await route.AbortAsync(); return; }
                                if (await PlaywrightBase.AbortOrCache(page, route, abortMedia: false, fullCacheJS: true)) return;
                                string rUrl = route.Request.Url.ToLower();
                                if ((rUrl.Contains(".m3u8") || rUrl.Contains(".mp4")) && !rUrl.Contains("empty") && !rUrl.Contains("vast") && !rUrl.Contains("ad_") && !rUrl.Contains("banner")) { browser.SetPageResult(route.Request.Url); await route.AbortAsync(); return; }
                                await route.ContinueAsync();
                            } catch { }
                        });
                        try { await page.GotoAsync(uri, new Microsoft.Playwright.PageGotoOptions { WaitUntil = Microsoft.Playwright.WaitUntilState.DOMContentLoaded, Timeout = 15000 }); } catch { }
                        for (int i = 0; i < 20; i++) { await Task.Delay(500); if (browser.IsCompleted) break; if (i == 4 || i == 10) { try { var size = page.ViewportSize; if (size != null) await page.Mouse.ClickAsync(size.Width / 2, size.Height / 2); } catch {} } }
                        foundUrl = await browser.WaitPageResult(6);
                        if (!string.IsNullOrEmpty(foundUrl)) {
                            try {
                                var cookies = await page.Context.CookiesAsync();
                                if (cookies != null && cookies.Count > 0) foundHeaders.Add(new HeadersModel("Cookie", string.Join("; ", cookies.Select(c => c.Name + "=" + c.Value))));
                                string ua = await page.EvaluateAsync<string>("navigator.userAgent");
                                if (!string.IsNullOrEmpty(ua)) foundHeaders.Add(new HeadersModel("User-Agent", ua));
                            } catch { }
                        }
                    }
                    if (string.IsNullOrEmpty(foundUrl)) { proxyManager?.Refresh(); return default; }
                    proxyManager?.Success(); cache = (foundUrl, foundHeaders); hybridCache.Set(memKey, cache, cacheTime(240));
                }
                return (cache.url, memKey);
            } catch { return default; }
        }

        [HttpGet, Staticache(manually: true)]
        [Route("harvester/vidlink/video")]
        public async Task<ActionResult> VideoVidlink(string id, bool play = false)
        {
            if (string.IsNullOrEmpty(id)) return NotFound();
            var result = await universal_playwright_resolver("https://vidlink.pro/movie/" + id + "?autoplay=1", "vidlink");
            if (string.IsNullOrEmpty(result.url)) { if (play) return NotFound(); return Content("{}", "application/json"); }
            string finalStreamUrl = Request.Scheme + "://" + Request.Host.Value + "/harvester/pstream?url=" + Uri.EscapeDataString(result.url) + "&memKey=" + Uri.EscapeDataString(result.memKey) + "&refererBase=https://vidlink.pro/#." + (result.url.Contains(".m3u") ? "m3u8" : "mp4");
            if (play) return Redirect(finalStreamUrl);
            Response.Headers.TryAdd("Access-Control-Allow-Origin", "*");
            var epObj = JObject.Parse(VideoTpl.ToJson("play", finalStreamUrl, "Українська", httpContext: HttpContext));
            epObj["file"] = finalStreamUrl; epObj["subtitles"] = new JArray(); epObj["hls_type"] = "hlsjs";
            return Content(epObj.ToString(Newtonsoft.Json.Formatting.None), "application/json; charset=utf-8");
        }

        [HttpGet, Staticache(manually: true)]
        [Route("harvester/vidlink/tv")]
        public async Task<ActionResult> VideoTvVidlink(string id, string s = null, string e = null, bool play = false)
        {
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(s) || string.IsNullOrEmpty(e)) return NotFound();
            var result = await universal_playwright_resolver("https://vidlink.pro/tv/" + id + "/" + s + "/" + e + "?autoplay=1", "vidlink");
            if (string.IsNullOrEmpty(result.url)) { if (play) return NotFound(); return Content("{}", "application/json"); }
            string finalStreamUrl = Request.Scheme + "://" + Request.Host.Value + "/harvester/pstream?url=" + Uri.EscapeDataString(result.url) + "&memKey=" + Uri.EscapeDataString(result.memKey) + "&refererBase=https://vidlink.pro/#." + (result.url.Contains(".m3u") ? "m3u8" : "mp4");
            if (play) return Redirect(finalStreamUrl);
            Response.Headers.TryAdd("Access-Control-Allow-Origin", "*");
            var epObj = JObject.Parse(VideoTpl.ToJson("play", finalStreamUrl, "Українська", httpContext: HttpContext));
            epObj["file"] = finalStreamUrl; epObj["subtitles"] = new JArray(); epObj["hls_type"] = "hlsjs";
            return Content(epObj.ToString(Newtonsoft.Json.Formatting.None), "application/json; charset=utf-8");
        }

        [HttpGet]
        [Route("harvester/1plus1/play/{embedId}/playlist.m3u8")]
        public async Task<ActionResult> Play1plus1OnTheFly(string embedId)
        {
            var res = await Fetch1plus1StreamAsync(embedId);
            if (string.IsNullOrEmpty(res.m3u8)) return Content("Помилка генерації токена OVVA", "text/plain");
            return Redirect(SafeHostStreamProxy(res.m3u8, "https://1plus1.video/"));
        }

        [HttpGet]
        [Route("harvester/teleportal/play/{hash}/playlist.m3u8")]
        public async Task<ActionResult> PlayTeleportalOnTheFly(string hash)
        {
            string m3u8 = await FetchTeleportalStreamAsync(hash);
            if (string.IsNullOrEmpty(m3u8)) return Content("Помилка генерації потоку Teleportal", "text/plain");
            return Redirect(SafeHostStreamProxy(m3u8, "https://teleportal.ua/"));
        }

        private async Task<string> FetchTeleportalStreamAsync(string hash) {
            try {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0"); client.DefaultRequestHeaders.Add("Referer", "https://teleportal.ua/");
                var root = JObject.Parse(await client.GetStringAsync("https://vcms-api2.starlight.digital/player-api/" + hash + "?referer=https%3A%2F%2Fteleportal.ua%2F&lang=ua"));
                if (root["video"] is JArray videoArray && videoArray.Count > 0) {
                    var video = videoArray[0]; string stream = video["mediaHlsNoAdv"]?.ToString() ?? video["mediaHls"]?.ToString();
                    if (string.IsNullOrEmpty(stream) && video["media"] is JArray mediaArray && mediaArray.Count > 0) stream = mediaArray[0]["url"]?.ToString();
                    return stream;
                }
            } catch { } return null;
        }

        private async Task<(string m3u8, string sub)> Fetch1plus1StreamAsync(string embedId) {
            try {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");
                var b64Match = Regex.Match(await client.GetStringAsync("https://1plus1.video/video/embed/" + embedId), "new OVVA\\(\"ovva-player\",\"([^\"]+)\"\\)");
                if (!b64Match.Success) return (null, null);
                string balancerUrl = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64Match.Groups[1].Value)))["balancer"]?.ToString();
                if (string.IsNullOrEmpty(balancerUrl)) return (null, null);
                var request = new HttpRequestMessage(HttpMethod.Get, balancerUrl); request.Headers.Add("Referer", "https://1plus1.video/");
                var response = await client.SendAsync(request);
                if (response.StatusCode == System.Net.HttpStatusCode.Redirect || response.StatusCode == System.Net.HttpStatusCode.Found) return (response.Headers.Location.ToString(), null);
                string resHtml = await response.Content.ReadAsStringAsync(); var match302 = Regex.Match(resHtml, "302=(https?://[^\\s]+\\.m3u8)");
                return match302.Success ? (match302.Groups[1].Value, null) : (resHtml.StartsWith("http") ? (resHtml.Trim(), null) : (null, null));
            } catch { return (null, null); }
        }

        private async Task<(string m3u8, string sub)> FetchUaserialsIframeAsync(string iframeUrl) {
            try {
                if (iframeUrl.StartsWith("//")) iframeUrl = "https:" + iframeUrl;
                string html = "";
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0"); client.DefaultRequestHeaders.Add("Referer", "https://uaserials.com/");
                var response = await client.GetAsync(iframeUrl);
                if (response.IsSuccessStatusCode) html = await response.Content.ReadAsStringAsync();
                if (string.IsNullOrEmpty(html) || html.Contains("Cloudflare") || html.Contains("Just a moment")) {
                    using (var browser = new PlaywrightBrowser((string)null)) {
                        var page = await browser.NewPageAsync(null, null, default((string, string, string)), false, false, true);
                        if (page != null) { await page.GotoAsync(iframeUrl); await page.WaitForLoadStateAsync(Microsoft.Playwright.LoadState.DOMContentLoaded); await Task.Delay(2500); html = await page.ContentAsync(); }
                    }
                }
                var fMatch = Regex.Match(html, "file:\\s*(['\"])(.*?)\\1", RegexOptions.Singleline);
                if (fMatch.Success) {
                    string enc = fMatch.Groups[2].Value; string dec = (enc.Contains(".m3u8") || enc.StartsWith("[")) ? enc : DecryptUaserials(enc);
                    string sub = null;
                    if (!dec.StartsWith("[")) {
                        var sMatch = Regex.Match(html, "subtitle:\\s*(['\"])(.*?)\\1", RegexOptions.Singleline);
                        if (sMatch.Success) { string decSub = DecryptUaserials(sMatch.Groups[2].Value); sub = !string.IsNullOrEmpty(decSub) ? decSub : sMatch.Groups[2].Value; }
                    }
                    return (dec, sub);
                }
            } catch { } return (null, null);
        }
    }
}
