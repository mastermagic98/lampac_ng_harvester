using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors.Anime
{
    /// <summary>
    /// Плеєр moonanime.art (iframe/vod) без браузера. Сторінка містить var _x = atob("...") — обфускований JS плеєра:
    /// 1) зовнішній шар: байт 0 — початок "ковзного" XOR, байти 1..32 — ключ, далі дані
    ///    (x[i] = b[i+33] ^ key[i%32] ^ rolling; rolling = (b[i+33] + key[i%32]) &amp; 255);
    ///    старий формат — ключ у байтах 0..31 без rolling;
    /// 2) у JS: var rawVideo = _0xd("base64") (або file: _0xd(...)), де _0xd — XOR з ключем var k = "..." (запасний "mAnK").
    /// Результат — m3u8 або рядок якостей "[1080p]url,[720p]url". Логіка повторює core (src/providers/cdn/moonanime).
    /// З грудня 2026 сторінка має ще один шар поверх цього: &lt;script type="application/octet-stream"&gt;base64&lt;/script&gt;
    /// і вбудований скрипт, що вирізає 32 байти ключа (.slice(a,b)), XOR-ить їх з atob('маска'),
    /// розшифровує решту AES-GCM (iv — перші 12 байтів, тег — останні 16) і розпаковує zlib → справжній HTML плеєра.
    /// </summary>
    public static class MoonAnime
    {
        public const string Origin = "https://moonanime.art";
        public const string Referer = "https://moonanime.art/";
        private const string InnerFallbackKey = "mAnK";
        private static readonly string[] OuterMarkers = { "Playerjs", "file:", "_0xd" };

        private static readonly HttpClient _client = new HttpClient(new HttpClientHandler {
            AutomaticDecompression = System.Net.DecompressionMethods.All, UseCookies = false
        }) { Timeout = TimeSpan.FromSeconds(12) };

        public static bool IsMoonUrl(string url) => !string.IsNullOrEmpty(url) && url.IndexOf("moonanime.", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Сторінка плеєра → (потік, субтитри). Потік — найкраща якість з рядка якостей або єдиний m3u8.</summary>
        public static async Task<(string file, string subtitle)> ResolveAsync(string iframeUrl, string referer = null, CancellationToken ct = default) {
            try {
                if (iframeUrl.StartsWith("//")) iframeUrl = "https:" + iframeUrl;
                using var req = new HttpRequestMessage(HttpMethod.Get, iframeUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64; rv:156.0) Gecko/20100101 Firefox/156.0");
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
                req.Headers.TryAddWithoutValidation("Referer", referer ?? (iframeUrl.Contains("animeon.club") ? "https://animeon.club/" : Referer));
                // Без заголовків навігації браузера сайт відповідає 400.
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
                req.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
                using var res = await _client.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) { AppLogger.Log($"[MoonAnime] ❌ HTTP {(int)res.StatusCode}: {iframeUrl}"); return (null, null); }
                var (file, sub) = Decrypt(await res.Content.ReadAsStringAsync());
                if (string.IsNullOrEmpty(file)) { AppLogger.Log($"[MoonAnime] ❌ Не вдалося розшифрувати плеєр: {iframeUrl}"); return (null, null); }
                return (BestQuality(file), sub);
            } catch (Exception ex) {
                AppLogger.Log($"[MoonAnime] ❌ {ex.Message}");
                return (null, null);
            }
        }

        /// <summary>HTML плеєра → (file, subtitle) як у Playerjs.</summary>
        public static (string file, string subtitle) Decrypt(string html) {
            string inner = AesLayerDecode(html);
            if (inner != null) html = inner;
            string js = OuterDecode(html);
            if (js == null) return (null, null);
            string key = DynamicKey(js);

            string file = null;
            var m = Regex.Match(js, @"var\s+rawVideo\s*=\s*_0xd\(""([^""]+)""\)");
            if (m.Success) file = InnerDecode(m.Groups[1].Value, key);
            if (file == null) {
                m = Regex.Match(js, @"file:\s*_0xd\(""([^""]+)""\)");
                if (m.Success) file = InnerDecode(m.Groups[1].Value, key);
            }
            if (file == null) {
                m = Regex.Match(js, @"(?:var\s+rawVideo\s*=\s*|file:\s*)""([^""]+)""");
                if (m.Success) file = m.Groups[1].Value;
            }
            if (file == null) return (null, null);

            string sub = null;
            m = Regex.Match(js, @"var\s+rawSubtitle\s*=\s*_0xd\(""([^""]+)""\)");
            if (!m.Success) m = Regex.Match(js, @"subtitle:\s*_0xd\(""([^""]+)""\)");
            if (m.Success) sub = InnerDecode(m.Groups[1].Value, key);

            return (file.Replace("\\/", "/"), sub);
        }

        /// <summary>"[1080p]url,[720p]url" → url найвищої якості; одиночний URL лишається як є.</summary>
        public static string BestQuality(string file) {
            if (string.IsNullOrEmpty(file) || !file.Contains("[")) return file;
            var best = Regex.Matches(file, @"\[([^\]]+)\]\s*(https?://[^,\s]+)")
                .Select(x => (q: int.TryParse(Regex.Match(x.Groups[1].Value, @"\d+").Value, out int v) ? v : 0, url: x.Groups[2].Value))
                .OrderByDescending(x => x.q).FirstOrDefault();
            return string.IsNullOrEmpty(best.url) ? file : best.url;
        }

        /// <summary>Шар AES-GCM + zlib. null — сторінка без цього шару або формат змінився.</summary>
        public static string AesLayerDecode(string html) {
            var data = Regex.Match(html ?? "", @"<script[^>]+type=""application/octet-stream""[^>]*>([^<]+)</script>");
            if (!data.Success) return null;
            var slice = Regex.Match(html, @"\.slice\((\d+)\s*,\s*(\d+)\)");
            var mask = Regex.Match(html, @"atob\('([A-Za-z0-9+/=]+)'\)");
            if (!slice.Success || !mask.Success) return null;
            try {
                byte[] p = Convert.FromBase64String(Regex.Replace(data.Groups[1].Value, @"\s+", ""));
                byte[] m = Convert.FromBase64String(mask.Groups[1].Value);
                int a = int.Parse(slice.Groups[1].Value), b = int.Parse(slice.Groups[2].Value);
                if (b - a != 32 || m.Length < 32 || b > p.Length) return null;

                var key = new byte[32];
                for (int i = 0; i < 32; i++) key[i] = (byte)(m[i] ^ p[a + i]);
                byte[] rest = p.Take(a).Concat(p.Skip(b)).ToArray();
                if (rest.Length < 12 + 16) return null;

                var iv = rest.AsSpan(0, 12);
                var tag = rest.AsSpan(rest.Length - 16, 16);
                var ct = rest.AsSpan(12, rest.Length - 28);
                var plain = new byte[ct.Length];
                using (var gcm = new AesGcm(key, 16)) gcm.Decrypt(iv, ct, tag, plain);

                using var z = new ZLibStream(new MemoryStream(plain), CompressionMode.Decompress);
                using var sr = new StreamReader(z, Encoding.UTF8);
                return sr.ReadToEnd();
            } catch (Exception ex) {
                AppLogger.Log($"[MoonAnime] ⚠️ Шар AES не розшифрувався: {ex.Message}");
                return null;
            }
        }

        public static string OuterDecode(string html) {
            var m = Regex.Match(html ?? "", @"var\s+_\w+\s*=\s*atob\(""([^""]+)""\)");
            if (!m.Success) return null;
            byte[] b;
            try { b = Convert.FromBase64String(m.Groups[1].Value); } catch { return null; }
            if (b.Length <= 33) return null;

            // Новий формат: ковзний XOR.
            int rolling = b[0];
            var x = new byte[b.Length - 33];
            for (int i = 0; i < x.Length; i++) {
                int bt = b[i + 33], kb = b[1 + (i % 32)];
                x[i] = (byte)(bt ^ kb ^ rolling);
                rolling = (bt + kb) & 255;
            }
            string text = Encoding.UTF8.GetString(x);
            if (OuterMarkers.Any(text.Contains)) return text;

            // Старий формат: статичний XOR з ключем у перших 32 байтах.
            var y = new byte[b.Length - 32];
            for (int i = 0; i < y.Length; i++) y[i] = (byte)(b[i + 32] ^ b[i % 32]);
            text = Encoding.UTF8.GetString(y);
            return OuterMarkers.Any(text.Contains) ? text : null;
        }

        public static string DynamicKey(string js) {
            var m = Regex.Match(js, @"function\s+_0xd\([^)]*\)\s*\{\s*var\s+k\s*=\s*""([^""]+)""");
            if (m.Success) return m.Groups[1].Value;
            m = Regex.Match(js, @"var\s+k\s*=\s*""([A-Za-z0-9_-]{4,32})""");
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string InnerDecode(string encoded, string key) {
            foreach (var k in string.IsNullOrEmpty(key) ? new[] { InnerFallbackKey } : new[] { key, InnerFallbackKey }) {
                try {
                    byte[] b = Convert.FromBase64String(encoded);
                    var bytes = new byte[b.Length];
                    for (int i = 0; i < b.Length; i++) bytes[i] = (byte)(b[i] ^ k[i % k.Length]);
                    // У JS: decodeURIComponent(escape(out)) — тобто байти — це UTF-8.
                    string s;
                    try { s = new UTF8Encoding(false, true).GetString(bytes); }
                    catch { s = new string(bytes.Select(c => (char)c).ToArray()); }
                    if (s.StartsWith("http://") || s.StartsWith("https://") || s.Contains("[") || s.Contains(".m3u8")) return s;
                } catch { }
            }
            return null;
        }
    }
}
