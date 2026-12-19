using System;
using System.IO;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Стеження за вільною пам'яттю (контейнер або весь сервер) і спільний "замок" на браузер.
    /// На сервері з 2 ГБ одночасний запуск headed Chrome (обхід Cloudflare) і headless Chromium із NG
    /// разом із самим Lampac вичерпує пам'ять, і сервер зависає в свопі. Тому:
    ///  - браузер (будь-який) одночасно відкривається лише один раз (browser_parallel);
    ///  - браузер не запускається, якщо вільно менше browser_min_free_mb;
    ///  - фонові задачі стають на паузу, якщо вільно менше pause_min_free_mb.
    /// </summary>
    public static class MemoryGuard
    {
        private static SemaphoreSlim _browserGate;
        private static int _browserGateSize;
        private static readonly object _gateLock = new object();
        private static DateTime _lastLowLog = DateTime.MinValue;

        /// <summary>Скільки МБ пам'яті доступно зараз (з урахуванням ліміту контейнера). -1 — невідомо (не Linux).</summary>
        public static long AvailableMb() {
            long host = HostAvailableMb();
            long cg = CgroupAvailableMb();
            if (host < 0) return cg;
            if (cg < 0) return host;
            return Math.Min(host, cg);
        }

        /// <summary>Загальний обсяг пам'яті, МБ (ліміт контейнера, якщо він менший). -1 — невідомо.</summary>
        public static long TotalMb() {
            long host = ReadMeminfo("MemTotal:");
            long limit = CgroupLimitMb();
            if (host < 0) return limit;
            if (limit < 0) return host;
            return Math.Min(host, limit);
        }

        /// <summary>Сервер зі слабкою пам'яттю (менше 3 ГБ) — вмикаються ощадні налаштування.</summary>
        public static bool IsLowMemoryServer() {
            long total = TotalMb();
            return total > 0 && total < 3072;
        }

        /// <summary>Чи можна зараз фоновим задачам користуватися браузером.</summary>
        public static bool BackgroundBrowserAllowed() {
            string mode = (ScanPolicy.Current.BackgroundBrowser ?? "auto").Trim().ToLowerInvariant();
            if (mode == "true" || mode == "yes" || mode == "on") return true;
            if (mode == "false" || mode == "no" || mode == "off") return false;
            return !IsLowMemoryServer();
        }

        private static SemaphoreSlim Gate() {
            int n = Math.Max(1, ScanPolicy.Current.BrowserParallel);
            lock (_gateLock) {
                if (_browserGate == null || _browserGateSize != n) { _browserGate = new SemaphoreSlim(n, n); _browserGateSize = n; }
                return _browserGate;
            }
        }

        /// <summary>
        /// Зайняти слот браузера. null — браузер зараз не можна запускати (мало пам'яті, фонова задача на слабкому
        /// сервері або браузер зайнятий довше за wait). Звільнення — Dispose.
        /// </summary>
        public static async Task<IDisposable> TryEnterBrowserAsync(string logPrefix, TimeSpan wait) {
            if (ScanContext.IsBackground && !BackgroundBrowserAllowed()) {
                LogLow($"{logPrefix} 💤 Фонове сканування не запускає браузер на сервері з {TotalMb()} МБ (background_browser=auto у scan_policy.json).");
                return null;
            }

            int minFree = ScanPolicy.Current.BrowserMinFreeMb;
            long free = AvailableMb();
            if (free >= 0 && free < minFree) {
                Collect();
                free = AvailableMb();
                if (free >= 0 && free < minFree) {
                    LogLow($"{logPrefix} 💤 Браузер не запускаю: вільно {free} МБ, потрібно {minFree} МБ.");
                    return null;
                }
            }

            var gate = Gate();
            if (!await gate.WaitAsync(wait)) {
                AppLogger.Log($"{logPrefix} ⏳ Браузер зайнятий, пропускаю.");
                return null;
            }
            return new Releaser(gate);
        }

        /// <summary>Фонова задача чекає, поки звільниться пам'ять (до max_wait). Повертає false, якщо так і не звільнилась.</summary>
        public static async Task<bool> WaitForMemoryAsync(CancellationToken ct, TimeSpan? maxWait = null) {
            int minFree = ScanPolicy.Current.PauseMinFreeMb;
            long free = AvailableMb();
            if (free < 0 || free >= minFree) return true;

            Collect();
            var until = DateTime.Now + (maxWait ?? TimeSpan.FromMinutes(10));
            bool logged = false;
            while ((free = AvailableMb()) >= 0 && free < minFree) {
                if (!logged) { AppLogger.Log($"[Memory] 🧯 Вільно лише {free} МБ (поріг {minFree} МБ). Фонове сканування на паузі."); logged = true; }
                if (DateTime.Now > until) return false;
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }
            if (logged) AppLogger.Log($"[Memory] ✅ Пам'ять звільнилась ({free} МБ), продовжуємо.");
            return true;
        }

        /// <summary>Повернути системі пам'ять після важкої роботи (великий JSON, браузер).</summary>
        public static void Collect() {
            try {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            } catch { }
        }

        private static void LogLow(string msg) {
            if (DateTime.Now - _lastLowLog < TimeSpan.FromMinutes(5)) return;
            _lastLowLog = DateTime.Now;
            AppLogger.Log(msg);
        }

        private class Releaser : IDisposable
        {
            private SemaphoreSlim _s;
            public Releaser(SemaphoreSlim s) { _s = s; }
            public void Dispose() { Interlocked.Exchange(ref _s, null)?.Release(); }
        }

        // ---------- /proc і cgroup ----------

        private static long HostAvailableMb() => ReadMeminfo("MemAvailable:");

        private static long ReadMeminfo(string key) {
            try {
                if (!File.Exists("/proc/meminfo")) return -1;
                foreach (var line in File.ReadLines("/proc/meminfo")) {
                    if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
                    var parts = line.Substring(key.Length).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0 && long.TryParse(parts[0], out long kb)) return kb / 1024;
                }
            } catch { }
            return -1;
        }

        private static long CgroupLimitMb() {
            long b = ReadLong("/sys/fs/cgroup/memory.max");             // cgroup v2
            if (b <= 0) b = ReadLong("/sys/fs/cgroup/memory/memory.limit_in_bytes"); // cgroup v1
            if (b <= 0 || b > (1L << 50)) return -1; // "max" або фактично без ліміту
            return b / 1024 / 1024;
        }

        private static long CgroupAvailableMb() {
            long limit = CgroupLimitMb();
            if (limit < 0) return -1;
            long used = ReadLong("/sys/fs/cgroup/memory.current");
            if (used <= 0) used = ReadLong("/sys/fs/cgroup/memory/memory.usage_in_bytes");
            if (used <= 0) return -1;
            // Кеш файлів, який ядро віддасть за потреби, зайнятою пам'яттю не вважаємо.
            long reclaim = ReadStat("/sys/fs/cgroup/memory.stat", "inactive_file");
            if (reclaim < 0) reclaim = ReadStat("/sys/fs/cgroup/memory/memory.stat", "total_inactive_file");
            if (reclaim > 0 && reclaim < used) used -= reclaim;
            return Math.Max(0, limit - used / 1024 / 1024);
        }

        private static long ReadStat(string path, string key) {
            try {
                if (!File.Exists(path)) return -1;
                foreach (var line in File.ReadLines(path)) {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && parts[0] == key && long.TryParse(parts[1], out long v)) return v;
                }
            } catch { }
            return -1;
        }

        private static long ReadLong(string path) {
            try {
                if (!File.Exists(path)) return -1;
                string s = File.ReadAllText(path).Trim();
                return long.TryParse(s, out long v) ? v : -1;
            } catch { return -1; }
        }
    }
}
