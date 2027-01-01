using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>Серія в календарі: вихід оригіналу (TVmaze або TMDb) і поява українською на наших сайтах.</summary>
    public class CalendarEpisode
    {
        public int S { get; set; }
        public int E { get; set; }
        public string Name { get; set; }
        /// <summary>Дата виходу оригіналу в країні показу, yyyy-MM-dd.</summary>
        public string Date { get; set; }
        /// <summary>Точний час виходу (UTC); null — відома лише дата.</summary>
        public DateTime? AirUtc { get; set; }

        /// <summary>Серія є українською хоча б на одному сайті.</summary>
        public bool Ua { get; set; }
        /// <summary>Коли harvester уперше побачив серію українською (UTC). null, якщо вона вже була до початку спостереження.</summary>
        public DateTime? UaAt { get; set; }
        /// <summary>Остання успішна перевірка сайтів, під час якої серії українською ще не було (UTC).</summary>
        public DateTime? UaMissingAt { get; set; }

        [JsonIgnore]
        public DateTime AirTime => AirUtc ?? (DateTime.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : DateTime.MaxValue);
    }

    /// <summary>
    /// Календар серій. Дати оригіналу — api.tvmaze.com (без ключа, CC BY-SA, не більше 20 запитів за 10 с),
    /// для серіалів, яких там немає, — остання й наступна серія з TMDb.
    /// Дати дубляжу ці джерела не дають, тому її визначаємо самі: за появою серії в плейлистах балансерів.
    /// </summary>
    public static class TvCalendar
    {
        /// <summary>Скільки днів після виходу оригіналу тримаємо серію в календарі.</summary>
        public const int KeepDays = 60;
        /// <summary>Скільки днів після виходу оригіналу чекаємо на дубляж.</summary>
        public const int AwaitDays = 30;

        private const string Api = "https://api.tvmaze.com";

        /// <summary>Оновлює item.Calendar. Мережеві помилки кидає назовні: календар тоді не змінюється.</summary>
        public static async Task RefreshAsync(HttpClient client, MediaItem item, CancellationToken ct) {
            int id = item.TvMazeId;
            // Серіал могли додати на TVmaze пізніше, тому «немає» (-1) щоразу перевіряємо знову.
            if (id <= 0) id = await LookupAsync(client, item, ct);
            List<CalendarEpisode> fresh = null;
            if (id > 0) {
                if (await GetAsync(client, $"{Api}/shows/{id}/episodes", ct) is JArray arr) fresh = Parse(arr);
                else id = 0; // запис на TVmaze видалено або об'єднано з іншим — наступного разу знайдемо заново
            }

            var now = DateTime.UtcNow;
            item.TvMazeId = id;
            Merge(item, fresh ?? FromTmdb(item), now);
            SyncUa(item, searched: false, now);
            item.CalendarCheckedAt = now;
        }

        /// <summary>Id серіалу на TVmaze за IMDb, далі за TheTVDB (обидва id дає TMDb). -1 — там його немає.</summary>
        private static async Task<int> LookupAsync(HttpClient client, MediaItem item, CancellationToken ct) {
            async Task<int> By(string kind, string value) {
                if (string.IsNullOrEmpty(value)) return 0;
                var show = await GetAsync(client, $"{Api}/lookup/shows?{kind}={Uri.EscapeDataString(value)}", ct);
                return show?["id"]?.Value<int?>() ?? 0;
            }
            string known = item.ImdbId != null && item.ImdbId.StartsWith("tt") ? item.ImdbId : null;
            int id = await By("imdb", known);
            if (id > 0) return id;

            var ids = await GetAsync(client, $"https://api.themoviedb.org/3/tv/{item.TmdbId}/external_ids?api_key={TvInfo.TmdbApiKey}", ct);
            string imdb = ids?["imdb_id"]?.ToString();
            if (imdb != known) id = await By("imdb", imdb);
            if (id <= 0) id = await By("thetvdb", ids?["tvdb_id"]?.ToString());
            return id > 0 ? id : -1;
        }

        /// <summary>null — 404. Інші помилки — виняток.</summary>
        private static async Task<JToken> GetAsync(HttpClient client, string url, CancellationToken ct) {
            using var res = await client.GetAsync(url, ct);
            if (res.StatusCode == HttpStatusCode.NotFound) return null;
            res.EnsureSuccessStatusCode();
            // Без автоматичного перетворення дат: airstamp розбираємо самі в UTC.
            using var reader = new JsonTextReader(new StringReader(await res.Content.ReadAsStringAsync(ct))) { DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(reader);
        }

        /// <summary>Відповідь /shows/{id}/episodes.</summary>
        public static List<CalendarEpisode> Parse(JArray arr) {
            var list = new List<CalendarEpisode>();
            foreach (var j in arr.OfType<JObject>()) {
                int s = j["season"]?.Value<int?>() ?? 0, e = j["number"]?.Value<int?>() ?? 0;
                string date = j["airdate"]?.ToString();
                if (s <= 0 || e <= 0 || string.IsNullOrEmpty(date)) continue;
                var ep = new CalendarEpisode { S = s, E = e, Name = j["name"]?.ToString(), Date = date };
                // Без airtime (стримінги) TVmaze ставить в airstamp умовний полудень — це не час виходу.
                if (!string.IsNullOrEmpty(j["airtime"]?.ToString()) &&
                    DateTimeOffset.TryParse(j["airstamp"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
                    ep.AirUtc = stamp.UtcDateTime;
                list.Add(ep);
            }
            return list;
        }

        private static List<CalendarEpisode> FromTmdb(MediaItem item) {
            var list = new List<CalendarEpisode>();
            void Add(int s, int e, DateTime? date) {
                if (s > 0 && e > 0 && date.HasValue) list.Add(new CalendarEpisode { S = s, E = e, Date = date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) });
            }
            Add(item.LastAiredSeason, item.LastAiredEpisode, item.LastAiredDate);
            Add(item.NextSeason, item.NextEpisode, item.NextEpisodeDate);
            return list;
        }

        /// <summary>Новий список серій із збереженням того, що вже відомо про дубляж.</summary>
        public static void Merge(MediaItem item, List<CalendarEpisode> fresh, DateTime now) {
            var old = new Dictionary<(int, int), CalendarEpisode>();
            foreach (var o in item.Calendar ?? new List<CalendarEpisode>()) old[(o.S, o.E)] = o;

            var list = fresh.GroupBy(x => (x.S, x.E)).Select(g => g.First()).ToList();
            // TMDb дає лише дві серії, тож попередні, які ще в межах вікна, не губимо.
            if (item.TvMazeId <= 0) {
                var have = new HashSet<(int, int)>(list.Select(x => (x.S, x.E)));
                list.AddRange(old.Values.Where(o => !have.Contains((o.S, o.E)) && o.AirTime <= now));
            }
            foreach (var ep in list)
                if (old.TryGetValue((ep.S, ep.E), out var o)) { ep.Ua = o.Ua; ep.UaAt = o.UaAt; ep.UaMissingAt = o.UaMissingAt; }

            item.Calendar = list.Where(x => x.AirTime != DateTime.MaxValue && x.AirTime >= now.AddDays(-KeepDays))
                                .OrderBy(x => x.AirTime).ThenBy(x => x.S).ThenBy(x => x.E).ToList();
        }

        // ---------- Дубляж ----------

        /// <summary>
        /// Звіряє календар із плейлистами балансерів. searched — сайти щойно опитано успішно, тож відсутність серії справжня.
        /// Дату появи ставимо, лише якщо нещодавно самі бачили, що серії ще немає; інакше вона просто «є».
        /// Повертає серії, які з'явились уперше.
        /// </summary>
        public static List<CalendarEpisode> SyncUa(MediaItem item, bool searched, DateTime now) {
            var added = new List<CalendarEpisode>();
            var calendar = item.Calendar;
            if (calendar == null || calendar.All(x => x.Ua)) return added;
            var have = UaEpisodes.Collect(item);
            foreach (var ep in calendar.Where(x => !x.Ua)) {
                if (have.Contains((ep.S, ep.E))) {
                    ep.Ua = true;
                    if (ep.UaMissingAt.HasValue && now - ep.UaMissingAt.Value <= TimeSpan.FromDays(4)) ep.UaAt = now;
                    added.Add(ep);
                } else if (searched) ep.UaMissingAt = now;
            }
            return added;
        }

        /// <summary>Серії, оригінал яких вийшов не більше AwaitDays тому, а українською ще немає.</summary>
        public static List<CalendarEpisode> Awaiting(MediaItem item, DateTime now) =>
            (item.Calendar ?? new List<CalendarEpisode>()).Where(x => !x.Ua && x.AirTime <= now && x.AirTime >= now.AddDays(-AwaitDays)).ToList();

        /// <summary>
        /// Чи пора ще раз шукати дубляж: щодня перші два тижні після виходу найновішої серії, далі раз на три дні.
        /// Серіали без плейлиста пропускаємо: для них не видно, які серії є.
        /// </summary>
        public static bool NeedsDubCheck(MediaItem item, DateTime now) {
            var awaiting = Awaiting(item, now);
            if (awaiting.Count == 0) return false;
            bool recent = awaiting.Max(x => x.AirTime) >= now.AddDays(-14);
            if (item.DubCheckedAt.HasValue && now - item.DubCheckedAt.Value < (recent ? TimeSpan.FromHours(20) : TimeSpan.FromHours(68))) return false;
            return UaEpisodes.HasPlaylist(item);
        }

        /// <summary>Типова затримка дубляжу цього серіалу в днях (медіана). null — спостережень менше двох.</summary>
        public static double? DubDelayDays(MediaItem item) {
            var lags = (item.Calendar ?? new List<CalendarEpisode>()).Where(x => x.UaAt.HasValue)
                .Select(x => Math.Max(0, (x.UaAt.Value - x.AirTime).TotalDays)).OrderBy(x => x).ToList();
            if (lags.Count < 2) return null;
            int m = lags.Count / 2;
            return lags.Count % 2 == 1 ? lags[m] : (lags[m - 1] + lags[m]) / 2;
        }
    }
}
