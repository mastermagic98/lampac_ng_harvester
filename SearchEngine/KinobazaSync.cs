using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.SearchEngine
{
    /// <summary>Один список Кінобази, з якого беремо тайтли.</summary>
    public class KinobazaSource
    {
        /// <summary>Шлях на сайті, наприклад "dubbed" або "online/netflix?netflix_audio=1".</summary>
        [JsonProperty("path")] public string Path { get; set; }
        [JsonProperty("enabled")] public bool Enabled { get; set; } = true;
        /// <summary>Скільки сторінок брати при щоденному оновленні.</summary>
        [JsonProperty("daily_pages")] public int DailyPages { get; set; } = 1;
        /// <summary>Скільки сторінок брати при повному імпорті (0 — усі).</summary>
        [JsonProperty("full_pages")] public int FullPages { get; set; } = 0;
        /// <summary>Список відсортовано від нових: щоденне оновлення зупиняється на сторінці без нових тайтлів.</summary>
        [JsonProperty("stop_on_known")] public bool StopOnKnown { get; set; }
    }

    public class KinobazaSyncConfig
    {
        [JsonProperty("enabled")] public bool Enabled { get; set; } = true;
        [JsonProperty("base_url")] public string BaseUrl { get; set; } = "https://kinobazaua.com";
        /// <summary>Через скільки днів повторити пошук у TMDb для тайтла, який не вдалося зіставити.</summary>
        [JsonProperty("rematch_days")] public int RematchDays { get; set; } = 7;
        /// <summary>Скільки тайтлів максимум зіставляти з TMDb за один запуск (решта — наступного разу).</summary>
        [JsonProperty("max_matches_per_run")] public int MaxMatchesPerRun { get; set; } = 6000;
        /// <summary>Не додавати в чергу тайтли, які вже є в базі модуля (їх і так оновлює планувальник).</summary>
        [JsonProperty("skip_if_in_db")] public bool SkipIfInDb { get; set; } = true;
        [JsonProperty("sources")] public List<KinobazaSource> Sources { get; set; } = DefaultSources();

        public static List<KinobazaSource> DefaultSources() => new List<KinobazaSource> {
            // Тайтли з українським дублюванням (≈3.4 тис.), нові зверху.
            new KinobazaSource { Path = "dubbed", DailyPages = 5, FullPages = 0, StopOnKnown = true },
            // Netflix з українською доріжкою (≈1.2 тис.).
            new KinobazaSource { Path = "online/netflix?netflix_audio=1", DailyPages = 3, FullPages = 0 },
            // Зараз у кінотеатрах України і скоро в прокаті (одна сторінка кожен).
            new KinobazaSource { Path = "movies/cinema", DailyPages = 1, FullPages = 1 },
            new KinobazaSource { Path = "movies/soon", DailyPages = 1, FullPages = 1 },
        };
    }

    public class KinobazaTitle
    {
        public string Slug { get; set; }
        public string KbId { get; set; }
        public string TitleUa { get; set; }
        public string TitleEn { get; set; }
        public int Year { get; set; }
        public bool IsTv { get; set; }
        public string Poster { get; set; }
        public DateTime? ReleaseDate { get; set; }
        public bool UaAudio { get; set; }
        public List<string> Sources { get; set; } = new List<string>();
        public DateTime FirstSeen { get; set; }
        public DateTime LastSeen { get; set; }

        public long TmdbId { get; set; }
        /// <summary>"poster" — збіг постера в TMDb (надійно), "title" — єдиний збіг назви і року.</summary>
        public string MatchedBy { get; set; }
        public bool MatchedTv { get; set; }
        public DateTime? LastMatchTry { get; set; }
        public DateTime? EnqueuedAt { get; set; }
    }

    public class KinobazaSyncState
    {
        public Dictionary<string, KinobazaTitle> Titles { get; set; } = new Dictionary<string, KinobazaTitle>();
        public DateTime? LastRun { get; set; }
        public DateTime? LastFullImport { get; set; }
    }

    /// <summary>
    /// Синхронізація з kinobazaua.com: тайтли з українською аудіодоріжкою зі списків сайту
    /// зіставляються з TMDb і потрапляють у чергу CSV (вкладка «Kinobaza»).
    /// API в Кінобази немає, тому читаються лише сторінки списків (≈30 тайтлів на сторінку),
    /// окремі сторінки тайтлів не відкриваються. Паузи між запитами — у спільному PoliteHandler (scan_policy.json).
    /// </summary>
    public static class KinobazaSync
    {
        private const string TmdbApiKey = "4ef0d7355d9ffb5151e987764708ce96";
        private static readonly string ConfigPath = "database/Harvester/kinobaza_sync_config.json";
        private static readonly string StatePath = "database/Harvester/kinobaza_sync.json";
        private static readonly object _lock = new object();
        private static KinobazaSyncState _state;
        private static CancellationTokenSource _cts;

        public static bool IsRunning { get; private set; }
        public static string Phase { get; private set; }
        public static int PagesDone { get; private set; }
        public static int PagesTotal { get; private set; }
        public static int LastNewTitles { get; private set; }
        public static int LastMatched { get; private set; }
        public static int LastUnmatched { get; private set; }
        public static int LastEnqueued { get; private set; }
        public static string LastError { get; private set; }
        public static DateTime? LastFinished { get; private set; }

        public static KinobazaSyncConfig LoadConfig() {
            try {
                if (File.Exists(ConfigPath))
                    return JsonConvert.DeserializeObject<KinobazaSyncConfig>(File.ReadAllText(ConfigPath)) ?? new KinobazaSyncConfig();
                var def = new KinobazaSyncConfig();
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ConfigPath));
                File.WriteAllText(ConfigPath, JsonConvert.SerializeObject(def, Formatting.Indented));
                return def;
            } catch { return new KinobazaSyncConfig(); }
        }

        private static KinobazaSyncState State {
            get {
                lock (_lock) {
                    if (_state == null) {
                        try {
                            if (File.Exists(StatePath))
                                _state = JsonConvert.DeserializeObject<KinobazaSyncState>(File.ReadAllText(StatePath));
                        } catch { }
                        _state ??= new KinobazaSyncState();
                    }
                    return _state;
                }
            }
        }

        private static void SaveState() {
            lock (_lock) {
                try {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StatePath));
                    string tmp = StatePath + ".tmp";
                    File.WriteAllText(tmp, JsonConvert.SerializeObject(_state ?? new KinobazaSyncState()));
                    File.Move(tmp, StatePath, true);
                } catch (Exception ex) { AppLogger.Log($"[Kinobaza] ⚠️ Не вдалося зберегти стан: {ex.Message}"); }
            }
        }

        /// <summary>Підсумок для адмінки.</summary>
        public static object GetStats() {
            var s = State;
            List<KinobazaTitle> all;
            lock (_lock) { all = s.Titles.Values.ToList(); }
            var today = DateTime.Today;
            return new {
                enabled = LoadConfig().Enabled,
                isRunning = IsRunning,
                phase = Phase,
                pagesDone = PagesDone,
                pagesTotal = PagesTotal,
                lastRun = s.LastRun,
                lastFullImport = s.LastFullImport,
                lastFinished = LastFinished,
                lastNewTitles = LastNewTitles,
                lastMatched = LastMatched,
                lastUnmatched = LastUnmatched,
                lastEnqueued = LastEnqueued,
                lastError = LastError,
                total = all.Count,
                withUaAudio = all.Count(t => t.UaAudio),
                matched = all.Count(t => t.TmdbId > 0),
                unmatched = all.Count(t => t.UaAudio && t.TmdbId == 0 && t.LastMatchTry != null),
                enqueued = all.Count(t => t.EnqueuedAt != null),
                waitingRelease = all.Count(t => t.UaAudio && t.EnqueuedAt == null && t.ReleaseDate != null && t.ReleaseDate.Value.Date > today),
                waitingUaAudio = all.Count(t => !t.UaAudio),
                unmatchedList = all.Where(t => t.UaAudio && t.TmdbId == 0 && t.LastMatchTry != null)
                                   .OrderByDescending(t => t.FirstSeen).Take(50)
                                   .Select(t => new { t.Slug, t.TitleUa, t.TitleEn, t.Year, t.IsTv })
            };
        }

        public static void Stop() {
            if (IsRunning) { _cts?.Cancel(); AppLogger.Log("[Kinobaza] 🛑 Синхронізацію зупинено користувачем."); }
        }

        /// <summary>Щоденний запуск із планувальника (HarvesterScheduler.ExtraDailyJobs).</summary>
        public static Task DailyJob(CancellationToken ct) {
            var cfg = LoadConfig();
            if (!cfg.Enabled) return Task.CompletedTask;
            // Перший запуск — повний імпорт, далі — лише нові сторінки.
            return RunAsync(State.LastFullImport == null, ct);
        }

        /// <summary>
        /// full=true — пройти всі сторінки списків (перший імпорт, ≈ 160 запитів до сайту);
        /// full=false — лише перші сторінки (щоденне оновлення, 5–10 запитів).
        /// </summary>
        public static async Task RunAsync(bool full, CancellationToken outer = default) {
            using var slot = ScanJobs.TryBegin("kinobaza_sync");
            if (slot == null) {
                AppLogger.Log($"[Kinobaza] ⏳ Синхронізацію відкладено: зараз виконується «{ScanJobs.Current}».");
                return;
            }

            _cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
            var ct = _cts.Token;
            IsRunning = true;
            LastError = null; LastNewTitles = 0; LastMatched = 0; LastUnmatched = 0; LastEnqueued = 0;
            PagesDone = 0; PagesTotal = 0;
            var cfg = LoadConfig();
            var state = State;

            try {
                AppLogger.Log($"[Kinobaza] 🚀 {(full ? "Повний імпорт" : "Оновлення")} з {cfg.BaseUrl}...");
                using var client = ScanHttp.CreateClient(TimeSpan.FromSeconds(60));
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "uk-UA,uk;q=0.9");

                // 1. Списки Кінобази.
                Phase = "lists";
                foreach (var src in cfg.Sources.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Path))) {
                    ct.ThrowIfCancellationRequested();
                    await SyncSourceAsync(client, cfg, src, full, state, ct);
                }

                // 2. Зіставлення з TMDb (тільки нові/незіставлені тайтли з українським аудіо).
                Phase = "tmdb";
                await MatchPendingAsync(client, cfg, state, ct);

                // 3. Додавання в чергу CSV.
                Phase = "enqueue";
                LastEnqueued = EnqueueReady(cfg, state);

                state.LastRun = DateTime.Now;
                if (full) state.LastFullImport = DateTime.Now;
                AppLogger.Log($"[Kinobaza] ✅ Готово: нових тайтлів {LastNewTitles}, зіставлено з TMDb {LastMatched}, не знайдено {LastUnmatched}, додано в чергу {LastEnqueued}.");
            }
            catch (OperationCanceledException) { LastError = "Зупинено"; }
            catch (HostCooldownException ex) {
                LastError = ex.Message;
                AppLogger.Log($"[Kinobaza] ⏸️ {ex.Message}. Продовжимо наступного разу.");
            }
            catch (Exception ex) {
                LastError = ex.Message;
                AppLogger.Log($"[Kinobaza] ❌ Помилка: {ex.Message}");
            }
            finally {
                SaveState();
                IsRunning = false;
                Phase = null;
                LastFinished = DateTime.Now;
            }
        }

        private static string PageUrl(KinobazaSyncConfig cfg, string path, int page) {
            string url = cfg.BaseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
            if (page > 1) url += (url.Contains('?') ? "&" : "?") + "page=" + page;
            return url;
        }

        private static async Task SyncSourceAsync(HttpClient client, KinobazaSyncConfig cfg, KinobazaSource src, bool full, KinobazaSyncState state, CancellationToken ct) {
            int limit = full ? src.FullPages : src.DailyPages;
            int lastPage = 1;
            int added = 0;

            for (int page = 1; ; page++) {
                ct.ThrowIfCancellationRequested();
                if (limit > 0 && page > limit) break;
                if (page > lastPage) break;

                string url = PageUrl(cfg, src.Path, page);
                using var res = await client.GetAsync(url, ct);
                if (!res.IsSuccessStatusCode) {
                    // 429/503/Cloudflare: PoliteHandler уже поставив сайт на паузу, далі не йдемо.
                    throw new Exception($"{url}: HTTP {(int)res.StatusCode}");
                }
                string html = await res.Content.ReadAsStringAsync(ct);
                if (html.Contains("cf-chl-") || html.Contains("challenge-platform"))
                    throw new Exception($"{url}: сторінка захисту Cloudflare");

                lastPage = Math.Max(lastPage, ParseLastPage(html));
                PagesTotal = Math.Max(PagesTotal, PagesDone + 1 + Math.Max(0, (limit > 0 ? Math.Min(limit, lastPage) : lastPage) - page));

                var items = ParseList(html);
                int pageNew = 0;
                var now = DateTime.Now;
                lock (_lock) {
                    foreach (var it in items) {
                        if (state.Titles.TryGetValue(it.Slug, out var known)) {
                            known.LastSeen = now;
                            if (!known.Sources.Contains(src.Path)) known.Sources.Add(src.Path);
                            if (it.UaAudio && !known.UaAudio) { known.UaAudio = true; pageNew++; }
                            if (it.ReleaseDate != null) known.ReleaseDate = it.ReleaseDate;
                            if (!string.IsNullOrEmpty(it.Poster)) known.Poster = it.Poster;
                            if (string.IsNullOrEmpty(known.KbId)) known.KbId = it.KbId;
                        } else {
                            it.FirstSeen = now; it.LastSeen = now;
                            it.Sources.Add(src.Path);
                            state.Titles[it.Slug] = it;
                            pageNew++;
                        }
                    }
                }
                added += pageNew;
                LastNewTitles += pageNew;
                PagesDone++;

                if (items.Count == 0) {
                    AppLogger.Log($"[Kinobaza] ⚠️ {url}: не знайдено жодного тайтла (змінилась верстка?).");
                    break;
                }
                if (!full && src.StopOnKnown && pageNew == 0) break;
                if (PagesDone % 10 == 0) SaveState();
            }

            AppLogger.Log($"[Kinobaza] 📄 {src.Path}: нових/оновлених тайтлів {added}.");
        }

        // ---------- Розбір HTML ----------

        private static readonly Regex RxItemStart = new Regex(@"<div class=""mb-4 d-md-none", RegexOptions.Compiled);
        private static readonly Regex RxSlug = new Regex(@"href=""/titles/([^""/?#]+)""", RegexOptions.Compiled);
        private static readonly Regex RxKbId = new Regex(@"data-id=""(\d+)""", RegexOptions.Compiled);
        private static readonly Regex RxNameItemprop = new Regex(@"itemprop=""name"">([^<]+)<", RegexOptions.Compiled);
        private static readonly Regex RxNameBold = new Regex(@"<b>([^<]+)</b>\s*<small class=""text-muted"">\((\d{4})\)", RegexOptions.Compiled);
        private static readonly Regex RxOrig = new Regex(@"<h4 class=""text-muted h6[^""]*"">([^<]+)</h4>", RegexOptions.Compiled);
        private static readonly Regex RxYear = new Regex(@"<small class=""text-muted"">\((\d{4})\)</small>", RegexOptions.Compiled);
        private static readonly Regex RxPoster = new Regex(@"/t/p/(?:w\d+|original)(/[A-Za-z0-9_-]+\.(?:jpg|jpeg|png|webp))", RegexOptions.Compiled);
        private static readonly Regex RxDate = new Regex(@"itemprop=""datePublished""\s+content=""(\d{4}-\d{2}-\d{2})""", RegexOptions.Compiled);
        private static readonly Regex RxSeries = new Regex(@">\s*Серіал\s*<small", RegexOptions.Compiled);
        private static readonly Regex RxPage = new Regex(@"class=""page-link""[^>]*href=""[^""]*[?&](?:amp;)?page=(\d+)", RegexOptions.Compiled);

        public static int ParseLastPage(string html) {
            int max = 1;
            foreach (Match m in RxPage.Matches(html))
                if (int.TryParse(m.Groups[1].Value, out int p) && p > max) max = p;
            return max;
        }

        /// <summary>Тайтли зі сторінки списку. Кожен тайтл на сторінці — мобільний блок і десктопний блок, беремо обидва.</summary>
        public static List<KinobazaTitle> ParseList(string html) {
            var list = new List<KinobazaTitle>();
            var starts = RxItemStart.Matches(html).Select(m => m.Index).ToList();
            for (int i = 0; i < starts.Count; i++) {
                int end = i + 1 < starts.Count ? starts[i + 1] : html.Length;
                string seg = html.Substring(starts[i], end - starts[i]);

                var slug = RxSlug.Match(seg);
                if (!slug.Success) continue;

                string titleUa = null; int year = 0;
                var mName = RxNameItemprop.Match(seg);
                if (mName.Success) titleUa = mName.Groups[1].Value;
                var mBold = RxNameBold.Match(seg);
                if (titleUa == null && mBold.Success) titleUa = mBold.Groups[1].Value;
                var mYear = RxYear.Match(seg);
                if (mYear.Success) int.TryParse(mYear.Groups[1].Value, out year);
                else if (mBold.Success) int.TryParse(mBold.Groups[2].Value, out year);

                var mOrig = RxOrig.Match(seg);
                var mDate = RxDate.Match(seg);
                DateTime? date = null;
                if (mDate.Success && DateTime.TryParse(mDate.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)) date = d;

                titleUa = Clean(titleUa);
                string titleEn = mOrig.Success ? Clean(mOrig.Groups[1].Value) : null;
                if (string.IsNullOrEmpty(titleUa)) continue;

                list.Add(new KinobazaTitle {
                    Slug = slug.Groups[1].Value,
                    KbId = RxKbId.Match(seg) is var k && k.Success ? k.Groups[1].Value : "",
                    TitleUa = titleUa,
                    TitleEn = string.IsNullOrEmpty(titleEn) ? titleUa : titleEn,
                    Year = year,
                    IsTv = RxSeries.IsMatch(seg),
                    Poster = RxPoster.Match(seg) is var p && p.Success ? p.Groups[1].Value : null,
                    ReleaseDate = date,
                    UaAudio = seg.Contains("✓ укр. аудіо") || seg.Contains("&#10003; укр. аудіо")
                });
            }
            // Дублі в межах сторінки (на випадок зміни верстки).
            return list.GroupBy(x => x.Slug).Select(g => g.First()).ToList();
        }

        private static string Clean(string s) => string.IsNullOrWhiteSpace(s) ? null : Regex.Replace(WebUtility.HtmlDecode(s), @"\s+", " ").Trim();

        // ---------- Зіставлення з TMDb ----------

        private static async Task MatchPendingAsync(HttpClient client, KinobazaSyncConfig cfg, KinobazaSyncState state, CancellationToken ct) {
            var now = DateTime.Now;
            List<KinobazaTitle> pending;
            lock (_lock) {
                pending = state.Titles.Values
                    .Where(t => t.UaAudio && t.TmdbId == 0 && (t.LastMatchTry == null || (now - t.LastMatchTry.Value).TotalDays >= cfg.RematchDays))
                    .OrderByDescending(t => t.FirstSeen)
                    .Take(Math.Max(1, cfg.MaxMatchesPerRun))
                    .ToList();
            }
            if (pending.Count == 0) return;
            AppLogger.Log($"[Kinobaza] 🔎 Зіставлення з TMDb: {pending.Count} тайтлів...");

            PagesDone = 0; PagesTotal = pending.Count;
            foreach (var t in pending) {
                ct.ThrowIfCancellationRequested();
                try {
                    var (id, isTv, how) = await MatchAsync(client, t, ct);
                    lock (_lock) {
                        t.LastMatchTry = DateTime.Now;
                        if (id > 0) { t.TmdbId = id; t.MatchedTv = isTv; t.MatchedBy = how; }
                    }
                    if (id > 0) LastMatched++; else LastUnmatched++;
                }
                catch (OperationCanceledException) { throw; }
                catch (HostCooldownException) { throw; }
                catch (Exception ex) { AppLogger.Log($"[Kinobaza] ⚠️ TMDb для «{t.TitleUa}»: {ex.Message}"); }
                PagesDone++;
                if (PagesDone % 50 == 0) SaveState();
            }
        }

        private static string Norm(string s) => string.IsNullOrEmpty(s) ? "" : Regex.Replace(s.ToLowerInvariant().Replace('ё', 'е'), @"[^\p{L}\p{Nd}]+", "");

        private static async Task<JArray> SearchTmdbAsync(HttpClient client, bool tv, string query, int year, CancellationToken ct) {
            string url = $"https://api.themoviedb.org/3/search/{(tv ? "tv" : "movie")}?api_key={TmdbApiKey}&language=uk-UA&include_adult=false&query={Uri.EscapeDataString(query)}";
            if (year > 0) url += tv ? $"&first_air_date_year={year}" : $"&year={year}";
            using var res = await client.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) throw new Exception($"TMDb HTTP {(int)res.StatusCode}");
            var j = JObject.Parse(await res.Content.ReadAsStringAsync(ct));
            return j["results"] as JArray ?? new JArray();
        }

        /// <summary>
        /// Постери на Кінобазі — це файли TMDb (українська версія постера), тому пошук з language=uk-UA
        /// і збіг poster_path дає надійне зіставлення. Якщо постер не збігся — рахуємо бали за назви, рік і тип і беремо явного лідера.
        /// </summary>
        public static async Task<(long id, bool isTv, string how)> MatchAsync(HttpClient client, KinobazaTitle t, CancellationToken ct) {
            var queries = new List<string> { t.TitleEn, t.TitleUa }.Where(q => !string.IsNullOrWhiteSpace(q)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string nUa = Norm(t.TitleUa), nEn = Norm(t.TitleEn);
            var candidates = new Dictionary<string, (long id, bool tv, int score, double pop)>();

            foreach (bool tv in new[] { t.IsTv, !t.IsTv }) {
                foreach (int year in t.Year > 0 ? new[] { t.Year, 0 } : new[] { 0 }) {
                    foreach (var q in queries) {
                        var results = await SearchTmdbAsync(client, tv, q, year, ct);
                        foreach (var r in results.OfType<JObject>()) {
                            long id = r["id"]?.Value<long>() ?? 0;
                            if (id <= 0) continue;
                            if (!string.IsNullOrEmpty(t.Poster) && string.Equals(r["poster_path"]?.ToString(), t.Poster, StringComparison.Ordinal))
                                return (id, tv, "poster");

                            string date = r[tv ? "first_air_date" : "release_date"]?.ToString();
                            int ry = date != null && date.Length >= 4 && int.TryParse(date.Substring(0, 4), out int yy) ? yy : 0;
                            if (t.Year > 0 && ry > 0 && Math.Abs(ry - t.Year) > 1) continue;

                            string rUa = Norm(r[tv ? "name" : "title"]?.ToString());
                            string rOrig = Norm(r[tv ? "original_name" : "original_title"]?.ToString());
                            bool uaOk = nUa.Length > 0 && (rUa == nUa || rOrig == nUa);
                            bool enOk = nEn.Length > 0 && nEn != nUa && (rOrig == nEn || rUa == nEn);
                            if (!uaOk && !enOk) continue;

                            // Бали: назва укр. +2, оригінальна +2, точний рік +1, тип (фільм/серіал) як на Кінобазі +1.
                            int score = (uaOk ? 2 : 0) + (enOk ? 2 : 0) + (t.Year > 0 && ry == t.Year ? 1 : 0) + (tv == t.IsTv ? 1 : 0);
                            double pop = r["popularity"]?.Value<double>() ?? 0;
                            string key = (tv ? "tv" : "movie") + id;
                            if (!candidates.TryGetValue(key, out var old) || old.score < score) candidates[key] = (id, tv, score, pop);
                        }
                    }
                    // Знайшли кандидатів з роком — без року не шукаємо (там лише більше схожих назв).
                    if (candidates.Count > 0) break;
                }
                if (candidates.Count > 0) break;
            }

            if (candidates.Count == 0) return (0, false, null);
            var ranked = candidates.Values.OrderByDescending(c => c.score).ThenByDescending(c => c.pop).ToList();
            var best = ranked[0];
            if (ranked.Count == 1)
                return best.score >= 3 ? (best.id, best.tv, "title") : (0, false, null);

            var second = ranked[1];
            if (best.score >= 4 && best.score > second.score) return (best.id, best.tv, "title");
            // Однакові бали: беремо, лише якщо тайтл значно популярніший (дубльовані релізи зазвичай помітні в TMDb).
            if (best.score >= 4 && best.pop >= 5 * Math.Max(0.1, second.pop)) return (best.id, best.tv, "title_popular");
            return (0, false, null);
        }

        // ---------- Черга ----------

        private static int EnqueueReady(KinobazaSyncConfig cfg, KinobazaSyncState state) {
            var today = DateTime.Today;
            var inQueue = new HashSet<long>(HarvesterScheduler.GetCsvBase().Select(x => x.TmdbId));
            var batch = new List<CsvItem>();
            var marked = new List<KinobazaTitle>();

            lock (_lock) {
                foreach (var t in state.Titles.Values) {
                    if (!t.UaAudio || t.TmdbId <= 0 || t.EnqueuedAt != null) continue;
                    // Ще не вийшов — додамо в чергу після дати релізу, щоб не шукати на сайтах те, чого там ще немає.
                    if (t.ReleaseDate != null && t.ReleaseDate.Value.Date > today) continue;

                    marked.Add(t);
                    if (inQueue.Contains(t.TmdbId)) continue;
                    if (cfg.SkipIfInDb && HarvesterDB.GetEntry(t.TmdbId, t.MatchedTv) != null) continue;

                    batch.Add(new CsvItem {
                        KinobazaId = string.IsNullOrEmpty(t.KbId) ? t.Slug : t.KbId,
                        TmdbId = t.TmdbId,
                        ImdbId = "",
                        TitleUa = t.TitleUa,
                        TitleEn = t.TitleEn,
                        Year = t.Year,
                        ContentType = t.MatchedTv ? "tv" : "movie",
                        AddedAt = DateTime.Now,
                        IsProcessed = false
                    });
                }
                foreach (var t in marked) t.EnqueuedAt = DateTime.Now;
            }

            int added = batch.Count > 0 ? HarvesterScheduler.EnqueueCsvItems(batch) : 0;
            return added;
        }
    }
}
