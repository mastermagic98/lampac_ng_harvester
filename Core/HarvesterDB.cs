using System;
using System.Collections.Concurrent;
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

        public static void Load() {
            if (!Directory.Exists("database/Harvester")) Directory.CreateDirectory("database/Harvester");
            Cache.Clear();

            // Міграція зі старої загальної бази
            if (File.Exists(oldDbPath)) {
                AppLogger.Log("[DB] 🔄 Знайдено стару базу. Виконується міграція...");
                LoadFile(oldDbPath);
                SaveToFile();

                string timeStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string migratedPath = $"{oldDbPath}_{timeStamp}.migrated";
                File.Move(oldDbPath, migratedPath);

                AppLogger.Log("[DB] ✅ Міграція завершена! Базу розділено на фільми та серіали.");
            } else {
                LoadFile(movieDbPath);
                LoadFile(tvDbPath);
            }
        }

        private static void LoadFile(string path) {
            if (File.Exists(path)) {
                try {
                    var json = File.ReadAllText(path);
                    var dict = JsonConvert.DeserializeObject<ConcurrentDictionary<string, MediaItem>>(json);
                    if (dict != null) {
                        foreach (var kvp in dict) {
                            // Очищення сміття від старого NetflixMirror
                            kvp.Value.Balancers.TryRemove("NetflixMirror", out _);
                            kvp.Value.IframeUrls.TryRemove("NetflixMirror", out _);
                            Cache[kvp.Key] = kvp.Value;
                        }
                    }
                } catch { }
            }
        }

        public static void SaveToFile() {
            lock (_fileLock) {
                var movies = Cache.Where(k => k.Value.Type == "Movie").ToDictionary(k => k.Key, v => v.Value);
                var tvs = Cache.Where(k => k.Value.Type == "TV").ToDictionary(k => k.Key, v => v.Value);

                File.WriteAllText(movieDbPath, JsonConvert.SerializeObject(movies, Formatting.Indented));
                File.WriteAllText(tvDbPath, JsonConvert.SerializeObject(tvs, Formatting.Indented));
            }
        }

        public static bool BackupDatabases() {
            try {
                if (!Directory.Exists(backupFolder)) Directory.CreateDirectory(backupFolder);
                string dateStr = DateTime.Now.ToString("yyyyMMdd_HHmmss");

                lock (_fileLock) {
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
                    Cache.Clear();

                    if (movieFiles.Count > 0) {
                        var json = File.ReadAllText(movieFiles.First());
                        var dict = JsonConvert.DeserializeObject<ConcurrentDictionary<string, MediaItem>>(json);
                        if (dict != null) foreach (var kvp in dict) Cache[kvp.Key] = kvp.Value;
                        File.WriteAllText(movieDbPath, json);
                    }

                    if (tvFiles.Count > 0) {
                        var json = File.ReadAllText(tvFiles.First());
                        var dict = JsonConvert.DeserializeObject<ConcurrentDictionary<string, MediaItem>>(json);
                        if (dict != null) foreach (var kvp in dict) Cache[kvp.Key] = kvp.Value;
                        File.WriteAllText(tvDbPath, json);
                    }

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

        public static MediaItem GetEntry(long tmdb_id, bool isTv) {
            string key = $"{(isTv ? "tv" : "movie")}_{tmdb_id}";
            return Cache.TryGetValue(key, out var item) ? item : null;
        }

        public static void AddStream(long tmdb_id, string title, int year, string data, string provider, bool isTv) {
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
            if (string.IsNullOrEmpty(iframeUrl)) return;
            string key = $"{(isTv ? "tv" : "movie")}_{tmdb_id}";
            var item = Cache.GetOrAdd(key, k => new MediaItem { TmdbId = tmdb_id, Type = isTv ? "TV" : "Movie" });

            item.IframeUrls[provider] = iframeUrl;
            SaveToFile();
        }

        public static void MarkNotFound(long tmdb_id, string title, int year, string provider, bool isTv) {
            string key = $"{(isTv ? "tv" : "movie")}_{tmdb_id}";
            var item = Cache.GetOrAdd(key, k => new MediaItem { TmdbId = tmdb_id, Type = isTv ? "TV" : "Movie" });

            if (string.IsNullOrEmpty(item.TitleUa) && !string.IsNullOrEmpty(title)) item.TitleUa = title;
            if (item.Year == 0 && year > 0) item.Year = year;

            item.Balancers[provider] = "NOT_FOUND";
            item.UpdatedAt = DateTime.Now;
            SaveToFile();
        }

        public static void Delete(string key) { if (Cache.TryRemove(key, out _)) SaveToFile(); }
        public static void ClearAll() { Cache.Clear(); SaveToFile(); }
    }
}
