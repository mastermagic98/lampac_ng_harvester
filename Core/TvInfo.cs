using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Відомості про серіал з TMDb: статус, сезони, серії, остання й наступна серія.
    /// Використовують планувальник і кнопка «Оновити дані серіалів» в адмінці.
    /// </summary>
    public static class TvInfo
    {
        public const string TmdbApiKey = "4ef0d7355d9ffb5151e987764708ce96";

        /// <summary>
        /// Запитує /tv/{id} і записує дані в item. Повертає код відповіді TMDb (OK, NotFound тощо).
        /// Для NotFound позначає серіал як «Видалено з TMDb».
        /// </summary>
        public static async Task<HttpStatusCode> FetchAsync(HttpClient client, MediaItem item, CancellationToken ct) {
            string url = $"https://api.themoviedb.org/3/tv/{item.TmdbId}?api_key={TmdbApiKey}&language=uk-UA";
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) {
                if (response.StatusCode == HttpStatusCode.NotFound) {
                    item.Status = "Видалено з TMDb";
                    item.TmdbStatus = null;
                    item.TmdbCheckedAt = DateTime.Now;
                }
                return response.StatusCode;
            }
            Apply(item, JObject.Parse(await response.Content.ReadAsStringAsync(ct)));
            return HttpStatusCode.OK;
        }

        /// <summary>Записує в item відповідь TMDb /tv/{id}.</summary>
        public static void Apply(MediaItem item, JObject json) {
            string status = json["status"]?.ToString() ?? "Unknown";
            item.TmdbStatus = status;
            // Status лишається у старому форматі: планувальник за ним вибирає серіали, які ще виходять.
            item.Status = status == "Ended" ? "Завершено" : status == "Canceled" ? "Скасовано" : "Не завершено";
            item.TmdbTotalSeasons = json["number_of_seasons"]?.Value<int?>() ?? 0;
            item.TmdbTotalEpisodes = json["number_of_episodes"]?.Value<int?>() ?? 0;

            var nextEp = json["next_episode_to_air"];
            if (nextEp != null && nextEp.Type == JTokenType.Object) {
                item.NextSeason = nextEp["season_number"]?.Value<int?>() ?? 0;
                item.NextEpisode = nextEp["episode_number"]?.Value<int?>() ?? 0;
                item.NextEpisodeDate = DateTime.TryParse(nextEp["air_date"]?.ToString(), out DateTime airDate) ? airDate : null;
            } else {
                item.NextSeason = 0;
                item.NextEpisode = 0;
                item.NextEpisodeDate = null;
            }

            var lastEp = json["last_episode_to_air"];
            item.LastAiredSeason = 0; item.LastAiredEpisode = 0; item.LastAiredDate = null;
            if (lastEp != null && lastEp.Type == JTokenType.Object) {
                item.LastAiredSeason = lastEp["season_number"]?.Value<int?>() ?? 0;
                item.LastAiredEpisode = lastEp["episode_number"]?.Value<int?>() ?? 0;
                item.LastAiredDate = DateTime.TryParse(lastEp["air_date"]?.ToString(), out DateTime lastDate) ? lastDate : null;
            }

            item.NextSeasonNumber = 0;
            item.NextSeasonDate = null;
            if (json["seasons"] is JArray seasons) {
                var map = new Dictionary<int, int>();
                foreach (var s in seasons) {
                    int num = s["season_number"]?.Value<int?>() ?? 0;
                    int count = s["episode_count"]?.Value<int?>() ?? 0;
                    if (num > 0 && count > 0) map[num] = count;

                    // Найближчий сезон після останнього показаного (анонсований або вже з датою прем'єри).
                    if (num > item.LastAiredSeason && (item.NextSeasonNumber == 0 || num < item.NextSeasonNumber)) {
                        item.NextSeasonNumber = num;
                        item.NextSeasonDate = DateTime.TryParse(s["air_date"]?.ToString(), out DateTime sd) ? sd : null;
                    }
                }
                item.SeasonEpisodes = map.Count > 0 ? map : null;
            }
            // Для завершених і скасованих серіалів «наступного сезону» немає.
            if (status == "Ended" || status == "Canceled") { item.NextSeasonNumber = 0; item.NextSeasonDate = null; }

            item.TmdbCheckedAt = DateTime.Now;
        }
    }
}
