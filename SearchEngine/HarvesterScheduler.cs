using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.SearchEngine
{
    public class CsvItem {
        public string KinobazaId { get; set; }
        public long TmdbId { get; set; }
        public string ImdbId { get; set; }
        public string TitleUa { get; set; }
        public string TitleEn { get; set; }
        public int Year { get; set; }
        public string ContentType { get; set; } // "auto", "movie", "tv"
        public DateTime AddedAt { get; set; }
        public DateTime? LastScanAt { get; set; }
        public bool IsProcessed { get; set; }
    }

    public static class HarvesterScheduler
    {
        private static readonly string TmdbApiKey = "4ef0d7355d9ffb5151e987764708ce96";
        private static readonly string CsvBaseFilePath = "database/Harvester/harvester_csv_base.json";
        private static readonly object _csvLock = new object();
        private static List<CsvItem> _csvBase = new List<CsvItem>();

        private static CancellationTokenSource _schedulerCts;
        public static DateTime? LastSchedulerRun { get; private set; }
        public static int LastSchedulerUpdatedCount { get; private set; }
        public static List<string> LastSchedulerUpdatedItems { get; private set; } = new List<string>();
        public static int LastSchedulerErrors { get; private set; }
        public static List<string> LastSchedulerErrorDetails { get; private set; } = new List<string>();
        public static bool IsSchedulerChecking { get; private set; }

        private static CancellationTokenSource _crawlerCts;
        public static DateTime? LastCrawlerRun { get; private set; }
        public static int LastCrawlerAddedCount { get; private set; }
        public static List<string> LastCrawlerAddedItems { get; private set; } = new List<string>();
        public static int LastCrawlerErrors { get; private set; }
        public static List<string> LastCrawlerErrorDetails { get; private set; } = new List<string>();
        public static bool IsCrawlerRunning { get; private set; }

        private static CancellationTokenSource _bgWorkerCts;
        private static bool _isBgWorkerRunning = false;

        // Запис черги CSV на диск не частіше, ніж раз на CsvSaveEvery (файл може бути великим).
        private static DateTime _lastCsvSave = DateTime.MinValue;
        private static bool _csvDirty;
        private static readonly TimeSpan CsvSaveEvery = TimeSpan.FromSeconds(15);

        private static readonly string StateFilePath = "database/Harvester/scheduler_state.json";

        private class SchedulerState {
            public DateTime? LastCheckRun { get; set; }
            public DateTime? LastDailyRun { get; set; }
        }

        /// <summary>
        /// Додаткові щоденні задачі (наприклад, інкрементальна синхронізація з Кінобазою). Фоновий цикл викликає їх
        /// раз на добу, коли не йде інша важка задача. Задача сама бере слот через ScanJobs.TryBegin і HTTP через ScanHttp.
        /// </summary>
        public static readonly List<Func<CancellationToken, Task>> ExtraDailyJobs = new List<Func<CancellationToken, Task>>();

        static HarvesterScheduler() {
            LoadCsvBase();
        }

        public static void SetCrawlerRunning(bool state) {
            IsCrawlerRunning = state;
        }

        private static void LoadCsvBase() {
            lock (_csvLock) {
                if (File.Exists(CsvBaseFilePath)) {
                    try {
                        _csvBase = JsonConvert.DeserializeObject<List<CsvItem>>(File.ReadAllText(CsvBaseFilePath)) ?? new List<CsvItem>();
                    } catch { _csvBase = new List<CsvItem>(); }
                }
            }
        }

        /// <summary>Записати чергу CSV. Без force — не частіше, ніж раз на 15 с (інакше лише позначка "є зміни").</summary>
        private static void SaveCsvBase(bool force = false) {
            lock (_csvLock) {
                _csvDirty = true;
                if (!force && DateTime.Now - _lastCsvSave < CsvSaveEvery) return;
                try {
                    string tmp = CsvBaseFilePath + ".tmp";
                    using (var sw = new StreamWriter(tmp))
                    using (var jw = new JsonTextWriter(sw))
                        JsonSerializer.CreateDefault().Serialize(jw, _csvBase);
                    File.Move(tmp, CsvBaseFilePath, true);
                    _csvDirty = false;
                    _lastCsvSave = DateTime.Now;
                } catch { }
            }
        }

        private static void FlushCsvBase() {
            lock (_csvLock) { if (_csvDirty) SaveCsvBase(force: true); }
        }

        /// <summary>
        /// Додати записи в чергу CSV (наприклад, із синхронізації з Кінобазою). Дублікати (TmdbId + ContentType) пропускаються.
        /// Повертає кількість доданих.
        /// </summary>
        public static int EnqueueCsvItems(IEnumerable<CsvItem> items) {
            if (items == null) return 0;
            int added = 0;
            lock (_csvLock) {
                var existing = new HashSet<string>(_csvBase.Select(x => x.TmdbId + "|" + x.ContentType));
                foreach (var it in items) {
                    if (it == null || it.TmdbId <= 0) continue;
                    if (string.IsNullOrEmpty(it.ContentType)) it.ContentType = "auto";
                    if (!existing.Add(it.TmdbId + "|" + it.ContentType)) continue;
                    if (it.AddedAt == default) it.AddedAt = DateTime.Now;
                    _csvBase.Add(it);
                    added++;
                }
                if (added > 0) SaveCsvBase(force: true);
            }
            return added;
        }

        private static SchedulerState LoadState() {
            try {
                if (File.Exists(StateFilePath)) return JsonConvert.DeserializeObject<SchedulerState>(File.ReadAllText(StateFilePath)) ?? new SchedulerState();
            } catch { }
            return new SchedulerState();
        }

        private static void SaveState(SchedulerState st) {
            try { File.WriteAllText(StateFilePath, JsonConvert.SerializeObject(st, Formatting.Indented)); } catch { }
        }

        private static bool InQuietHours() {
            var hours = ScanPolicy.Current.QuietHours;
            return hours == null || hours.Count == 0 || hours.Contains(DateTime.Now.Hour);
        }

        public static int GetQueueCount() {
            lock (_csvLock) { return _csvBase.Count(x => !x.IsProcessed); }
        }

        public static List<CsvItem> GetCsvBase() {
            lock (_csvLock) { return _csvBase.ToList(); }
        }

        public static void ClearCsvBase() {
            lock (_csvLock) {
                _csvBase.Clear();
                SaveCsvBase(force: true);
            }
            AppLogger.Log("[CSV Base] 🗑️ Базу CSV успішно очищено.");
        }

        public static void ClearCsvBaseSelected(List<long> ids) {
            if (ids == null || ids.Count == 0) return;
            lock (_csvLock) {
                _csvBase.RemoveAll(x => ids.Contains(x.TmdbId));
                SaveCsvBase(force: true);
            }
            AppLogger.Log($"[CSV Base] 🗑️ Видалено {ids.Count} вибраних записів з черги.");
        }

        public static void UpdateCsvItemScanDate(long tmdbId) {
            lock (_csvLock) {
                var item = _csvBase.FirstOrDefault(x => x.TmdbId == tmdbId);
                if (item != null) {
                    item.LastScanAt = DateTime.Now;
                    item.IsProcessed = true;
                    SaveCsvBase(force: true);
                }
            }
        }

        /// <summary>
        /// Фоновий цикл. Прокидається раз на 30 хв і вирішує, чи пора щось робити:
        ///  - резервна копія раз на 7 днів;
        ///  - черга CSV — партіями по csv_batch_size, щоб не тримати сайти під навантаженням добу поспіль;
        ///  - перевірка бази раз на scheduler_interval_hours (час останнього запуску зберігається у файл,
        ///    тому перезапуск контейнера більше не запускає повне сканування одразу).
        /// Якщо зараз іде інша важка задача (ручний обхід, масове оновлення), цей прохід пропускається.
        /// </summary>
        public static void StartBackgroundWorker() {
            if (_isBgWorkerRunning) return;
            _isBgWorkerRunning = true;
            _bgWorkerCts = new CancellationTokenSource();
            var token = _bgWorkerCts.Token;

            Task.Run(async () => {
                ScanContext.MarkBackground();
                try {
                    await Task.Delay(TimeSpan.FromMinutes(5), token);
                    AppLogger.Log("[Scheduler] 🟢 Фоновий процес Планувальника запущено.");

                    while (!token.IsCancellationRequested) {
                        try {
                            var lastBackup = HarvesterDB.GetLastBackupDate();
                            if (lastBackup == null || (DateTime.Now - lastBackup.Value).TotalDays >= 7) {
                                AppLogger.Log("[Scheduler] 🔄 Розпочато щотижневе резервне копіювання...");
                                if (HarvesterDB.BackupDatabases()) {
                                    AppLogger.Clear();
                                    AppLogger.Log("[Scheduler] 🧹 Логи успішно очищено за розкладом.");
                                }
                            }
                        } catch { }

                        if (InQuietHours()) {
                            try {
                                var daily = LoadState();
                                if (ExtraDailyJobs.Count > 0 && ScanJobs.Current == null && (daily.LastDailyRun == null || DateTime.Now - daily.LastDailyRun.Value >= TimeSpan.FromHours(24))) {
                                    daily.LastDailyRun = DateTime.Now;
                                    SaveState(daily);
                                    foreach (var extra in ExtraDailyJobs.ToList()) {
                                        try { await extra(token); }
                                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                                        catch (Exception ex) { AppLogger.Log($"[Scheduler] ⚠️ Щоденна задача: {ex.Message}"); }
                                    }
                                }

                                if (!IsCrawlerRunning && ScanJobs.Current == null && GetQueueCount() > 0) {
                                    AppLogger.Log("[Scheduler] 🔄 Обробка черги CSV (партія)...");
                                    await ProcessCsvBaseAsync(null, null, Math.Max(1, ScanPolicy.Current.CsvBatchSize));
                                }

                                var st = LoadState();
                                var interval = TimeSpan.FromHours(Math.Max(1, ScanPolicy.Current.SchedulerIntervalHours));
                                if (!IsSchedulerChecking && ScanJobs.Current == null && (st.LastCheckRun == null || DateTime.Now - st.LastCheckRun.Value >= interval)) {
                                    await RunCheckAsync();
                                }
                            }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                            catch (Exception ex) { AppLogger.Log($"[Scheduler] ⚠️ Помилка: {ex.Message}"); }
                        }

                        await Task.Delay(TimeSpan.FromMinutes(30), token);
                    }
                }
                catch (OperationCanceledException) { }
            }, token);
        }

        public static void StopBackgroundWorker() {
            if (!_isBgWorkerRunning) return;
            _bgWorkerCts?.Cancel();
            StopManualCheck();
            StopCrawler();
            _isBgWorkerRunning = false;
            AppLogger.Log("[Scheduler] 🔴 Планувальник зупинено.");
        }

        public static void StopManualCheck() {
            if (IsSchedulerChecking && _schedulerCts != null) {
                _schedulerCts.Cancel();
                AppLogger.Log("[Scheduler] 🛑 Оновлення зупинено користувачем.");
            }
        }

        public static void StopCrawler() {
            if (IsCrawlerRunning && _crawlerCts != null) {
                _crawlerCts.Cancel();
                // IsCrawlerRunning скидається у finally задачі, коли вона справді завершиться,
                // інакше новий запуск міг стартувати поверх ще живого старого.
                AppLogger.Log("[Crawler] 🛑 Сканування зупинено користувачем.");
            }
        }

        public static async Task RunCheckAsync() {
            if (IsSchedulerChecking) return;
            using var job = ScanJobs.TryBegin("Планувальник: оновлення бази");
            if (job == null) {
                AppLogger.Log($"[Scheduler] ⏸️ Пропуск: зараз виконується \"{ScanJobs.Current}\".");
                return;
            }

            _schedulerCts = new CancellationTokenSource();
            IsSchedulerChecking = true;
            LastSchedulerUpdatedCount = 0;
            LastSchedulerErrors = 0;
            LastSchedulerUpdatedItems.Clear();
            LastSchedulerErrorDetails.Clear();

            try {
                HarvesterConfig.Load();

                var activeSites = new List<(string b, string u)>();
                foreach(var b in HarvesterConfig.Sites) {
                    if (b.Key.Equals("vidsrcme", StringComparison.OrdinalIgnoreCase) ||
                        b.Key.Equals("primesrc", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    
                    if (b.Value.ContainsKey("enable_balancer") && !b.Value["enable_balancer"]) {
                        continue; // Балансер вимкнено повністю
                    }

                    foreach(var site in b.Value) {
                        if (site.Key != "enable_balancer" && site.Value) {
                            activeSites.Add((b.Key, site.Key));
                        }
                    }
                }

                if (activeSites.Count > 0) {
                    AppLogger.Log($"[Scheduler] 🌐 Перевірка доступності {activeSites.Count} активних сайтів...");
                    bool anyWorking = false;
                    var groupedSites = activeSites.GroupBy(x => x.b).ToList();

                    foreach(var group in groupedSites) {
                        if (_schedulerCts.Token.IsCancellationRequested) break;
                        string balancerName = group.Key;
                        bool balancerWorking = false;

                        foreach(var site in group) {
                            if (_schedulerCts.Token.IsCancellationRequested) break;
                            bool working = await KMM.Harvester.Controllers.TestTitlesManager.IsBalancerWorkingAsync(balancerName, site.u);
                            if (working) { 
                                balancerWorking = true; 
                                anyWorking = true; 
                                AppLogger.Log($"[Scheduler] ✅ Балансер {balancerName} (сайт {site.u}) доступний."); 
                                break; 
                            }
                            else { 
                                AppLogger.Log($"[Scheduler] ❌ Балансер {balancerName} (сайт {site.u}) НЕ доступний."); 
                            }
                        }

                        if (!balancerWorking) AppLogger.Log($"[Scheduler] ⚠️ Увага: Всі сайти балансера {balancerName} недоступні.");
                    }

                    if (!anyWorking && !_schedulerCts.Token.IsCancellationRequested) {
                        AppLogger.Log("[Scheduler] 🛑 Всі увімкнені сайти недоступні. Оновлення бази скасовано.");
                        return;
                    }
                } else {
                    AppLogger.Log("[Scheduler] 🛑 В налаштуваннях не увімкнено жодного сайту.");
                    return;
                }

                AppLogger.Log("[Scheduler] ⏱️ Починаємо перевірку бази (серіали та фільми)...");
                // Лише увімкнені балансери з хоча б одним увімкненим сайтом. Раніше рахувались усі ключі config.json
                // (разом з вимкненими й віртуальними), тож майже кожен фільм вважався "неповним" і перешукувався щомісяця.
                var activeBalancers = HarvesterConfig.Sites
                    .Where(b => !(b.Value.TryGetValue("enable_balancer", out bool en) && !en))
                    .Where(b => b.Value.Any(x => HarvesterDomains.IsSiteKey(x.Key) && x.Value))
                    .Where(b => !b.Key.Equals("UAkinoTV", StringComparison.OrdinalIgnoreCase))
                    .Select(b => b.Key).ToList();
                var now = DateTime.Now;

                var itemsToUpdate = HarvesterDB.Cache.Values.Where(x => {
                    if (x.Type == "TV") {
                        return string.IsNullOrEmpty(x.Status) || x.Status.Contains("Returning") || x.Status.Contains("Не завершено");
                    } else {
                        int foundCount = x.Balancers.Count(b => b.Value != "NOT_FOUND" && activeBalancers.Contains(b.Key));
                        if (foundCount == 0 && (now - x.UpdatedAt).TotalDays >= 7) return true;
                        if (foundCount > 0 && foundCount < activeBalancers.Count && (now - x.UpdatedAt).TotalDays >= 30) return true;
                        return false;
                    }
                })
                // TV, у яких наступна серія ще не вийшла, не потребують запиту до TMDb.
                .Where(x => !(x.Type == "TV" && x.NextEpisodeDate.HasValue && now < x.NextEpisodeDate.Value.AddDays(1)))
                .OrderBy(x => x.UpdatedAt)
                .ToList();

                int maxItems = Math.Max(1, ScanPolicy.Current.SchedulerMaxItems);
                if (itemsToUpdate.Count > maxItems) {
                    AppLogger.Log($"[Scheduler] ℹ️ Потребують оновлення {itemsToUpdate.Count}, за цей запуск беремо {maxItems} найстаріших (решта — наступного разу).");
                    itemsToUpdate = itemsToUpdate.Take(maxItems).ToList();
                }

                // Оригінал серії вже вийшов, а українською її ще не було: дубляж зазвичай запізнюється,
                // тому такі серіали перевіряємо повторно, не чекаючи на наступну серію.
                var utcNow = DateTime.UtcNow;
                var awaitingDub = HarvesterDB.Cache.Values.Where(x => x.Type == "TV" && TvCalendar.NeedsDubCheck(x, utcNow))
                    .OrderBy(x => x.DubCheckedAt ?? DateTime.MinValue).Take(maxItems).ToList();

                if (itemsToUpdate.Count == 0 && awaitingDub.Count == 0) {
                    AppLogger.Log("[Scheduler] ℹ️ Немає контенту, що потребує оновлення.");
                    return;
                }

                using var client = ScanHttp.CreateClient();
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                // Базу пишемо на диск пачками, а не після кожного серіалу.
                int dirty = 0;
                void MarkDirty() { if (++dirty >= 25) { HarvesterDB.SaveToFile(); dirty = 0; } }

                foreach (var item in itemsToUpdate) {
                    if (_schedulerCts.Token.IsCancellationRequested) break;

                    try {
                        if (item.Type == "TV") {
                            if (item.NextEpisodeDate.HasValue && now < item.NextEpisodeDate.Value.AddDays(1)) continue;

                            var code = await TvInfo.FetchAsync(client, item, _schedulerCts.Token);
                            if (code != HttpStatusCode.OK) {
                                LastSchedulerErrors++;
                                LastSchedulerErrorDetails.Add($"TMDb API Error: {code} для ID {item.TmdbId}");

                                if (code == HttpStatusCode.NotFound) {
                                    MarkDirty();
                                    LastSchedulerErrorDetails.Add($"[АВТОФІКС] Серіал {item.TmdbId} позначено як 'Видалено з TMDb'.");
                                }
                                continue;
                            }

                            if (item.LastAiredSeason > 0) {
                                int lastS = item.LastAiredSeason;
                                int lastE = item.LastAiredEpisode;

                                if (lastS > item.ParsedMaxSeason || (lastS == item.ParsedMaxSeason && lastE > item.ParsedMaxEpisode)) {
                                    AppLogger.Log($"[Scheduler] 🆕 Вийшла нова серія для '{item.TitleUa}' (S{lastS}E{lastE})! Оновлюємо...");

                                    var existingBalancers = item.Balancers.Where(b => b.Value != "NOT_FOUND").ToDictionary(k => k.Key, v => v.Value);
                                    item.Balancers.Clear();

                                    await BruteForcer.SearchAsync(item.TitleUa, item.OriginalTitle, item.Year, item.TmdbId, true, item.ImdbId);

                                    var finalItem = HarvesterDB.GetEntry(item.TmdbId, true);
                                    if (finalItem != null) {
                                        finalItem.ParsedMaxSeason = lastS;
                                        finalItem.ParsedMaxEpisode = lastE;
                                        // До повернення старих даних: чи віддав хоч один сайт свіжий список серій (інакше відсутність нової нічого не означає).
                                        bool answered = UaEpisodes.HasPlaylist(finalItem);
                                        foreach (var eb in existingBalancers) {
                                            if (!finalItem.Balancers.ContainsKey(eb.Key) || finalItem.Balancers[eb.Key] == "NOT_FOUND") {
                                                finalItem.Balancers[eb.Key] = eb.Value;
                                            }
                                        }
                                        finalItem.UpdatedAt = DateTime.Now;
                                        finalItem.DubCheckedAt = DateTime.UtcNow;
                                        TvCalendar.SyncUa(finalItem, searched: answered, DateTime.UtcNow);
                                        HarvesterDB.SaveToFile();
                                    }

                                    LastSchedulerUpdatedCount++;
                                    LastSchedulerUpdatedItems.Add($"{item.TitleUa} (S{lastS}E{lastE})");
                                    await ScanJobs.PaceAsync(_schedulerCts.Token);
                                } else { MarkDirty(); }
                            } else { MarkDirty(); }
                        }
                        else {
                            AppLogger.Log($"[Scheduler] 🔄 Повторний пошук фільму '{item.TitleUa}' ({item.Year})...");
                            var existingBalancers = item.Balancers.Where(b => b.Value != "NOT_FOUND").ToDictionary(k => k.Key, v => v.Value);
                            item.Balancers.Clear();

                            await BruteForcer.SearchAsync(item.TitleUa, item.OriginalTitle, item.Year, item.TmdbId, false, item.ImdbId);

                            var finalItem = HarvesterDB.GetEntry(item.TmdbId, false);
                            if (finalItem != null) {
                                foreach (var eb in existingBalancers) {
                                    if (!finalItem.Balancers.ContainsKey(eb.Key) || finalItem.Balancers[eb.Key] == "NOT_FOUND") {
                                        finalItem.Balancers[eb.Key] = eb.Value;
                                    }
                                }
                                finalItem.UpdatedAt = DateTime.Now;
                                HarvesterDB.SaveToFile();
                            }

                            LastSchedulerUpdatedCount++;
                            LastSchedulerUpdatedItems.Add($"{item.TitleUa} (Фільм)");
                            await ScanJobs.PaceAsync(_schedulerCts.Token);
                        }
                    }
                    catch (OperationCanceledException) when (_schedulerCts.Token.IsCancellationRequested) { break; }
                    catch (Exception ex) {
                        LastSchedulerErrors++;
                        LastSchedulerErrorDetails.Add($"[ID: {item.TmdbId}] {ex.Message}");
                        AppLogger.Log($"[Scheduler] Помилка обробки {item.TmdbId}: {ex.Message}");
                    }
                }

                if (dirty > 0) HarvesterDB.SaveToFile();

                if (awaitingDub.Count > 0) AppLogger.Log($"[Scheduler] 🎙️ Чекаємо на дубляж: перевіряємо {awaitingDub.Count} серіалів...");
                foreach (var item in awaitingDub) {
                    if (_schedulerCts.Token.IsCancellationRequested) break;
                    try {
                        // Міг оновитись щойно, у циклі вище.
                        if (!TvCalendar.NeedsDubCheck(item, DateTime.UtcNow)) continue;
                        var appeared = await CalendarSync.CheckDubAsync(item);
                        HarvesterDB.SaveToFile();
                        if (appeared.Count > 0) {
                            string eps = string.Join(", ", appeared.Select(x => $"S{x.S}E{x.E}"));
                            AppLogger.Log($"[Scheduler] 🇺🇦 '{item.TitleUa}': з'явилось українською {eps}.");
                            LastSchedulerUpdatedCount++;
                            LastSchedulerUpdatedItems.Add($"{item.TitleUa} (українською {eps})");
                        }
                        await ScanJobs.PaceAsync(_schedulerCts.Token);
                    }
                    catch (OperationCanceledException) when (_schedulerCts.Token.IsCancellationRequested) { break; }
                    catch (Exception ex) {
                        LastSchedulerErrors++;
                        LastSchedulerErrorDetails.Add($"[ID: {item.TmdbId}] {ex.Message}");
                    }
                }

                if (!_schedulerCts.Token.IsCancellationRequested) {
                    AppLogger.Log($"[Scheduler] 🏁 Перевірку всіх незавершених серіалів та фільмів завершено.");
                    AppLogger.Log($"[Scheduler] ✅ Загалом оновлено: {LastSchedulerUpdatedCount} елементів.");
                }
            }
            catch (OperationCanceledException) { }
            finally {
                LastSchedulerRun = DateTime.Now;
                IsSchedulerChecking = false;
                var st = LoadState();
                st.LastCheckRun = DateTime.Now;
                SaveState(st);
            }
        }

        public static (int added, int total) AddCsvToBase(string filePath, string contentType) {
            int addedCount = 0;
            
            try {
                var lines = File.ReadAllLines(filePath);
                if (lines.Length <= 1) return (0, _csvBase.Count);

                var headers = ParseCsvLine(lines[0]);
                int idxKinobaza = headers.FindIndex(h => h.Equals("kinobazaua_id", StringComparison.OrdinalIgnoreCase));
                int idxTmdb = headers.FindIndex(h => h.Equals("themoviedb_id", StringComparison.OrdinalIgnoreCase));
                int idxImdb = headers.FindIndex(h => h.Equals("imdb_id", StringComparison.OrdinalIgnoreCase));
                int idxNameUk = headers.FindIndex(h => h.Equals("name_uk", StringComparison.OrdinalIgnoreCase));
                int idxNameEn = headers.FindIndex(h => h.Equals("name_en", StringComparison.OrdinalIgnoreCase));
                int idxYear = headers.FindIndex(h => h.Equals("year", StringComparison.OrdinalIgnoreCase));

                if (idxTmdb == -1 || idxNameUk == -1 || idxYear == -1) {
                    throw new Exception("Файл не містить обов'язкових колонок: themoviedb_id, name_uk, year.");
                }

                lock (_csvLock) {
                    for (int i = 1; i < lines.Length; i++) {
                        string line = lines[i];
                        if (string.IsNullOrWhiteSpace(line)) continue;

                        var cols = ParseCsvLine(line);
                        if (cols.Count <= Math.Max(idxTmdb, Math.Max(idxNameUk, idxYear))) continue;

                        if (long.TryParse(cols[idxTmdb], out long tmdbId)) {
                            if (!_csvBase.Any(q => q.TmdbId == tmdbId && q.ContentType == contentType)) {
                                _csvBase.Add(new CsvItem {
                                    KinobazaId = idxKinobaza != -1 && cols.Count > idxKinobaza ? cols[idxKinobaza] : "",
                                    TmdbId = tmdbId,
                                    ImdbId = idxImdb != -1 && cols.Count > idxImdb ? cols[idxImdb] : "",
                                    TitleUa = cols[idxNameUk],
                                    TitleEn = idxNameEn != -1 && cols.Count > idxNameEn ? cols[idxNameEn] : "",
                                    Year = int.TryParse(cols[idxYear], out int y) ? y : 0,
                                    ContentType = contentType,
                                    AddedAt = DateTime.Now,
                                    IsProcessed = false
                                });
                                addedCount++;
                            }
                        }
                    }
                    SaveCsvBase(force: true);
                }
            } catch (Exception ex) {
                AppLogger.Log($"[CSV Crawler] ❌ Помилка імпорту: {ex.Message}");
                throw;
            }

            return (addedCount, _csvBase.Count);
        }

        private static string NormalizeTitleForCompare(string title) {
            if (string.IsNullOrEmpty(title)) return "";
            return Regex.Replace(title.ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Trim();
        }

        private static bool IsTitleMatch(JObject json, CsvItem item) {
            string mTitle = NormalizeTitleForCompare(json["title"]?.ToString() ?? json["name"]?.ToString());
            string mOrig = NormalizeTitleForCompare(json["original_title"]?.ToString() ?? json["original_name"]?.ToString());
            
            string iUa = NormalizeTitleForCompare(item.TitleUa);
            string iEn = NormalizeTitleForCompare(item.TitleEn);

            if (string.IsNullOrEmpty(mTitle) && string.IsNullOrEmpty(mOrig)) return false;

            if (!string.IsNullOrEmpty(iUa) && (mTitle == iUa || mTitle.Contains(iUa) || iUa.Contains(mTitle))) return true;
            if (!string.IsNullOrEmpty(iEn) && (mOrig == iEn || mOrig.Contains(iEn) || iEn.Contains(mOrig))) return true;
            if (!string.IsNullOrEmpty(iUa) && (mOrig == iUa || mOrig.Contains(iUa))) return true;

            return false;
        }

        /// <param name="maxItems">Скільки записів обробити за цей виклик (0 — усі). Фоновий цикл бере партіями.</param>
        public static async Task ProcessCsvBaseAsync(string targetBalancer, List<long> targetIds = null, int maxItems = 0) {
            if (IsCrawlerRunning) return;
            using var job = ScanJobs.TryBegin("Обробка черги CSV");
            if (job == null) {
                AppLogger.Log($"[CSV Crawler] ⏸️ Не запущено: зараз виконується \"{ScanJobs.Current}\".");
                return;
            }

            _crawlerCts = new CancellationTokenSource();
            IsCrawlerRunning = true;
            LastCrawlerAddedCount = 0;
            LastCrawlerErrors = 0;
            LastCrawlerAddedItems.Clear();
            LastCrawlerErrorDetails.Clear();

            try {
                AppLogger.Log($"[CSV Crawler] 🚀 Початок обробки бази CSV...");

                using var client = ScanHttp.CreateClient();
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                int skippedDb = 0;
                int handled = 0;

                while (true) {
                    if (_crawlerCts.Token.IsCancellationRequested) break;
                    if (maxItems > 0 && handled >= maxItems) {
                        AppLogger.Log($"[CSV Crawler] ⏸️ Партію з {maxItems} записів оброблено, решта — у наступному проході.");
                        break;
                    }
                    handled++;

                    CsvItem item = null;
                    lock (_csvLock) {
                        if (targetIds != null && targetIds.Count > 0) {
                            item = _csvBase.FirstOrDefault(x => targetIds.Contains(x.TmdbId));
                        } else {
                            item = _csvBase.FirstOrDefault(x => !x.IsProcessed);
                        }
                    }

                    if (item == null) break; 

                    try {
                        bool idIsCorrect = false;
                        bool isTv = false;
                        string correctImdbId = item.ImdbId;

                        // Перевірка ID та виправлення колізій (Розумна верифікація)
                        if (item.ContentType == "movie" || item.ContentType == "auto") {
                            var movieRes = await client.GetAsync($"https://api.themoviedb.org/3/movie/{item.TmdbId}?api_key={TmdbApiKey}&language=uk-UA&append_to_response=external_ids");
                            if (movieRes.IsSuccessStatusCode) {
                                var j = JObject.Parse(await movieRes.Content.ReadAsStringAsync());
                                if (IsTitleMatch(j, item)) { 
                                    idIsCorrect = true; isTv = false; 
                                    correctImdbId = j["external_ids"]?["imdb_id"]?.ToString() ?? correctImdbId;
                                }
                            }
                        }

                        if (!idIsCorrect && (item.ContentType == "tv" || item.ContentType == "auto")) {
                            var tvRes = await client.GetAsync($"https://api.themoviedb.org/3/tv/{item.TmdbId}?api_key={TmdbApiKey}&language=uk-UA&append_to_response=external_ids");
                            if (tvRes.IsSuccessStatusCode) {
                                var j = JObject.Parse(await tvRes.Content.ReadAsStringAsync());
                                if (IsTitleMatch(j, item)) { 
                                    idIsCorrect = true; isTv = true; 
                                    correctImdbId = j["external_ids"]?["imdb_id"]?.ToString() ?? correctImdbId;
                                }
                            }
                        }

                        if (!idIsCorrect) {
                            AppLogger.Log($"[CSV Crawler] ⚠️ ID {item.TmdbId} не відповідає назві '{item.TitleUa}'. Пошук правильного ID в TMDb...");
                            string q = Uri.EscapeDataString(!string.IsNullOrEmpty(item.TitleUa) ? item.TitleUa : item.TitleEn);
                            var searchRes = await client.GetAsync($"https://api.themoviedb.org/3/search/multi?api_key={TmdbApiKey}&query={q}&language=uk-UA");
                            if (searchRes.IsSuccessStatusCode) {
                                var searchJ = JObject.Parse(await searchRes.Content.ReadAsStringAsync());
                                var results = searchJ["results"] as JArray;
                                if (results != null && results.Count > 0) {
                                    var bestMatch = results.FirstOrDefault(r => {
                                        string rDate = r["release_date"]?.ToString() ?? r["first_air_date"]?.ToString() ?? "";
                                        return item.Year > 0 && rDate.StartsWith(item.Year.ToString());
                                    }) ?? results[0];

                                    item.TmdbId = bestMatch["id"].Value<long>();
                                    isTv = bestMatch["media_type"]?.ToString() == "tv";
                                    idIsCorrect = true;
                                    
                                    var fixRes = await client.GetAsync($"https://api.themoviedb.org/3/{(isTv?"tv":"movie")}/{item.TmdbId}?api_key={TmdbApiKey}&append_to_response=external_ids");
                                    if (fixRes.IsSuccessStatusCode) {
                                        var fixJ = JObject.Parse(await fixRes.Content.ReadAsStringAsync());
                                        correctImdbId = fixJ["external_ids"]?["imdb_id"]?.ToString() ?? correctImdbId;
                                    }
                                    
                                    item.ImdbId = correctImdbId;
                                    AppLogger.Log($"[CSV Crawler] 🔧 Виправлено на ID {item.TmdbId} ({(isTv ? "TV" : "Movie")}).");
                                    SaveCsvBase();
                                }
                            }
                        }

                        if (!idIsCorrect) {
                            AppLogger.Log($"[CSV Crawler] ❌ Не вдалося верифікувати тайтл '{item.TitleUa}'. Пропускаємо.");
                            lock (_csvLock) { 
                                item.IsProcessed = true; 
                                item.LastScanAt = DateTime.Now;
                                SaveCsvBase(); 
                                if (targetIds != null) targetIds.Remove(item.TmdbId);
                            }
                            continue;
                        }

                        // Перевірка 7 днів для не вибраних вручну
                        if (targetIds == null) {
                            var finalDbEntry = HarvesterDB.GetEntry(item.TmdbId, isTv);
                            if (finalDbEntry != null && string.IsNullOrEmpty(targetBalancer)) {
                                bool hasWorking = finalDbEntry.Balancers.Values.Any(v => v != "NOT_FOUND");
                                if (hasWorking && (DateTime.Now - finalDbEntry.UpdatedAt).TotalDays < 7) {
                                    skippedDb++;
                                    lock (_csvLock) { item.IsProcessed = true; SaveCsvBase(); } 
                                    continue;
                                }
                            }
                        }

                        AppLogger.Log($"[CSV Crawler] ⏳ Обробка: {item.TitleUa} (TMDb: {item.TmdbId}, Type: {(isTv ? "TV" : "Movie")})");
                        
                        bool found = await BruteForcer.SearchAsync(item.TitleUa, item.TitleEn, item.Year, item.TmdbId, isTv, item.ImdbId, "ignore_blocks", targetBalancer);

                        if (found) {
                            LastCrawlerAddedCount++;
                            LastCrawlerAddedItems.Add($"{item.TitleUa} ({item.Year})");
                            var dbEntryToUpdate = HarvesterDB.GetEntry(item.TmdbId, isTv);
                            if (dbEntryToUpdate != null) {
                                if (!string.IsNullOrEmpty(item.ImdbId)) dbEntryToUpdate.ImdbId = item.ImdbId;
                                HarvesterDB.SaveToFile();
                            }
                        }

                        lock (_csvLock) {
                            item.IsProcessed = true;
                            item.LastScanAt = DateTime.Now;
                            SaveCsvBase();
                            if (targetIds != null) targetIds.Remove(item.TmdbId);
                        }

                        await ScanJobs.PaceAsync(_crawlerCts.Token);

                    } catch (OperationCanceledException) when (_crawlerCts.Token.IsCancellationRequested) {
                        break;
                    } catch (Exception ex) {
                        LastCrawlerErrors++;
                        LastCrawlerErrorDetails.Add($"TMDb {item.TmdbId}: {ex.Message}");
                        AppLogger.Log($"[CSV Crawler] ❌ Помилка на {item.TmdbId}: {ex.Message}");
                        
                        lock (_csvLock) {
                            if (targetIds != null) targetIds.Remove(item.TmdbId);
                        }
                        await ScanJobs.PaceAsync(_crawlerCts.Token, 8000);
                    }
                }

                if (skippedDb > 0) AppLogger.Log($"[CSV Crawler] ℹ️ Пропущено (вже є в базі, оновлено < 7 днів тому): {skippedDb}");

                if (!_crawlerCts.Token.IsCancellationRequested)
                    AppLogger.Log($"[CSV Crawler] 🎉 Обробка бази завершена! Додано/Оновлено релізів: {LastCrawlerAddedCount}.");

            } catch (OperationCanceledException) { 
                AppLogger.Log("[CSV Crawler] 🛑 Обробку скасовано користувачем.");
            } finally {
                FlushCsvBase();
                LastCrawlerRun = DateTime.Now;
                IsCrawlerRunning = false;
            }
        }

        private static List<string> ParseCsvLine(string line) {
            var result = new List<string>();
            bool inQuotes = false;
            int currentFieldStart = 0;

            for (int i = 0; i < line.Length; i++) {
                if (line[i] == '\"') {
                    inQuotes = !inQuotes;
                } else if (line[i] == ',' && !inQuotes) {
                    result.Add(CleanCsvField(line.Substring(currentFieldStart, i - currentFieldStart)));
                    currentFieldStart = i + 1;
                }
            }
            result.Add(CleanCsvField(line.Substring(currentFieldStart)));

            return result;
        }

        private static string CleanCsvField(string field) {
            field = field.Trim();
            if (field.StartsWith("\"") && field.EndsWith("\"") && field.Length >= 2) {
                field = field.Substring(1, field.Length - 2);
            }
            return field.Replace("\"\"", "\"");
        }

        public static void CrawlTmdbAsync(string yearStr, string type, string targetBalancer = null) {
            if (!int.TryParse(yearStr, out int year)) return;
            if (IsCrawlerRunning) return;
            var job = ScanJobs.TryBegin($"Обхід TMDb {type} {year}");
            if (job == null) {
                AppLogger.Log($"[Crawler] ⏸️ Не запущено: зараз виконується \"{ScanJobs.Current}\".");
                return;
            }

            _crawlerCts = new CancellationTokenSource();
            IsCrawlerRunning = true;
            LastCrawlerAddedCount = 0;
            LastCrawlerErrors = 0;
            LastCrawlerAddedItems.Clear();
            LastCrawlerErrorDetails.Clear();

            Task.Run(async () => {
                ScanContext.MarkBackground();
                try {
                    string extraMsg = string.IsNullOrEmpty(targetBalancer) ? "Всі балансери" : targetBalancer;
                    AppLogger.Log($"[Crawler] 🚀 Розпочато масове сканування TMDb: {type}, рік {year} ({extraMsg}).");

                    using var client = ScanHttp.CreateClient();
                    
                    string endpoint = type.ToLower() == "tv" ? "discover/tv" : "discover/movie";
                    string dateParam = type.ToLower() == "tv" ? "first_air_date_year" : "primary_release_year";

                    for (int page = 1; page <= 3; page++) {
                        if (_crawlerCts.Token.IsCancellationRequested) break;
                        try {
                            string url = $"https://api.themoviedb.org/3/{endpoint}?api_key={TmdbApiKey}&language=uk-UA&sort_by=popularity.desc&{dateParam}={year}&page={page}";
                            var response = await client.GetAsync(url, _crawlerCts.Token);
                            if (!response.IsSuccessStatusCode) { 
                                LastCrawlerErrors++; 
                                LastCrawlerErrorDetails.Add($"TMDb API Error: {response.StatusCode} на сторінці {page}");
                                continue; 
                            }

                            var json = JObject.Parse(await response.Content.ReadAsStringAsync());
                            var results = json["results"] as JArray;

                            if (results != null) {
                                foreach (var item in results) {
                                    if (_crawlerCts.Token.IsCancellationRequested) break;

                                    long tmdbId = item["id"].Value<long>();
                                    bool isTv = type.ToLower() == "tv";

                                    var dbEntryInfo = HarvesterDB.GetEntry(tmdbId, isTv);
                                    if (dbEntryInfo != null && string.IsNullOrEmpty(targetBalancer)) continue;

                                    string detailsUrl = $"https://api.themoviedb.org/3/{(isTv ? "tv" : "movie")}/{tmdbId}?api_key={TmdbApiKey}&language=uk-UA&append_to_response=external_ids";
                                    var detailsRes = await client.GetAsync(detailsUrl, _crawlerCts.Token);
                                    if (!detailsRes.IsSuccessStatusCode) continue;

                                    var detailsJson = JObject.Parse(await detailsRes.Content.ReadAsStringAsync());

                                    string title = isTv ? detailsJson["name"]?.ToString() : detailsJson["title"]?.ToString();
                                    string origTitle = isTv ? detailsJson["original_name"]?.ToString() : detailsJson["original_title"]?.ToString();

                                    bool hasUaTranslation = title != origTitle || Regex.IsMatch(title ?? "", @"[а-яА-ЯіїєґІЇЄҐ]") || Regex.IsMatch(title ?? "", @"^\d+$");
                                    if (!hasUaTranslation) continue;

                                    string imdbId = detailsJson["external_ids"]?["imdb_id"]?.ToString() ?? "";

                                    AppLogger.Log($"[Crawler] ⏳ Обробка: {title} ({year})");
                                    bool found = await BruteForcer.SearchAsync(title, origTitle, year, tmdbId, isTv, imdbId, null, targetBalancer);

                                    if (found) {
                                        LastCrawlerAddedCount++;
                                        LastCrawlerAddedItems.Add($"{title} ({year})");
                                        var dbEntry = HarvesterDB.GetEntry(tmdbId, isTv);
                                        if (dbEntry != null) {
                                            dbEntry.ImdbId = imdbId;
                                            HarvesterDB.SaveToFile();
                                        }
                                    }
                                    await ScanJobs.PaceAsync(_crawlerCts.Token);
                                }
                            }
                        }
                        catch (OperationCanceledException) when (_crawlerCts.Token.IsCancellationRequested) { break; }
                        catch (Exception ex) {
                            LastCrawlerErrors++;
                            AppLogger.Log($"[Crawler] ❌ Помилка: {ex.Message}");
                        }
                    }
                    AppLogger.Log($"[Crawler] 🎉 Сканування TMDb завершено!");
                }
                catch (OperationCanceledException) { }
                finally {
                    LastCrawlerRun = DateTime.Now;
                    IsCrawlerRunning = false;
                    job.Dispose();
                }
            });
        }
    }
}
