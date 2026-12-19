using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors.Anime
{
    /// <summary>
    /// animeon.club — українське аніме. API: /api/anime/search?text= (кожен сезон — окремий запис зі своїм imdbId і номером season),
    /// /api/player/{id}/translations (озвучки і плеєри), /api/player/{id}/episodes, /api/player/{episodeId}/episode → ashdi.vip/vod.
    /// Беремо плеєр Ashdi, а серії, яких на ньому немає, — з плеєра Moon (moonanime.art, MoonAnime.cs).
    /// Посилання на серію зберігається як [ANIMEON_EP]{episodeId} і розбирається під час відтворення.
    /// </summary>
    public class AnimeOnExtractor
    {
        public const string Provider = "AnimeON";
        public const string Marker = "[ANIMEON_EP]";
        private readonly HttpClient _client;

        public AnimeOnExtractor(HttpClient client) { _client = client; }

        public async Task<bool> ExtractAsync(string domain, AnimeQuery q, long tmdbId) {
            string host = domain.TrimEnd('/');
            string referer = host + "/";

            // 1. Пошук: усі записи (сезони) цього тайтлу.
            var found = new Dictionary<int, JObject>();
            foreach (var text in q.SearchTexts()) {
                var root = await AnimeHttp.GetJsonAsync(_client, $"{host}/api/anime/search?text={Uri.EscapeDataString(text)}", referer);
                if (root?["result"] is JArray arr)
                    foreach (JObject item in arr.OfType<JObject>()) {
                        int id = item["id"]?.Value<int>() ?? 0;
                        if (id > 0 && !found.ContainsKey(id)) found[id] = item;
                    }
                if (!string.IsNullOrEmpty(q.ImdbId) && found.Values.Any(x => ImdbOf(x) == q.ImdbId)) break;
            }

            var matched = found.Values.Where(x => Matches(x, q)).ToList();
            if (matched.Count == 0) {
                AppLogger.Log($"[{Provider}] 🔍 Не знайдено: {q.OrigTitle ?? q.Title}");
                return false;
            }

            // 2. Озвучки з плеєром Ashdi → серії.
            var tree = new VoiceTree();
            int seasonFallback = 0;
            foreach (var item in matched.OrderBy(x => x["season"]?.Type == JTokenType.Integer ? x["season"].Value<int>() : 99).ThenBy(x => x["releaseDate"]?.ToString())) {
                int animeId = item["id"].Value<int>();
                seasonFallback++;
                int season = item["season"]?.Type == JTokenType.Integer ? item["season"].Value<int>() : 0;
                if (season <= 0) season = AnimeText.SeasonFromName(item["titleUa"]?.ToString(), !q.TitleEndsWithNumber) is int s1 && s1 > 0 ? s1 : seasonFallback;

                var tr = await AnimeHttp.GetJsonAsync(_client, $"{host}/api/player/{animeId}/translations", referer);
                if (!(tr?["translations"] is JArray translations)) continue;

                foreach (JObject t in translations.OfType<JObject>()) {
                    if (t["translation"]?["isSub"]?.Value<bool>() == true) continue; // лише озвучення, без субтитрів
                    int translationId = t["translation"]?["id"]?.Value<int>() ?? 0;
                    string voice = t["translation"]?["name"]?.ToString();
                    if (translationId == 0) continue;

                    // Спершу Ashdi; VoiceTree не перезаписує серію, тож Moon лише доповнює те, чого на Ashdi немає.
                    foreach (string playerName in new[] { "Ashdi", "Moon" }) {
                        var player = (t["player"] as JArray)?.OfType<JObject>().FirstOrDefault(p => string.Equals(p["name"]?.ToString(), playerName, StringComparison.OrdinalIgnoreCase));
                        int playerId = player?["id"]?.Value<int>() ?? 0;
                        if (playerId == 0) continue;

                        var ep = await AnimeHttp.GetJsonAsync(_client, $"{host}/api/player/{animeId}/episodes?take=500&skip=-1&playerId={playerId}&translationId={translationId}", referer);
                        if (!(ep?["episodes"] is JArray eps)) continue;
                        foreach (JObject e in eps.OfType<JObject>()) {
                            int epId = e["id"]?.Value<int>() ?? 0;
                            int num = e["episode"]?.Value<int>() ?? 0;
                            if (epId > 0) tree.Add(voice, season, num, Marker + epId);
                        }
                    }
                }
            }

            if (tree.EpisodeCount == 0) {
                AppLogger.Log($"[{Provider}] ⚠️ Тайтл є, але без озвучок на плеєрах Ashdi і Moon: {q.OrigTitle ?? q.Title}");
                return false;
            }

            string title = q.Title ?? q.OrigTitle;
            HarvesterDB.AddIframeUrl(tmdbId, Provider, $"{host}/anime/{matched[0]["slug"]}", q.IsTv);
            HarvesterDB.AddStream(tmdbId, title, q.Year, q.IsTv ? tree.ToSerialJson() : tree.ToMovieJson(), Provider, q.IsTv);
            AppLogger.Log($"[{Provider}] ✅ Знайдено: {title} ({matched.Count} запис(ів), {tree.EpisodeCount} серій)");
            return true;
        }

        private static string ImdbOf(JObject x) {
            string id = x["imdbId"]?.ToString();
            return string.IsNullOrEmpty(id) ? null : (id.StartsWith("tt") ? id : null);
        }

        private static bool Matches(JObject x, AnimeQuery q) {
            string type = x["type"]?.ToString() ?? "";
            bool isMovie = type.Equals("movie", StringComparison.OrdinalIgnoreCase);
            if (q.IsTv == isMovie) return false;

            string imdb = ImdbOf(x);
            if (!string.IsNullOrEmpty(q.ImdbId) && imdb != null) return imdb == q.ImdbId;

            // Без IMDb: назва і рік (для серіалу — лише перший сезон, далі сезони підтягує збіг за IMDb).
            if (!q.NameMatches(x["titleUa"]?.ToString(), x["titleEn"]?.ToString())) return false;
            int.TryParse(x["releaseDate"]?.ToString(), out int y);
            return q.Year <= 0 || y <= 0 || Math.Abs(y - q.Year) <= 1;
        }

        /// <summary>Під час відтворення: id серії → сторінка ashdi.vip/vod або moonanime.art/iframe.</summary>
        public static async Task<string> EpisodeVodUrlAsync(HttpClient client, string host, string episodeId) {
            try {
                var j = await AnimeHttp.GetJsonAsync(client, $"{host.TrimEnd('/')}/api/player/{episodeId}/episode", host.TrimEnd('/') + "/");
                string url = j?["videoUrl"]?.ToString();
                return !string.IsNullOrEmpty(url) && (url.Contains("ashdi", StringComparison.OrdinalIgnoreCase) || MoonAnime.IsMoonUrl(url)) ? url : null;
            } catch { return null; }
        }
    }
}
