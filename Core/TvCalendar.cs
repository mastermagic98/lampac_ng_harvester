using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;

namespace KMM.Harvester.Core
{
    /// <summary>Серія в календарі: вихід оригіналу (getshows.io або TMDb) і поява українською на наших сайтах.</summary>
    public class CalendarEpisode
    {
        public int S { get; set; }
        public int E { get; set; }
        /// <summary>Позначка getshows.io: «Новий серіал», «Прем'єра сезону», «Фінал сезону».</summary>
        public string Mark { get; set; }
        /// <summary>Дата виходу оригіналу в країні показу, yyyy-MM-dd.</summary>
        public string Date { get; set; }

        /// <summary>Серія є українською хоча б на одному сайті.</summary>
        public bool Ua { get; set; }
        /// <summary>Коли harvester уперше побачив серію українською (UTC). null, якщо вона вже була до початку спостереження.</summary>
        public DateTime? UaAt { get; set; }
        /// <summary>Остання успішна перевірка сайтів, під час якої серії українською ще не було (UTC).</summary>
        public DateTime? UaMissingAt { get; set; }

        [JsonIgnore]
        public DateTime AirTime => DateTime.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : DateTime.MaxValue;
    }

    /// <summary>
    /// Календар серій. Дати оригіналу — getshows.io (див. GetShowsCalendar), для серіалів, яких там немає, —
    /// остання й наступна серія з TMDb.
    /// Дати дубляжу ці джерела не дають, тому її визначаємо самі: за появою серії в плейлистах балансерів.
    /// </summary>
    public static class TvCalendar
    {
        /// <summary>Скільки днів після виходу оригіналу тримаємо серію в календарі.</summary>
        public const int KeepDays = 60;
        /// <summary>Скільки днів після виходу оригіналу чекаємо на дубляж.</summary>
        public const int AwaitDays = 30;

        /// <summary>Оновлює item.Calendar. fresh — серії з getshows.io; null — там серіалу немає, беремо дані TMDb з бази.</summary>
        public static void Refresh(MediaItem item, List<CalendarEpisode> fresh, DateTime now) {
            item.CalendarFromGetShows = fresh != null && fresh.Count > 0;
            Merge(item, item.CalendarFromGetShows ? fresh : FromTmdb(item), now);
            SyncUa(item, searched: false, now);
            item.CalendarCheckedAt = now;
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
            if (!item.CalendarFromGetShows) {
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
