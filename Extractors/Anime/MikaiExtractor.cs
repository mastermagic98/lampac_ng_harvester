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
    /// mikai.me (API api.mikai.me) — українське аніме від студій озвучення.
    /// /v1/anime/search?name= → /v1/anime/{id}: players[] (команда озвучення) → providers[] (ASHDI, TORTUGA, MOONANIME, FENIX) → episodes[].playLink.
    /// Беремо провайдер ASHDI, а серії, яких на ньому немає, — з MOONANIME (MoonAnime.cs, без браузера).
    /// Сторінку плеєра (ashdi.vip/vod/{id} або moonanime.art/iframe/...) зберігаємо як [ASHDI_VOD]url і розбираємо під час відтворення.
    /// Кожен сезон — окремий запис; IMDb є в деталях (externalLinks.imdbId).
    /// </summary>
    public class MikaiExtractor
    {
        public const string Provider = "Mikai";
        public const string Marker = "[ASHDI_VOD]";
        private const int MaxDetails = 8;
        private readonly HttpClient _client;

        public MikaiExtractor(HttpClient client) { _client = client; }

        public async Task<bool> ExtractAsync(string domain, AnimeQuery q, long tmdbId) {
            string host = domain.TrimEnd('/');
            const string referer = "https://mikai.me/";

            var found = new Dictionary<int, JObject>();
            foreach (var text in q.SearchTexts()) {
                var root = await AnimeHttp.GetJsonAsync(_client, $"{host}/v1/anime/search?page=1&limit=24&sort=year&order=desc&name={Uri.EscapeDataString(text)}", referer);
                if (root?["result"] is JArray arr)
                    foreach (JObject item in arr.OfType<JObject>()) {
                        int id = item["id"]?.Value<int>() ?? 0;
                        if (id > 0 && !found.ContainsKey(id)) found[id] = item;
                    }
                if (found.Count > 0 && !string.IsNullOrEmpty(q.ImdbId)) break;
            }

            // Пошук не віддає IMDb: деталі тягнемо лише для кандидатів потрібного формату.
            var candidates = found.Values.Where(x => FormatFits(x, q.IsTv)).Take(MaxDetails).ToList();
            var matched = new List<(JObject item, JObject details)>();
            foreach (var c in candidates) {
                var d = (await AnimeHttp.GetJsonAsync(_client, $"{host}/v1/anime/{c["id"]}", referer))?["result"] as JObject;
                if (d == null) continue;
                if (Matches(c, d, q)) matched.Add((c, d));
            }

            if (matched.Count == 0) {
                AppLogger.Log($"[{Provider}] 🔍 Не знайдено: {q.OrigTitle ?? q.Title}");
                return false;
            }

            var tree = new VoiceTree();
            int order = 0;
            foreach (var (item, d) in matched.OrderBy(m => m.item["startDate"]?.ToString() ?? m.item["year"]?.ToString())) {
                order++;
                var names = d["details"]?["names"];
                int season = new[] { names?["name"]?.ToString(), names?["nameNative"]?.ToString(), names?["nameEnglish"]?.ToString(), d["slug"]?.ToString()?.Replace('-', ' ') }
                    .Select(n => AnimeText.SeasonFromName(n, !q.TitleEndsWithNumber)).FirstOrDefault(s => s > 0);
                if (season <= 0) season = order;

                if (!(d["players"] is JArray players)) continue;
                foreach (JObject p in players.OfType<JObject>()) {
                    string voice = p["team"]?["name"]?.ToString();
                    // Спершу Ashdi; VoiceTree не перезаписує серію, тож Moon лише доповнює те, чого на Ashdi немає.
                    foreach (string providerName in new[] { "ASHDI", "MOONANIME" }) {
                        var provider = (p["providers"] as JArray)?.OfType<JObject>().FirstOrDefault(x => string.Equals(x["name"]?.ToString(), providerName, StringComparison.OrdinalIgnoreCase));
                        if (!(provider?["episodes"] is JArray eps)) continue;
                        foreach (JObject e in eps.OfType<JObject>()) {
                            string link = e["playLink"]?.ToString();
                            if (string.IsNullOrEmpty(link)) continue;
                            if (!link.Contains("ashdi", StringComparison.OrdinalIgnoreCase) && !MoonAnime.IsMoonUrl(link)) continue;
                            tree.Add(voice, season, e["number"]?.Value<int>() ?? 0, Marker + link);
                        }
                    }
                }
            }

            if (tree.EpisodeCount == 0) {
                AppLogger.Log($"[{Provider}] ⚠️ Тайтл є, але без озвучок на плеєрах Ashdi і Moon: {q.OrigTitle ?? q.Title}");
                return false;
            }

            string title = q.Title ?? q.OrigTitle;
            HarvesterDB.AddIframeUrl(tmdbId, Provider, $"https://mikai.me/anime/{matched[0].item["id"]}-{matched[0].item["slug"]}", q.IsTv);
            HarvesterDB.AddStream(tmdbId, title, q.Year, q.IsTv ? tree.ToSerialJson() : tree.ToMovieJson(), Provider, q.IsTv);
            AppLogger.Log($"[{Provider}] ✅ Знайдено: {title} ({matched.Count} запис(ів), {tree.EpisodeCount} серій)");
            return true;
        }

        private static bool FormatFits(JObject x, bool isTv) {
            string f = (x["format"]?.ToString() ?? "").ToLowerInvariant();
            if (x["isAdult"]?.Value<bool>() == true || x["isDisabled"]?.Value<bool>() == true) return false;
            return isTv ? f != "movie" : f == "movie";
        }

        private static bool Matches(JObject item, JObject d, AnimeQuery q) {
            string imdb = d["externalLinks"]?["imdbId"]?.ToString();
            if (!string.IsNullOrEmpty(q.ImdbId) && !string.IsNullOrEmpty(imdb) && imdb.StartsWith("tt")) return imdb == q.ImdbId;

            var names = d["details"]?["names"];
            if (!q.NameMatches(names?["name"]?.ToString(), names?["nameNative"]?.ToString(), names?["nameEnglish"]?.ToString())) return false;
            int y = item["year"]?.Value<int>() ?? 0;
            return q.Year <= 0 || y <= 0 || Math.Abs(y - q.Year) <= 1;
        }
    }
}
