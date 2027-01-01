using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Налаштування "ввічливого" сканування. Читаються з database/Harvester/scan_policy.json, якщо файл є
    /// (файл створюється з типовими значеннями при першому запуску, його можна правити вручну).
    /// </summary>
    public class ScanPolicy
    {
        /// <summary>Мінімальна пауза між фоновими запитами до одного сайту, мс.</summary>
        [JsonProperty("host_interval_ms")] public int HostIntervalMs { get; set; } = 1500;
        /// <summary>Випадкова добавка до паузи (0..N мс), щоб запити не йшли рівним метрономом.</summary>
        [JsonProperty("host_jitter_ms")] public int HostJitterMs { get; set; } = 1000;
        /// <summary>Пауза між запитами користувача (відкриття картки в Lampa) до одного сайту, мс.</summary>
        [JsonProperty("live_interval_ms")] public int LiveIntervalMs { get; set; } = 250;
        /// <summary>Скільки фонових запитів одночасно може йти на один сайт.</summary>
        [JsonProperty("host_parallel")] public int HostParallel { get; set; } = 1;
        /// <summary>Окремі паузи для API, яким можна частіше (TMDb, Brave), мс.</summary>
        [JsonProperty("api_interval_ms")] public Dictionary<string, int> ApiIntervalMs { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) {
            { "api.themoviedb.org", 250 },
            { "api.tvmaze.com", 1000 }, // ліміт 20 запитів за 10 с, а пошук за IMDb — це два запити (перенаправлення)
            { "api.search.brave.com", 1100 },
            { "html.duckduckgo.com", 4000 },
            { "kinobazaua.com", 4000 }
        };

        /// <summary>Перша пауза після 429/503 без Retry-After, хв. Далі подвоюється до max_cooldown_min.</summary>
        [JsonProperty("cooldown_min")] public int CooldownMin { get; set; } = 10;
        [JsonProperty("max_cooldown_min")] public int MaxCooldownMin { get; set; } = 240;
        /// <summary>Пауза після сторінки захисту Cloudflare (403/503 з челенджем), хв.</summary>
        [JsonProperty("cf_cooldown_min")] public int CfCooldownMin { get; set; } = 60;

        /// <summary>Пауза між тайтлами у фонових задачах, мс (плюс випадкові 0..50%).</summary>
        [JsonProperty("item_delay_ms")] public int ItemDelayMs { get; set; } = 4000;
        /// <summary>Скільки максимум чекати, поки користувачі закінчать пошук, перш ніж фонова задача продовжить, с.</summary>
        [JsonProperty("yield_to_users_max_sec")] public int YieldToUsersMaxSec { get; set; } = 60;
        /// <summary>Скільки пошуків від користувачів можуть іти одночасно.</summary>
        [JsonProperty("live_parallel_searches")] public int LiveParallelSearches { get; set; } = 2;

        // ---------- Пам'ять (сервер з 2 ГБ) ----------
        /// <summary>Чи можуть фонові задачі запускати браузер (обхід Cloudflare): "auto" — лише якщо пам'яті 3 ГБ і більше; "true"/"false".</summary>
        [JsonProperty("background_browser")] public string BackgroundBrowser { get; set; } = "auto";
        /// <summary>Скільки браузерних сторінок одночасно (headed Chrome і Chromium з NG разом).</summary>
        [JsonProperty("browser_parallel")] public int BrowserParallel { get; set; } = 1;
        /// <summary>Не запускати браузер, якщо вільно менше N МБ.</summary>
        [JsonProperty("browser_min_free_mb")] public int BrowserMinFreeMb { get; set; } = 450;
        /// <summary>Фонові задачі на паузі, поки вільно менше N МБ.</summary>
        [JsonProperty("pause_min_free_mb")] public int PauseMinFreeMb { get; set; } = 250;
        /// <summary>Через скільки хвилин простою закривати headed Chrome.</summary>
        [JsonProperty("browser_idle_minutes")] public int BrowserIdleMinutes { get; set; } = 2;
        /// <summary>Скільки контекстів сайтів тримати відкритими в Chrome (кожен — окремий процес і пам'ять).</summary>
        [JsonProperty("browser_max_contexts")] public int BrowserMaxContexts { get; set; } = 2;

        /// <summary>Як часто фоновий планувальник оновлює базу, год.</summary>
        [JsonProperty("scheduler_interval_hours")] public int SchedulerIntervalHours { get; set; } = 12;
        /// <summary>Скільки тайтлів максимум перевіряє планувальник за один запуск (найстаріші першими).</summary>
        [JsonProperty("scheduler_max_items")] public int SchedulerMaxItems { get; set; } = 300;
        /// <summary>Скільки записів із черги CSV обробляти за один фоновий прохід.</summary>
        [JsonProperty("csv_batch_size")] public int CsvBatchSize { get; set; } = 200;
        /// <summary>Години, в які планувальник запускає важкі фонові задачі (за часом сервера). Порожньо — будь-коли.</summary>
        [JsonProperty("quiet_hours")] public List<int> QuietHours { get; set; } = new List<int>();

        private static readonly string FilePath = "database/Harvester/scan_policy.json";
        private static ScanPolicy _current;
        private static DateTime _fileTime = DateTime.MinValue;
        private static readonly object _lock = new object();

        public static ScanPolicy Current {
            get {
                lock (_lock) {
                    try {
                        if (File.Exists(FilePath)) {
                            var t = File.GetLastWriteTimeUtc(FilePath);
                            if (_current == null || t != _fileTime) {
                                _current = JsonConvert.DeserializeObject<ScanPolicy>(File.ReadAllText(FilePath)) ?? new ScanPolicy();
                                _fileTime = t;
                            }
                        } else if (_current == null) {
                            _current = new ScanPolicy();
                            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                            File.WriteAllText(FilePath, JsonConvert.SerializeObject(_current, Formatting.Indented));
                            _fileTime = File.GetLastWriteTimeUtc(FilePath);
                        }
                    } catch { _current ??= new ScanPolicy(); }
                    return _current;
                }
            }
        }
    }

    /// <summary>
    /// Чи йде поточний потік виконання з фонової задачі. Тече через async/await,
    /// тому HTTP-обробник бачить, хто зробив запит, без змін у кожному екстракторі.
    /// </summary>
    public static class ScanContext
    {
        private static readonly AsyncLocal<bool> _background = new AsyncLocal<bool>();
        public static bool IsBackground => _background.Value;

        /// <summary>Позначити решту поточного async-потоку як фоновий.</summary>
        public static void MarkBackground() => _background.Value = true;
    }

    /// <summary>Сайт тимчасово на паузі (429/403/Cloudflare). Запит не відправлявся.</summary>
    public class HostCooldownException : HttpRequestException
    {
        public string Host { get; }
        public DateTime Until { get; }
        public HostCooldownException(string host, DateTime until)
            : base($"{host}: пауза до {until:HH:mm} (сайт обмежив запити)") { Host = host; Until = until; }
    }

    /// <summary>
    /// HTTP-обробник, що не дає модулю заважати сайтам:
    ///  - не більше host_parallel фонових запитів на сайт одночасно і пауза host_interval_ms + jitter між ними;
    ///  - після 429/503 (з Retry-After або експоненційно) і після челенджу Cloudflare фонові запити до сайту
    ///    на паузі, щоб сайт не заблокував IP сервера;
    ///  - запити користувача (не фонові) не чекають у черзі з фоновими, лише коротка пауза live_interval_ms.
    /// Стан спільний для всіх екземплярів (статичний), тому працює і з окремими HttpClient.
    /// </summary>
    public class PoliteHandler : DelegatingHandler
    {
        private class HostState
        {
            public readonly SemaphoreSlim Gate;
            public readonly object Lock = new object();
            public DateTime NextAllowed = DateTime.MinValue;
            public DateTime CooldownUntil = DateTime.MinValue;
            public int Strikes;
            public HostState(int parallel) { Gate = new SemaphoreSlim(Math.Max(1, parallel), Math.Max(1, parallel)); }
        }

        private static readonly ConcurrentDictionary<string, HostState> _hosts = new ConcurrentDictionary<string, HostState>(StringComparer.OrdinalIgnoreCase);
        private static readonly ThreadLocal<Random> _rnd = new ThreadLocal<Random>(() => new Random(Guid.NewGuid().GetHashCode()));

        public PoliteHandler(HttpMessageHandler inner) : base(inner) { }

        /// <summary>Сайти, які зараз на паузі, для адмінки/логів.</summary>
        public static Dictionary<string, DateTime> Cooldowns() =>
            _hosts.Where(h => h.Value.CooldownUntil > DateTime.Now).ToDictionary(h => h.Key, h => h.Value.CooldownUntil);

        public static void ResetCooldowns() {
            foreach (var h in _hosts.Values) lock (h.Lock) { h.CooldownUntil = DateTime.MinValue; h.Strikes = 0; }
        }

        public static bool IsCoolingDown(string host) =>
            !string.IsNullOrEmpty(host) && _hosts.TryGetValue(host, out var s) && s.CooldownUntil > DateTime.Now;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            string host = request.RequestUri?.Host;
            if (string.IsNullOrEmpty(host)) return await base.SendAsync(request, ct);

            var policy = ScanPolicy.Current;
            bool background = ScanContext.IsBackground;
            var state = _hosts.GetOrAdd(host, _ => new HostState(policy.HostParallel));

            if (background && state.CooldownUntil > DateTime.Now)
                throw new HostCooldownException(host, state.CooldownUntil);

            if (background) await state.Gate.WaitAsync(ct);
            try {
                // Пауза між запитами до одного сайту.
                TimeSpan wait;
                lock (state.Lock) {
                    var now = DateTime.Now;
                    int interval = IntervalFor(host, policy, background);
                    var start = state.NextAllowed > now ? state.NextAllowed : now;
                    wait = start - now;
                    state.NextAllowed = start.AddMilliseconds(interval);
                }
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);

                var res = await base.SendAsync(request, ct);
                Observe(host, state, res, policy);
                return res;
            } finally {
                if (background) state.Gate.Release();
            }
        }

        private static int IntervalFor(string host, ScanPolicy p, bool background) {
            if (p.ApiIntervalMs != null && p.ApiIntervalMs.TryGetValue(host, out int api)) return api;
            if (!background) return p.LiveIntervalMs;
            return p.HostIntervalMs + (p.HostJitterMs > 0 ? _rnd.Value.Next(0, p.HostJitterMs) : 0);
        }

        private static void Observe(string host, HostState s, HttpResponseMessage res, ScanPolicy p) {
            int code = (int)res.StatusCode;
            bool cf = IsCloudflareChallenge(res);

            if (code == 429 || code == 503 || cf) {
                TimeSpan pause;
                lock (s.Lock) {
                    s.Strikes++;
                    var retryAfter = RetryAfter(res);
                    if (cf) pause = TimeSpan.FromMinutes(p.CfCooldownMin);
                    else if (retryAfter.HasValue) pause = retryAfter.Value;
                    else pause = TimeSpan.FromMinutes(Math.Min(p.MaxCooldownMin, p.CooldownMin * Math.Pow(2, Math.Min(6, s.Strikes - 1))));
                    if (pause > TimeSpan.FromMinutes(p.MaxCooldownMin)) pause = TimeSpan.FromMinutes(p.MaxCooldownMin);
                    var until = DateTime.Now + pause;
                    if (until > s.CooldownUntil) s.CooldownUntil = until;
                }
                AppLogger.Log($"[Throttle] 🐢 {host} відповів {code}{(cf ? " (Cloudflare)" : "")}. Фонові запити на паузі до {s.CooldownUntil:HH:mm}.");
            } else if (code < 400) {
                lock (s.Lock) { if (s.Strikes > 0) s.Strikes--; }
            }
        }

        private static bool IsCloudflareChallenge(HttpResponseMessage res) {
            int code = (int)res.StatusCode;
            if (code != 403 && code != 503) return false;
            if (res.Headers.TryGetValues("cf-mitigated", out var m) && m.Any(v => v.Contains("challenge", StringComparison.OrdinalIgnoreCase))) return true;
            return false;
        }

        private static TimeSpan? RetryAfter(HttpResponseMessage res) {
            var ra = res.Headers.RetryAfter;
            if (ra == null) return null;
            if (ra.Delta.HasValue) return ra.Delta.Value;
            if (ra.Date.HasValue) { var d = ra.Date.Value - DateTimeOffset.Now; return d > TimeSpan.Zero ? d : TimeSpan.Zero; }
            return null;
        }
    }

    /// <summary>Спільний HTTP-стек для пошуку: один пул з'єднань замість нового сокета на кожен пошук.</summary>
    public static class ScanHttp
    {
        private static readonly CookieContainer _cookies = new CookieContainer();

        private static readonly HttpMessageHandler _shared = new PoliteHandler(new SocketsHttpHandler {
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = true,
            CookieContainer = _cookies,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 6,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        });

        /// <summary>
        /// Новий HttpClient поверх спільного обробника. Екстрактори змінюють DefaultRequestHeaders (Referer/Origin),
        /// тому кожен пошук має свій HttpClient, але з'єднання й паузи між запитами — спільні.
        /// </summary>
        public static HttpClient CreateClient(TimeSpan? timeout = null) =>
            new HttpClient(_shared, disposeHandler: false) { Timeout = timeout ?? TimeSpan.FromSeconds(15) };

        /// <summary>Обгорнути власний обробник (наприклад, з окремими cookies) у паузи між запитами.</summary>
        public static HttpMessageHandler Wrap(HttpMessageHandler inner) => new PoliteHandler(inner);
    }

    /// <summary>
    /// Важкі фонові задачі (планувальник, черга CSV, обхід TMDb, масове оновлення). Одночасно йде лише одна,
    /// щоб не множити навантаження на сервер і сайти.
    /// </summary>
    public static class ScanJobs
    {
        private static readonly object _lock = new object();
        public static string Current { get; private set; }
        public static DateTime? StartedAt { get; private set; }

        private static int _liveSearches;
        public static int LiveSearches => Volatile.Read(ref _liveSearches);
        internal static void LiveEnter() => Interlocked.Increment(ref _liveSearches);
        internal static void LiveExit() => Interlocked.Decrement(ref _liveSearches);

        /// <summary>Зайняти слот. null — вже йде інша задача (її назва в Current).</summary>
        public static IDisposable TryBegin(string name) {
            lock (_lock) {
                if (Current != null) return null;
                Current = name;
                StartedAt = DateTime.Now;
            }
            ScanContext.MarkBackground();
            return new Release();
        }

        private class Release : IDisposable
        {
            private int _done;
            public void Dispose() {
                if (Interlocked.Exchange(ref _done, 1) == 1) return;
                lock (_lock) { Current = null; StartedAt = null; }
                // Після довгої задачі повертаємо пам'ять системі.
                MemoryGuard.Collect();
            }
        }

        /// <summary>Пауза між тайтлами: item_delay_ms + 0..50% випадково, і поки користувачі шукають — чекаємо їх.</summary>
        public static async Task PaceAsync(CancellationToken ct, int? baseMs = null) {
            var p = ScanPolicy.Current;
            int ms = baseMs ?? p.ItemDelayMs;
            ms += new Random().Next(0, Math.Max(1, ms / 2));
            await Task.Delay(ms, ct);

            var until = DateTime.Now.AddSeconds(p.YieldToUsersMaxSec);
            while (LiveSearches > 0 && DateTime.Now < until) await Task.Delay(1000, ct);

            // Мало вільної пам'яті — чекаємо, поки звільниться, замість того щоб довести сервер до свопу.
            await MemoryGuard.WaitForMemoryAsync(ct);
        }
    }
}
