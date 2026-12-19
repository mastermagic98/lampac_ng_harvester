using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Відрізки для кнопки «Пропустити» в плеєрі Lampa (поле segments.skip у JSON серії/фільму).
    /// 1) TheIntroDB (api.theintrodb.org/v4/media?tmdb_id=&amp;season=&amp;episode=): інтро і переказ для фільмів і серіалів.
    /// 2) Якщо там нічого — AniSkip (api.aniskip.com/v2/skip-times/{mal}/{episode}): опенінг і переказ аніме.
    ///    MAL id береться з api.mikai.me/public/v1/anime?search={imdb}; кожен сезон аніме має свій MAL id,
    ///    тож сезон N — це N-й запис з тим самим IMDb (за зростанням MAL id).
    /// Усе кешується в пам'яті: знайдене — на добу, порожнє — на 6 годин.
    /// Ідею й API взято з репозиторію core (src/api/services/theintrodb.ts, aniskip.ts).
    /// </summary>
    public static class SkipSegments
    {
        private static readonly HttpClient _client = CreateClient();
        private static readonly ConcurrentDictionary<string, (List<(int start, int end)> list, DateTime until)> _cache = new ConcurrentDictionary<string, (List<(int, int)>, DateTime)>();
        private static readonly ConcurrentDictionary<string, (List<int> mal, DateTime until)> _malCache = new ConcurrentDictionary<string, (List<int>, DateTime)>();

        private static HttpClient CreateClient() {
            var c = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(5) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "KMM.Harvester/1.0");
            return c;
        }

        /// <summary>
        /// Відрізки для кількох серій одного сезону паралельно, не довше за budget.
        /// Що не встигло — повернеться при наступному відкритті (запит продовжує йти і потрапить у кеш).
        /// </summary>
        public static async Task<Dictionary<int, JToken>> ForEpisodesAsync(long tmdbId, string imdbId, int season, IEnumerable<int> episodes, TimeSpan budget) {
            var res = new Dictionary<int, JToken>();
            if (tmdbId <= 0 && string.IsNullOrEmpty(imdbId)) return res;
            var tasks = episodes.Distinct().ToDictionary(e => e, e => GetAsync(tmdbId, imdbId, true, season, e));
            await Task.WhenAny(Task.WhenAll(tasks.Values), Task.Delay(budget));
            foreach (var kv in tasks)
                if (kv.Value.IsCompletedSuccessfully && kv.Value.Result.Count > 0) res[kv.Key] = ToJson(kv.Value.Result);
            return res;
        }

        public static async Task<JToken> ForMovieAsync(long tmdbId, string imdbId, TimeSpan budget) {
            if (tmdbId <= 0 && string.IsNullOrEmpty(imdbId)) return null;
            var t = GetAsync(tmdbId, imdbId, false, 0, 0);
            await Task.WhenAny(t, Task.Delay(budget));
            return t.IsCompletedSuccessfully && t.Result.Count > 0 ? ToJson(t.Result) : null;
        }

        /// <summary>Формат Lampa: {"ad":[], "skip":[{start, end}]} у секундах.</summary>
        private static JToken ToJson(List<(int start, int end)> list) =>
            new JObject { ["ad"] = new JArray(), ["skip"] = new JArray(list.Select(x => new JObject { ["start"] = x.start, ["end"] = x.end })) };

        public static async Task<List<(int start, int end)>> GetAsync(long tmdbId, string imdbId, bool isTv, int season, int episode) {
            string key = $"{tmdbId}|{imdbId}|{(isTv ? $"{season}x{episode}" : "movie")}";
            if (_cache.TryGetValue(key, out var c) && c.until > DateTime.Now) return c.list;

            var list = await IntroDbAsync(tmdbId, imdbId, isTv, season, episode);
            if (list.Count == 0 && isTv && !string.IsNullOrEmpty(imdbId)) list = await AniSkipAsync(imdbId, season, episode);

            _cache[key] = (list, DateTime.Now.AddHours(list.Count > 0 ? 24 : 6));
            return list;
        }

        private static async Task<List<(int, int)>> IntroDbAsync(long tmdbId, string imdbId, bool isTv, int season, int episode) {
            var list = new List<(int, int)>();
            string q = tmdbId > 0 ? $"tmdb_id={tmdbId}" : $"imdb_id={Uri.EscapeDataString(imdbId)}";
            if (isTv) q += $"&season={season}&episode={episode}";
            var j = await GetJsonAsync($"https://api.theintrodb.org/v4/media?{q}") as JObject;
            if (j == null) return list;

            // Переказ і інтро; титри не беремо: кінця в них часто немає, і перемотка в кінець лише закриває серію.
            foreach (var kind in new[] { "recap", "intro" }) {
                if (!(j[kind] is JArray arr)) continue;
                foreach (JObject seg in arr.OfType<JObject>()) {
                    long? s = seg["start_ms"]?.Type == JTokenType.Integer ? seg["start_ms"].Value<long>() : (long?)null;
                    long? e = seg["end_ms"]?.Type == JTokenType.Integer ? seg["end_ms"].Value<long>() : (long?)null;
                    if (e == null || e <= 0 || (s != null && e <= s)) continue;
                    list.Add(((int)((s ?? 0) / 1000), (int)Math.Ceiling(e.Value / 1000.0)));
                }
            }
            return list;
        }

        private static async Task<List<(int, int)>> AniSkipAsync(string imdbId, int season, int episode) {
            var list = new List<(int, int)>();
            var mals = await MalIdsAsync(imdbId);
            int idx = Math.Max(1, season) - 1;
            if (mals.Count == 0 || idx >= mals.Count) return list;

            var j = await GetJsonAsync($"https://api.aniskip.com/v2/skip-times/{mals[idx]}/{episode}?types=op&types=recap&episodeLength=0") as JObject;
            if (j?["found"]?.Value<bool>() != true || !(j["results"] is JArray arr)) return list;
            foreach (JObject r in arr.OfType<JObject>()) {
                double s = r["interval"]?["startTime"]?.Value<double>() ?? -1, e = r["interval"]?["endTime"]?.Value<double>() ?? -1;
                if (s < 0 || e <= s) continue;
                list.Add(((int)s, (int)Math.Ceiling(e)));
            }
            return list.OrderBy(x => x.Item1).ToList();
        }

        private static async Task<List<int>> MalIdsAsync(string imdbId) {
            if (_malCache.TryGetValue(imdbId, out var c) && c.until > DateTime.Now) return c.mal;
            var mals = new List<int>();
            var j = await GetJsonAsync($"https://api.mikai.me/public/v1/anime?search={Uri.EscapeDataString(imdbId)}") as JObject;
            if (j?["result"] is JArray arr)
                mals = arr.OfType<JObject>()
                    .Where(x => x["ids"]?["imdb"]?.ToString() == imdbId)
                    .Select(x => x["ids"]?["mal"]?.Type == JTokenType.Integer ? x["ids"]["mal"].Value<int>() : 0)
                    .Where(x => x > 0).Distinct().OrderBy(x => x).ToList();
            _malCache[imdbId] = (mals, DateTime.Now.AddDays(mals.Count > 0 ? 7 : 1));
            return mals;
        }

        private static async Task<JToken> GetJsonAsync(string url) {
            try {
                using var res = await _client.GetAsync(url);
                if (!res.IsSuccessStatusCode) return null;
                string body = await res.Content.ReadAsStringAsync();
                return body.TrimStart().StartsWith("{") ? JToken.Parse(body) : null;
            } catch { return null; }
        }
    }
}
