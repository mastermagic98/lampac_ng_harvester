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
        private static CancellationTokenSource _cts;
        public static bool IsRunning => _lock.CurrentCount == 0;
        public static int Done { get; private set; }
        public static int Total { get; private set; }
        public static string LastError { get; private set; }

        public static Task DailyJob(CancellationToken ct) => RunAsync(false, ct);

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

        /// <summary>force — усі серіали, що виходять, а не лише ті, яким пора. Слот ScanJobs не займає: сайти з відео не зачіпає.</summary>
        public static async Task RunAsync(bool force, CancellationToken outer = default) {
            if (!await _lock.WaitAsync(0, outer)) return;
            ScanContext.MarkBackground();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            _cts = cts;
            LastError = null; Done = 0; Total = 0;
            int failed = 0, missing = 0;
            try {
                var now = DateTime.UtcNow;
                var items = HarvesterDB.Cache.Values.Where(x => IsRelevant(x, now) && (force || IsDue(x, now)))
                    .OrderBy(x => x.CalendarCheckedAt ?? DateTime.MinValue).ToList();
                Total = items.Count;
                if (items.Count == 0) return;
                AppLogger.Log($"[Календар] ⏳ Дати серій з TVmaze: {items.Count} серіалів.");

                using var client = ScanHttp.CreateClient();
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "KMM.Harvester/1.0");
                foreach (var item in items) {
                    cts.Token.ThrowIfCancellationRequested();
                    try {
                        await TvCalendar.RefreshAsync(client, item, cts.Token);
                        if (item.TvMazeId < 0) missing++;
                    }
                    catch (HostCooldownException ex) { LastError = ex.Message; AppLogger.Log($"[Календар] 🐢 {ex.Message}. Решту оновимо пізніше."); break; }
                    catch (Exception ex) when (!cts.Token.IsCancellationRequested) { failed++; LastError = $"{item.TitleUa}: {ex.Message}"; }
                    if (++Done % 50 == 0) HarvesterDB.SaveToFile();
                }
                AppLogger.Log($"[Календар] ✅ Оновлено: {Done - failed} з {Total}, немає на TVmaze: {missing}, з помилкою: {failed}.");
            }
            catch (OperationCanceledException) { AppLogger.Log("[Календар] 🛑 Оновлення зупинено."); }
            finally {
                if (Done > 0) HarvesterDB.SaveToFile();
                _cts = null;
                _lock.Release();
            }
        }

        public static void Stop() { try { _cts?.Cancel(); } catch (ObjectDisposedException) { } }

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
