using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Anime;

namespace KMM.Harvester.Extractors
{
    /// <summary>
    /// uafilm.me — JSON API (як у модулі UAFilm з Lampac):
    ///   /api/v1/search/{назва}?loader=searchPage → results[] { id, imdb_id, tmdb_id, original_title, year }
    ///   /api/v1/titles/{id}?loader=titlePage → title { is_series, seasons_count, videos[] { name, origin, src } }
    ///   /api/v1/titles/{id}/seasons/{s}?loader=seasonPage → episodes.data[] { season_number, episode_number, primary_video.id }
    ///   /api/v1/watch/{videoId} → video.src
    /// Збіг шукаємо за IMDb/TMDB, інакше за оригінальною назвою і роком.
    /// Серії зберігаються як [UAFILM_WATCH]{videoId} і розбираються під час відтворення.
    /// </summary>
    public class UafilmExtractor
    {
        public const string Provider = "UAFilm";
        public const string Marker = "[UAFILM_WATCH]";
        private readonly HttpClient _client;

        public UafilmExtractor(HttpClient client) { _client = client; }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId) {
            string host = domain.TrimEnd('/');
            string referer = host + "/";

            var search = await AnimeHttp.GetJsonAsync(_client, $"{host}/api/v1/search/{Uri.EscapeDataString(query)}?loader=searchPage", referer);
            if (!(search?["results"] is JArray results) || results.Count == 0) return false;

            string normOrig = AnimeText.Norm(origTitle);
            var hit = results.OfType<JObject>().FirstOrDefault(r =>
                (!string.IsNullOrEmpty(imdbId) && string.Equals(r["imdb_id"]?.ToString(), imdbId, StringComparison.OrdinalIgnoreCase)) ||
                (tmdbId > 0 && r["tmdb_id"]?.Type == JTokenType.Integer && r["tmdb_id"].Value<long>() == tmdbId));
            hit ??= results.OfType<JObject>().FirstOrDefault(r =>
                normOrig.Length > 0 && AnimeText.Norm(r["original_title"]?.ToString()) == normOrig &&
                (year <= 0 || Math.Abs((r["year"]?.Value<int?>() ?? 0) - year) <= 1));
            if (hit == null) return false;

            int id = hit["id"]?.Value<int>() ?? 0;
            if (id == 0) return false;

            var page = await AnimeHttp.GetJsonAsync(_client, $"{host}/api/v1/titles/{id}?loader=titlePage", referer);
            var t = page?["title"] as JObject;
            if (t == null) return false;
            bool series = t["is_series"]?.Value<bool>() == true;
            if (series != isTv) return false;

            var tree = new VoiceTree();
            if (!series) {
                foreach (JObject v in (t["videos"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()) {
                    string src = v["src"]?.ToString();
                    if (string.IsNullOrEmpty(src)) continue;
                    if (src.StartsWith("//")) src = "https:" + src;
                    // Сторінку плеєра ashdi.vip/vod розбираємо під час відтворення, пряме m3u8 — як є.
                    string file = src.Contains("ashdi", StringComparison.OrdinalIgnoreCase) && src.Contains("/vod/") ? MikaiExtractor.Marker + src : src;
                    tree.Add(v["name"]?.ToString() ?? v["origin"]?.ToString(), 1, 1, file);
                }
            } else {
                int seasons = Math.Max(1, t["seasons_count"]?.Value<int?>() ?? 1);
                for (int s = 1; s <= seasons && s <= 50; s++) {
                    var sp = await AnimeHttp.GetJsonAsync(_client, $"{host}/api/v1/titles/{id}/seasons/{s}?loader=seasonPage", referer);
                    foreach (JObject e in (sp?["episodes"]?["data"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>()) {
                        int videoId = e["primary_video"]?["id"]?.Value<int?>() ?? 0;
                        if (videoId == 0) continue;
                        tree.Add("Українська", e["season_number"]?.Value<int?>() ?? s, e["episode_number"]?.Value<int?>() ?? 0, Marker + videoId);
                    }
                }
            }

            if (tree.EpisodeCount == 0) return false;
            HarvesterDB.AddIframeUrl(tmdbId, Provider, $"{host}/titles/{id}", isTv);
            HarvesterDB.AddStream(tmdbId, title, year, isTv ? tree.ToSerialJson() : tree.ToMovieJson(), Provider, isTv);
            AppLogger.Log($"[{Provider}] ✅ Знайдено: {title} (id {id}, {tree.EpisodeCount} відео)");
            return true;
        }

        /// <summary>Під час відтворення: id відео → src.</summary>
        public static async Task<string> WatchSrcAsync(HttpClient client, string host, string videoId) {
            try {
                var j = await AnimeHttp.GetJsonAsync(client, $"{host.TrimEnd('/')}/api/v1/watch/{videoId}", host.TrimEnd('/') + "/");
                string src = j?["video"]?["src"]?.ToString();
                if (string.IsNullOrEmpty(src)) return null;
                return src.StartsWith("//") ? "https:" + src : src;
            } catch { return null; }
        }
    }
}
