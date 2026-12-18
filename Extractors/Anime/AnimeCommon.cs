using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Extractors.Anime
{
    /// <summary>Назви тайтлу, за якими шукають аніме-джерела (оригінальна, англійська, українська).</summary>
    public class AnimeQuery
    {
        public string Title;      // українська назва з TMDB
        public string OrigTitle;  // оригінальна (часто японською)
        public string EnTitle;    // англійська з TMDB
        public string ImdbId;
        public int Year;
        public bool IsTv;

        public IEnumerable<string> SearchTexts() {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in new[] { OrigTitle, EnTitle, Title }) {
                if (string.IsNullOrWhiteSpace(t)) continue;
                string q = t.Trim();
                if (seen.Add(q)) yield return q;
            }
        }

        /// <summary>Чи збігається назва джерела з однією з наших (без розділових знаків і регістру).</summary>
        /// <summary>Чи закінчується якась із наших назв числом (тоді число в кінці назви джерела — не номер сезону).</summary>
        public bool TitleEndsWithNumber => new[] { Title, OrigTitle, EnTitle }.Any(x => !string.IsNullOrWhiteSpace(x) && Regex.IsMatch(x.Trim(), @"\d$"));

        public bool NameMatches(params string[] names) {
            var ours = new[] { Title, OrigTitle, EnTitle }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(AnimeText.Norm).ToList();
            foreach (var n in names) {
                if (string.IsNullOrWhiteSpace(n)) continue;
                string nn = AnimeText.Norm(n);
                if (nn.Length > 0 && ours.Contains(nn)) return true;
            }
            return false;
        }
    }

    public static class AnimeText
    {
        public static string Norm(string s) {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.ToLowerInvariant().Replace('’', '\'').Replace('ё', 'е');
            return Regex.Replace(s, @"[^\p{L}\p{N}]+", "");
        }

        /// <summary>Номер сезону з назви: "2 сезон", "Season 2", "2nd Season", "... 2". 0, якщо не видно.</summary>
        public static int SeasonFromName(string name) => SeasonFromName(name, true);

        /// <param name="allowTrailing">Чи вважати сезоном число в кінці назви ("Фрірен 2"). Вимикайте, якщо сама назва закінчується числом ("Kaiju No. 8").</param>
        public static int SeasonFromName(string name, bool allowTrailing) {
            if (string.IsNullOrWhiteSpace(name)) return 0;
            var m = Regex.Match(name, @"(\d{1,2})(?:st|nd|rd|th)?\s*[- ]?(?:сезон|sezon|season)", RegexOptions.IgnoreCase);
            if (m.Success) return int.Parse(m.Groups[1].Value);
            m = Regex.Match(name, @"(?:сезон|season)\s*(\d{1,2})\b", RegexOptions.IgnoreCase);
            if (m.Success) return int.Parse(m.Groups[1].Value);
            if (!allowTrailing) return 0;
            m = Regex.Match(name.Trim(), @"\s(\d{1,2})$");
            if (m.Success) return int.Parse(m.Groups[1].Value);
            return 0;
        }
    }

    /// <summary>
    /// Сторінка плеєра ashdi.vip/vod/{id} → посилання на потік (m3u8).
    /// Аніме-джерела дають такі сторінки на кожну серію; розбираємо їх лише під час відтворення,
    /// щоб пошук не робив сотні запитів на один серіал.
    /// </summary>
    public static class AshdiVod
    {
        private static readonly HttpClient _client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(10) };

        public static async Task<(string file, string subtitle)> ResolveAsync(string vodUrl, string referer = null) {
            if (string.IsNullOrWhiteSpace(vodUrl)) return (null, null);
            if (vodUrl.StartsWith("//")) vodUrl = "https:" + vodUrl;
            try {
                using var req = new HttpRequestMessage(HttpMethod.Get, vodUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
                req.Headers.TryAddWithoutValidation("Referer", referer ?? "https://ashdi.vip/");
                using var res = await _client.SendAsync(req);
                if (!res.IsSuccessStatusCode) return (null, null);
                string html = await res.Content.ReadAsStringAsync();
                string file = JsVar(html, "file");
                if (string.IsNullOrEmpty(file)) return (null, null);
                // Кілька якостей: "[480p]url,[1080p]url" — беремо останню (найвищу).
                if (file.StartsWith("[") && !file.StartsWith("[{")) {
                    var parts = Regex.Matches(file, @"\[[^\]]+\]([^,\s]+)");
                    if (parts.Count > 0) file = parts[parts.Count - 1].Groups[1].Value;
                }
                if (file.StartsWith("//")) file = "https:" + file;
                if (!file.StartsWith("http")) return (null, null);
                return (file, JsVar(html, "subtitle"));
            } catch { return (null, null); }
        }

        private static string JsVar(string html, string name) {
            var m = Regex.Match(html, name + @"\s*:\s*'((?:\\'|[^'])*)'");
            if (m.Success) return m.Groups[1].Value.Replace("\\'", "'").Replace("\\/", "/");
            m = Regex.Match(html, name + @"\s*:\s*""((?:\\""|[^""])*)""");
            if (m.Success) return m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\/", "/");
            return null;
        }
    }

    /// <summary>Збирає озвучки → сезони → серії у формат, який читає HarvesterController (як плейлист playerjs).</summary>
    public class VoiceTree
    {
        private readonly Dictionary<string, SortedDictionary<int, SortedDictionary<int, string>>> _voices =
            new Dictionary<string, SortedDictionary<int, SortedDictionary<int, string>>>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _order = new List<string>();

        public int EpisodeCount { get; private set; }

        public void Add(string voice, int season, int episode, string file) {
            if (string.IsNullOrWhiteSpace(file)) return;
            voice = string.IsNullOrWhiteSpace(voice) ? "Українська" : voice.Trim();
            // Назви сезонів/серій у назві озвучки збивають розбір плеєра.
            voice = Regex.Replace(voice, @"сезон|season|серія|episode", "", RegexOptions.IgnoreCase).Trim();
            if (voice.Length == 0) voice = "Українська";
            if (season <= 0) season = 1;
            if (!_voices.TryGetValue(voice, out var seasons)) {
                seasons = new SortedDictionary<int, SortedDictionary<int, string>>();
                _voices[voice] = seasons; _order.Add(voice);
            }
            if (!seasons.TryGetValue(season, out var eps)) { eps = new SortedDictionary<int, string>(); seasons[season] = eps; }
            if (episode <= 0) episode = eps.Count + 1;
            if (!eps.ContainsKey(episode)) { eps[episode] = file; EpisodeCount++; }
        }

        public string ToSerialJson() {
            var arr = new JArray();
            foreach (var voice in _order) {
                var seasonsArr = new JArray();
                foreach (var s in _voices[voice]) {
                    var epArr = new JArray();
                    foreach (var e in s.Value) epArr.Add(new JObject { ["title"] = $"Серія {e.Key}", ["file"] = e.Value });
                    seasonsArr.Add(new JObject { ["title"] = $"{s.Key} сезон", ["folder"] = epArr });
                }
                arr.Add(new JObject { ["title"] = voice, ["folder"] = seasonsArr });
            }
            return arr.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// <summary>Фільм: одна серія на озвучку → [{title: озвучка, file}].</summary>
        public string ToMovieJson() {
            var arr = new JArray();
            foreach (var voice in _order) {
                var first = _voices[voice].Values.SelectMany(x => x.Values).FirstOrDefault();
                if (first != null) arr.Add(new JObject { ["title"] = voice, ["file"] = first });
            }
            return arr.ToString(Newtonsoft.Json.Formatting.None);
        }
    }

    /// <summary>Сайт відповів помилкою (5xx, 403, таймаут): не записуємо NOT_FOUND, а ставимо сайт на паузу.</summary>
    public class SourceDownException : Exception
    {
        public SourceDownException(string msg) : base(msg) { }
    }

    public static class AnimeHttp
    {
        public static async Task<JToken> GetJsonAsync(HttpClient client, string url, string referer) {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
            HttpResponseMessage res;
            try { res = await client.SendAsync(req); }
            catch (Exception ex) { throw new SourceDownException(ex.Message); }
            using (res) {
                int code = (int)res.StatusCode;
                if (code == 404) return null;
                if (code >= 500 || code == 403 || code == 429) throw new SourceDownException($"HTTP {code}");
                if (!res.IsSuccessStatusCode) return null;
                string body = await res.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(body) || !(body.TrimStart().StartsWith("{") || body.TrimStart().StartsWith("["))) {
                    if (body != null && (body.Contains("Just a moment") || body.Contains("cf-browser-verification"))) throw new SourceDownException("Cloudflare");
                    return null;
                }
                try { return JToken.Parse(body); } catch { return null; }
            }
        }
    }
}
