using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;

namespace KMM.Harvester.SearchEngine
{
    /// <summary>Щоденне оновлення календаря серій з TVmaze і повторна перевірка дубляжу.</summary>
    public static class CalendarSync
    {
        private static readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        /// <summary>Серіали, що виходять, нещодавно завершились або вже мають серії в календарі.</summary>
        private static bool IsRelevant(MediaItem x, DateTime now) {
            if (x.Type != "TV" || x.TmdbId <= 0 || x.Status == "Видалено з TMDb") return false;
            if (x.Calendar != null && x.Calendar.Count > 0) return true;
            bool over = x.Status == "Завершено" || x.Status == "Скасовано";
            return !over || (x.LastAiredDate.HasValue && x.LastAiredDate.Value >= now.AddDays(-TvCalendar.KeepDays));
        }

        /// <summary>Серіали з близькими серіями — щодня, решта (пауза між сезонами, немає на TVmaze) — раз на тиждень.</summary>
        private static bool IsDue(MediaItem x, DateTime now) {
            if (!x.CalendarCheckedAt.HasValue) return true;
            bool active = x.TvMazeId > 0 && x.Calendar != null && x.Calendar.Any(e => e.AirTime <= now.AddDays(14));
            return now - x.CalendarCheckedAt.Value >= (active ? TimeSpan.FromHours(20) : TimeSpan.FromDays(7));
        }

        /// <summary>Щоденна задача. Слот ScanJobs не займає: сайти з відео не зачіпає.</summary>
        public static async Task DailyJob(CancellationToken ct) {
            if (!await _lock.WaitAsync(0, ct)) return;
            ScanContext.MarkBackground();
            int done = 0, failed = 0, missing = 0;
            try {
                var now = DateTime.UtcNow;
                var items = HarvesterDB.Cache.Values.Where(x => IsRelevant(x, now) && IsDue(x, now))
                    .OrderBy(x => x.CalendarCheckedAt ?? DateTime.MinValue).ToList();
                if (items.Count == 0) return;
                AppLogger.Log($"[Календар] ⏳ Дати серій з TVmaze: {items.Count} серіалів.");

                using var client = ScanHttp.CreateClient();
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "KMM.Harvester/1.0");
                foreach (var item in items) {
                    ct.ThrowIfCancellationRequested();
                    try {
                        await TvCalendar.RefreshAsync(client, item, ct);
                        if (item.TvMazeId < 0) missing++;
                    }
                    catch (HostCooldownException ex) { AppLogger.Log($"[Календар] 🐢 {ex.Message}. Решту оновимо пізніше."); break; }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { failed++; AppLogger.Log($"[Календар] ⚠️ {item.TitleUa}: {ex.Message}"); }
                    if (++done % 50 == 0) HarvesterDB.SaveToFile();
                }
                AppLogger.Log($"[Календар] ✅ Оновлено: {done - failed} з {items.Count}, немає на TVmaze: {missing}, з помилкою: {failed}.");
            }
            catch (OperationCanceledException) { AppLogger.Log("[Календар] 🛑 Оновлення зупинено."); }
            finally {
                if (done > 0) HarvesterDB.SaveToFile();
                _lock.Release();
            }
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
