using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;

namespace KMM.Harvester.SearchEngine
{
    /// <summary>Щоденне оновлення календаря серій з getshows.io (п'ять сторінок — по одній на місяць) і перевірка дубляжу.</summary>
    public static class CalendarSync
    {
        private static readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        public static Task DailyJob(CancellationToken ct) => RunAsync(ct);

        /// <summary>Повертає null або текст помилки. За помилки календар лишається попереднім.</summary>
        public static async Task<string> RunAsync(CancellationToken ct = default) {
            if (!await _lock.WaitAsync(0, ct)) return "Оновлення календаря вже виконується";
            ScanContext.MarkBackground();
            try {
                using var client = ScanHttp.CreateClient(TimeSpan.FromSeconds(40));
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "KMM.Harvester/1.0");
                var rows = (await GetShowsCalendar.FetchAsync(client, -2, 2, ct)).ToLookup(x => x.TmdbId);

                var now = DateTime.UtcNow;
                int matched = 0;
                foreach (var item in HarvesterDB.Cache.Values.Where(x => x.Type == "TV")) {
                    TvCalendar.Refresh(item, rows.Contains(item.TmdbId) ? GetShowsCalendar.ToEpisodes(rows[item.TmdbId], item) : null, now);
                    if (item.CalendarFromGetShows) matched++;
                }
                HarvesterDB.SaveToFile();
                AppLogger.Log($"[Календар] ✅ getshows.io: серіалів у календарі {rows.Count}, з них у нашій базі {matched}.");
                return null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) {
                AppLogger.Log($"[Календар] ❌ Не оновлено: {ex.Message}");
                return ex.Message;
            }
            finally { _lock.Release(); }
        }

        /// <summary>
        /// Ще раз опитує балансери, в яких серіал уже є, і позначає серії, що з'явились українською.
        /// Балансери з NOT_FOUND не чіпає, щоб щоденна перевірка не навантажувала зайві сайти.
        /// </summary>
        public static async Task<List<CalendarEpisode>> CheckDubAsync(MediaItem item) {
            var found = item.Balancers.Where(b => b.Value != "NOT_FOUND" && !string.IsNullOrWhiteSpace(b.Value)).ToDictionary(k => k.Key, v => v.Value);
            bool answered = false;
            try {
                foreach (var key in found.Keys) item.Balancers.TryRemove(key, out _);
                await BruteForcer.SearchAsync(item.TitleUa, item.OriginalTitle, item.Year, item.TmdbId, true, item.ImdbId);
            } finally {
                answered = UaEpisodes.HasPlaylist(item); // старі плейлисти прибрано вище, тож це лише свіжі
                foreach (var b in found)
                    if (!item.Balancers.TryGetValue(b.Key, out var v) || v == "NOT_FOUND" || string.IsNullOrWhiteSpace(v))
                        item.Balancers[b.Key] = b.Value; // сайт не відповів — лишаємо, що було
            }
            var now = DateTime.UtcNow;
            item.DubCheckedAt = now;
            return TvCalendar.SyncUa(item, answered, now);
        }
    }
}
