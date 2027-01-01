using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    public class MediaItem {
        public long TmdbId { get; set; }
        public string ImdbId { get; set; }
        public string Type { get; set; }
        public string TitleUa { get; set; }
        public string TitleEn { get; set; }
        public string OriginalTitle { get; set; }
        public int Year { get; set; }

        public string Status { get; set; }
        public int TmdbTotalSeasons { get; set; }
        public int TmdbTotalEpisodes { get; set; }
        public int ParsedMaxSeason { get; set; }
        public int ParsedMaxEpisode { get; set; }

        public int NextSeason { get; set; }
        public int NextEpisode { get; set; }
        public DateTime? NextEpisodeDate { get; set; }

        // Дані TMDb про серіал (заповнює TvInfo.Apply).
        // TmdbStatus — сирий статус TMDb (Returning Series, In Production, Planned, Ended, Canceled, Pilot).
        public string TmdbStatus { get; set; }
        public int LastAiredSeason { get; set; }
        public int LastAiredEpisode { get; set; }
        public DateTime? LastAiredDate { get; set; }
        // Кількість серій у кожному сезоні (без спецвипусків, сезон 0).
        public Dictionary<int, int> SeasonEpisodes { get; set; }
        public DateTime? TmdbCheckedAt { get; set; }
        // Наступний (ще не показаний) сезон з TMDb; дата може бути невідома.
        public int NextSeasonNumber { get; set; }
        public DateTime? NextSeasonDate { get; set; }

        // Календар серій (TvCalendar). TvMazeId: 0 — ще не шукали, -1 — на TVmaze немає, дати з TMDb.
        // У відповідь api/db не потрапляє: вкладка «Календар» має свій запит.
        [System.Text.Json.Serialization.JsonIgnore]
        public int TvMazeId { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public List<CalendarEpisode> Calendar { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime? CalendarCheckedAt { get; set; }
        /// <summary>Остання спроба дошукати дубляж (UTC).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime? DubCheckedAt { get; set; }

        public ConcurrentDictionary<string, string> Balancers { get; set; } = new ConcurrentDictionary<string, string>();
        public ConcurrentDictionary<string, string> IframeUrls { get; set; } = new ConcurrentDictionary<string, string>();

        public DateTime UpdatedAt { get; set; }
    }

    public static class HarvesterDB {
        private static readonly string oldDbPath = "database/Harvester/harvester_db.json";
        private static readonly string movieDbPath = "database/Harvester/harvester_movies.json";
        private static readonly string tvDbPath = "database/Harvester/harvester_tv.json";
        private static readonly string backupFolder = "database/Harvester/backups";

        public static ConcurrentDictionary<string, MediaItem> Cache = new ConcurrentDictionary<string, MediaItem>();
        private static readonly object _fileLock = new object();

        // true, якщо файл бази існує, але його не вдалося прочитати.
        // Поки прапорець піднятий, SaveToFile НЕ перезаписує файли на диску,
        // інакше порожній кеш затер би справжню базу.
        private static volatile bool _loadFailed;

        public static void Load() {
            if (!Directory.Exists("database/Harvester")) Directory.CreateDirectory("database/Harvester");

            lock (_fileLock) {
                // Міграція зі старої загальної бази
                if (File.Exists(oldDbPath)) {
                    AppLogger.Log("[DB] 🔄 Знайдено стару базу. Виконується міграція...");
                    var old = ReadDbFile(oldDbPath);
                    if (old == null) {
                        AppLogger.Log("[DB] ❌ Стару базу не вдалося прочитати. Міграцію скасовано, файли не змінено.");
                        _loadFailed = true;
                        return;
                    }
                    ReplaceCache(old);
                    _loadFailed = false;
                    SaveToFileLocked(allowEmpty: true);

                    string timeStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                    File.Move(oldDbPath, $"{oldDbPath}_{timeStamp}.migrated");
                    AppLogger.Log("[DB] ✅ Міграція завершена! Базу розділено на фільми та серіали.");
                    return;
                }

                var movies = ReadDbFile(movieDbPath);
                var tvs = ReadDbFile(tvDbPath);

                if (movies == null || tvs == null) {
                    // Не чіпаємо кеш і блокуємо запис, щоб не затерти файл, який не прочитався.
                    _loadFailed = true;
                    AppLogger.Log("[DB] ❌ Не вдалося прочитати базу. Запис на диск заблоковано, щоб не втратити дані. Відновіть базу з резервної копії або перевірте файл.");
                    return;
                }

                var merged = new System.Collections.Generic.Dictionary<string, MediaItem>(movies);
                foreach (var kvp in tvs) merged[kvp.Key] = kvp.Value;
                ReplaceCache(merged);
                _loadFailed = false;
            }
        }

        // null — файл є, але він пошкоджений/не читається; порожній словник — файлу немає.
        private static System.Collections.Generic.Dictionary<string, MediaItem> ReadDbFile(string path) {
            var result = TryParse(path);
            if (result != null) return result;

            // Основний файл пошкоджений — пробуємо попередню версію (.bak).
            string bak = path + ".bak";
            if (File.Exists(path) && File.Exists(bak)) {
                var fromBak = TryParse(bak);
                if (fromBak != null) {
                    AppLogger.Log($"[DB] ⚠️ Файл {Path.GetFileName(path)} пошкоджено, використано {Path.GetFileName(bak)}.");
                    try { File.Copy(path, $"{path}.corrupt_{DateTime.Now:yyyyMMdd_HHmmss}", true); } catch { }
                    return fromBak;
                }
            }
            return null;
        }

        private static System.Collections.Generic.Dictionary<string, MediaItem> TryParse(string path) {
            if (!File.Exists(path)) return new System.Collections.Generic.Dictionary<string, MediaItem>();
            try {
                if (new FileInfo(path).Length == 0) {
                    AppLogger.Log($"[DB] ❌ Файл {Path.GetFileName(path)} порожній (0 байт).");
                    return null;
                }
                // Читаємо потоком, без копії всього файлу в рядку (на 2 ГБ сервері великий рядок — зайві десятки МБ).
                System.Collections.Generic.Dictionary<string, MediaItem> dict;
                using (var sr = new StreamReader(path))
                using (var jr = new JsonTextReader(sr))
                    dict = JsonSerializer.CreateDefault().Deserialize<System.Collections.Generic.Dictionary<string, MediaItem>>(jr);
                if (dict == null) return null;
                foreach (var item in dict.Values) {
                    if (item == null) continue;
                    item.Balancers ??= new ConcurrentDictionary<string, string>();
                    item.IframeUrls ??= new ConcurrentDictionary<string, string>();
                    // Очищення сміття від старого NetflixMirror
                    item.Balancers.TryRemove("NetflixMirror", out _);
                    item.IframeUrls.TryRemove("NetflixMirror", out _);
                    // Franko прибрано з балансерів (капча Turnstile): його записи не відтворюються.
                    item.Balancers.TryRemove("Franko", out _);
                    item.IframeUrls.TryRemove("Franko", out _);
                    foreach (var vp in VirtualProviders) { item.Balancers.TryRemove(vp, out _); item.IframeUrls.TryRemove(vp, out _); }
                }
                return dict;
            } catch (Exception ex) {
                AppLogger.Log($"[DB] ❌ Помилка читання {Path.GetFileName(path)}: {ex.Message}");
                return null;
            }
        }

        // Замінює вміст кешу без проміжного "порожнього" стану.
        private static void ReplaceCache(System.Collections.Generic.IDictionary<string, MediaItem> data) {
            foreach (var kvp in data) if (kvp.Value != null) Cache[kvp.Key] = kvp.Value;
            foreach (var key in Cache.Keys.ToList()) if (!data.ContainsKey(key)) Cache.TryRemove(key, out _);
        }

        public static void SaveToFile() => SaveToFile(allowEmpty: false);

        private static void SaveToFile(bool allowEmpty) {
            lock (_fileLock) SaveToFileLocked(allowEmpty);
        }

        private static void SaveToFileLocked(bool allowEmpty) {
            if (_loadFailed) {
                AppLogger.Log("[DB] ⛔ Запис пропущено: базу не вдалося прочитати під час завантаження.");
                return;
            }

            var movies = Cache.Where(k => k.Value.Type == "Movie").ToDictionary(k => k.Key, v => v.Value);
            var tvs = Cache.Where(k => k.Value.Type == "TV").ToDictionary(k => k.Key, v => v.Value);

            WriteAtomic(movieDbPath, movies, allowEmpty);
            WriteAtomic(tvDbPath, tvs, allowEmpty);
        }

        // Пишемо у .tmp і підміняємо файл одним кроком. Попередня версія лишається у .bak.
        // Збій/перезапуск посеред запису більше не залишить обрізаний файл.
        private static void WriteAtomic(string path, System.Collections.Generic.Dictionary<string, MediaItem> data, bool allowEmpty) {
            if (data.Count == 0 && !allowEmpty && File.Exists(path) && new FileInfo(path).Length > 2) {
                AppLogger.Log($"[DB] ⛔ Відмовлено перезаписати {Path.GetFileName(path)} порожніми даними.");
                return;
            }

            string tmp = path + ".tmp";
            // Пишемо потоком, без проміжного рядка з усією базою, і без відступів (файл у кілька разів менший).
            using (var sw = new StreamWriter(tmp))
            using (var jw = new JsonTextWriter(sw))
                JsonSerializer.CreateDefault().Serialize(jw, data);
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", true);
            else File.Move(tmp, path);
        }

        public static bool BackupDatabases() {
            try {
                if (!Directory.Exists(backupFolder)) Directory.CreateDirectory(backupFolder);
                string dateStr = DateTime.Now.ToString("yyyyMMdd_HHmmss");

                lock (_fileLock) {
                    if (_loadFailed || Cache.IsEmpty) {
                        AppLogger.Log("[Backup] ⏭️ База порожня або не завантажена — копію не створено, щоб не витіснити старі.");
                        return false;
                    }
                    if (File.Exists(movieDbPath)) File.Copy(movieDbPath, Path.Combine(backupFolder, $"movies_{dateStr}.json"));
                    if (File.Exists(tvDbPath)) File.Copy(tvDbPath, Path.Combine(backupFolder, $"tv_{dateStr}.json"));
                }

                var files = Directory.GetFiles(backupFolder, "*.json").OrderByDescending(f => File.GetCreationTime(f)).ToList();
                if (files.Count > 8) {
                    for (int i = 8; i < files.Count; i++) File.Delete(files[i]);
                }

                AppLogger.Log($"[Backup] 💾 Резервні копії успішно створено.");
                return true;
            } catch (Exception ex) {
                AppLogger.Log($"[Backup] ❌ Помилка резервування: {ex.Message}");
                return false;
            }
        }

        public static bool RestoreBackup() {
            try {
                if (!Directory.Exists(backupFolder)) return false;

                var movieFiles = Directory.GetFiles(backupFolder, "movies_*.json").OrderByDescending(f => File.GetCreationTime(f)).ToList();
                var tvFiles = Directory.GetFiles(backupFolder, "tv_*.json").OrderByDescending(f => File.GetCreationTime(f)).ToList();

                if (movieFiles.Count == 0 && tvFiles.Count == 0) return false;

                lock (_fileLock) {
                    var restored = new System.Collections.Generic.Dictionary<string, MediaItem>();
                    if (movieFiles.Count > 0) {
                        var dict = TryParse(movieFiles.First());
                        if (dict == null) return false;
                        foreach (var kvp in dict) restored[kvp.Key] = kvp.Value;
                    }
                    if (tvFiles.Count > 0) {
                        var dict = TryParse(tvFiles.First());
                        if (dict == null) return false;
                        foreach (var kvp in dict) restored[kvp.Key] = kvp.Value;
                    }

                    ReplaceCache(restored);
                    _loadFailed = false;
                    SaveToFileLocked(allowEmpty: true);

                    AppLogger.Log($"[Backup] 🔄 Базу успішно відновлено з останніх копій.");
                    return true;
                }
            } catch (Exception ex) {
                AppLogger.Log($"[Backup] ❌ Помилка відновлення: {ex.Message}");
                return false;
            }
        }

        public static DateTime? GetLastBackupDate() {
            if (!Directory.Exists(backupFolder)) return null;
            var files = Directory.GetFiles(backupFolder, "*.json");
            if (files.Length == 0) return null;
            return files.Max(f => File.GetCreationTime(f));
        }

        // Не справжні джерела: UAkinoTV — віртуальний балансер (віддає вже знайдені), Uafilm — без екстрактора.
        // У базу їх не пишемо, а наявні записи прибираємо при завантаженні.
        private static readonly System.Collections.Generic.HashSet<string> VirtualProviders = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase) { "UAkinoTV", "Uafilm" };
        public static bool IsVirtualProvider(string provider) => string.IsNullOrEmpty(provider) || VirtualProviders.Contains(provider);

        public static MediaItem GetEntry(long tmdb_id, bool isTv) {
            string key = $"{(isTv ? "tv" : "movie")}_{tmdb_id}";
            return Cache.TryGetValue(key, out var item) ? item : null;
        }

        public static void AddStream(long tmdb_id, string title, int year, string data, string provider, bool isTv) {
            if (IsVirtualProvider(provider)) return;
            string key = $"{(isTv ? "tv" : "movie")}_{tmdb_id}";
            var item = Cache.GetOrAdd(key, k => new MediaItem { TmdbId = tmdb_id, Type = isTv ? "TV" : "Movie" });

            if (string.IsNullOrEmpty(item.TitleUa) && !string.IsNullOrEmpty(title)) item.TitleUa = title;
            if (item.Year == 0 && year > 0) item.Year = year;

            // ВИРІШЕННЯ ПРОБЛЕМИ 2: Безпечне оновлення бази серіалів
            if (isTv && item.Balancers.TryGetValue(provider, out string existingData) && existingData != "NOT_FOUND" && existingData.StartsWith("[")) {
                if (string.IsNullOrEmpty(data) || data == "[]") {
                    AppLogger.Log($"[DB] ⚠️ Відхилено порожній плейлист для TMDb: {tmdb_id} від {provider}.");
                    return;
                }
                try {
                    // Для надійності використовуємо перевірку довжини (відхиляємо, якщо новий на 20% коротший за старий)
                    if (data.Length < existingData.Length * 0.8) {
                        AppLogger.Log($"[DB] ℹ️ Відхилено зменшений плейлист для {tmdb_id} від {provider}. Оновлення скасовано.");
                        return;
                    }
                } catch {
                    AppLogger.Log($"[DB] ❌ Відхилено невалідний JSON плейлиста для TMDb: {tmdb_id}");
                    return;
                }
            }

            item.Balancers[provider] = data;
            item.UpdatedAt = DateTime.Now;
            SaveToFile();
        }

        public static void AddIframeUrl(long tmdb_id, string provider, string iframeUrl, bool isTv) {
            if (IsVirtualProvider(provider)) return;
            if (string.IsNullOrEmpty(iframeUrl)) return;
            string key = $"{(isTv ? "tv" : "movie")}_{tmdb_id}";
            var item = Cache.GetOrAdd(key, k => new MediaItem { TmdbId = tmdb_id, Type = isTv ? "TV" : "Movie" });

            item.IframeUrls[provider] = iframeUrl;
            SaveToFile();
        }

        public static void MarkNotFound(long tmdb_id, string title, int year, string provider, bool isTv) {
            if (IsVirtualProvider(provider)) return;
            string key = $"{(isTv ? "tv" : "movie")}_{tmdb_id}";
            var item = Cache.GetOrAdd(key, k => new MediaItem { TmdbId = tmdb_id, Type = isTv ? "TV" : "Movie" });

            if (string.IsNullOrEmpty(item.TitleUa) && !string.IsNullOrEmpty(title)) item.TitleUa = title;
            if (item.Year == 0 && year > 0) item.Year = year;

            item.Balancers[provider] = "NOT_FOUND";
            item.UpdatedAt = DateTime.Now;
            SaveToFile();
        }

        public static void Delete(string key) { if (Cache.TryRemove(key, out _)) SaveToFile(); }
        public static void ClearAll() { lock (_fileLock) { Cache.Clear(); SaveToFileLocked(allowEmpty: true); } }
    }
}
