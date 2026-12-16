using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.SearchEngine.SourceFinder
{
    /// <summary>Налаштування пошуку джерел. Зберігаються в database/Harvester/finder.json.</summary>
    public class FinderSettings
    {
        /// <summary>Ключ Brave Search API (безкоштовний тариф: api-dashboard.search.brave.com). Порожній — лише DuckDuckGo.</summary>
        public string BraveApiKey { get; set; } = "";
        /// <summary>Чи використовувати DuckDuckGo (без ключа, але може показувати капчу).</summary>
        public bool UseDuckDuckGo { get; set; } = true;
        /// <summary>Запити. {title}, {orig}, {year} підставляються з тестових фільмів; запит без них виконується один раз.</summary>
        public List<string> Queries { get; set; } = new List<string> {
            "дивитися онлайн українською",
            "фільми онлайн українською безкоштовно",
            "серіали онлайн українською озвучкою",
            "{title} {year} дивитися онлайн українською",
            "{orig} {year} українською онлайн",
        };
        /// <summary>Скільки нових сайтів перевіряти за один запуск.</summary>
        public int MaxCandidates { get; set; } = 40;
        /// <summary>Не перевіряти повторно сайт, який перевірявся менше N днів тому.</summary>
        public int RecheckDays { get; set; } = 14;
        /// <summary>Домени, які ніколи не перевіряються (додаються до вбудованого списку).</summary>
        public List<string> ExcludeDomains { get; set; } = new List<string>();

        public static string path = "database/Harvester/finder.json";
        private static readonly object _lock = new object();
        private static FinderSettings _current;

        public static FinderSettings Current {
            get {
                lock (_lock) {
                    if (_current != null) return _current;
                    try { if (File.Exists(path)) _current = JsonConvert.DeserializeObject<FinderSettings>(File.ReadAllText(path)); } catch { }
                    return _current ??= new FinderSettings();
                }
            }
        }

        public static void Save(FinderSettings s) {
            lock (_lock) {
                _current = s;
                try {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, JsonConvert.SerializeObject(s, Formatting.Indented));
                } catch { }
            }
        }
    }

    /// <summary>
    /// Пошук нових сайтів через вебпошук (Brave Search API і/або DuckDuckGo HTML) і перевірка кожного через SiteProbe.
    /// Запускається вручну з адмінки; один запуск за раз.
    /// </summary>
    public static class WebDiscovery
    {
        // ---------------- Стан для адмінки ----------------
        public static bool IsRunning { get; private set; }
        public static DateTime? LastRun { get; private set; }
        public static string Stage { get; private set; } = "";
        public static string CurrentDomain { get; private set; } = "";
        public static int Total { get; private set; }
        public static int Done { get; private set; }
        public static int FoundCanAdd { get; private set; }
        public static int FoundNeedsExtractor { get; private set; }
        public static List<string> Errors { get; private set; } = new List<string>();

        private static CancellationTokenSource _cts;
        private static readonly object _runLock = new object();

        /// <summary>Сайти, що не є кінотеатрами з плеєром: пошуковики, соцмережі, бази фільмів, легальні сервіси.</summary>
        private static readonly string[] BuiltInExclude = {
            "google.", "youtube.", "youtu.be", "wikipedia.org", "wikiwand", "imdb.com", "themoviedb.org", "kinopoisk", "kinorium",
            "letterboxd", "rottentomatoes", "metacritic", "facebook.", "instagram.", "tiktok.", "t.me", "telegram.", "twitter.", "x.com",
            "reddit.", "pinterest.", "vk.com", "ok.ru", "duckduckgo.", "bing.com", "yandex.", "brave.com", "megogo.", "sweet.tv",
            "kyivstar.ua", "netflix.com", "primevideo", "apple.com", "disneyplus", "hbomax", "max.com", "takflix", "1plus1.video",
            "teleportal.ua", "oll.tv", "volia", "lanet.tv", "vodafone.ua", "lifecell", "rozetka", "prom.ua", "olx.", "steam",
            "imdb.", "trakt.tv", "justwatch", "kino-teatr.ua", "multiplex.ua", "planetakino", "kinoafisha", "ukr.net", "unian.",
            "pravda.com.ua", "tsn.ua", "rbc.ua", "focus.ua", "obozrevatel", "nv.ua", "suspilne", "24tv.ua", "glavcom", "gazeta.ua",
            "github.", "torrent", "toloka.to", "hurtom.com", "archive.org"
        };

        private const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36";

        private static HttpClient CreateClient() {
            var c = new HttpClient(ScanHttp.Wrap(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true })) { Timeout = TimeSpan.FromSeconds(20) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UA);
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "uk,en;q=0.8");
            return c;
        }

        public static bool Start() {
            lock (_runLock) {
                if (IsRunning) return false;
                IsRunning = true;
                _cts = new CancellationTokenSource();
            }
            var token = _cts.Token;
            Task.Run(async () => {
                ScanContext.MarkBackground();
                try { await RunAsync(token); }
                catch (OperationCanceledException) { AppLogger.Log("[Finder] ⏹️ Пошук джерел зупинено."); }
                catch (Exception ex) { Errors.Add(ex.Message); AppLogger.Log($"[Finder] ❌ {ex.Message}"); }
                finally {
                    LastRun = DateTime.Now;
                    Stage = "Очікує";
                    CurrentDomain = "";
                    IsRunning = false;
                }
            });
            return true;
        }

        public static void Stop() { try { _cts?.Cancel(); } catch { } }

        private static async Task RunAsync(CancellationToken ct) {
            var settings = FinderSettings.Current;
            Errors = new List<string>();
            Total = Done = FoundCanAdd = FoundNeedsExtractor = 0;

            Stage = "Вебпошук";
            AppLogger.Log("[Finder] 🌐 Запущено пошук нових джерел.");
            var candidates = await CollectCandidatesAsync(settings, ct);

            // Відкидаємо відомі сайти і ті, що недавно перевірялись.
            var known = KnownDomains();
            SourceFinderStore.Load();
            var fresh = candidates
                .Where(c => !known.Contains(c.domain))
                .Where(c => !SourceFinderStore.Items.TryGetValue(c.domain, out var old) || (DateTime.Now - old.CheckedAt).TotalDays >= settings.RecheckDays)
                .Take(Math.Max(1, settings.MaxCandidates))
                .ToList();

            Total = fresh.Count;
            AppLogger.Log($"[Finder] Знайдено {candidates.Count} сайтів, нових для перевірки: {fresh.Count}.");

            Stage = "Перевірка сайтів";
            foreach (var (domain, origin, query) in fresh) {
                ct.ThrowIfCancellationRequested();
                CurrentDomain = domain;
                SourceCandidate res;
                using (var one = CancellationTokenSource.CreateLinkedTokenSource(ct)) {
                    one.CancelAfter(TimeSpan.FromMinutes(4));
                    res = await SiteProbe.CheckAsync(domain, null, one.Token);
                }
                ct.ThrowIfCancellationRequested();
                res.Origin = origin;
                res.FoundBy = query;
                SourceFinderStore.Put(res);
                Done++;
                if (res.Status == "can_add") FoundCanAdd++;
                if (res.Status == "needs_extractor") FoundNeedsExtractor++;
                if (res.Status == "can_add" || res.Status == "needs_extractor")
                    AppLogger.Log($"[Finder] ✨ {domain}: {res.Note}");
                // Перевірка сайту — до десятка запитів і, можливо, браузер; між сайтами даємо серверу перепочити.
                await ScanJobs.PaceAsync(ct);
            }

            AppLogger.Log($"[Finder] ✅ Готово: перевірено {Done}, можна додати {FoundCanAdd}, потрібен екстрактор {FoundNeedsExtractor}.");
        }

        /// <summary>Домени, які вже є в config.json (усі балансери).</summary>
        private static HashSet<string> KnownDomains() {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try {
                if (HarvesterConfig.Sites == null || HarvesterConfig.Sites.Count == 0) HarvesterConfig.Load();
                foreach (var b in HarvesterConfig.Sites)
                    foreach (var k in b.Value.Keys)
                        if (HarvesterDomains.IsSiteKey(k)) set.Add(BalancerFingerprints.HostOf(HarvesterDomains.DefaultUrl(k)));
            } catch { }
            return set;
        }

        public static bool IsExcluded(string host, FinderSettings s) {
            if (string.IsNullOrEmpty(host) || !host.Contains('.')) return true;
            string h = host.ToLowerInvariant();
            if (BuiltInExclude.Any(e => h.Contains(e))) return true;
            if (s?.ExcludeDomains != null && s.ExcludeDomains.Any(e => !string.IsNullOrWhiteSpace(e) && h.Contains(e.Trim().ToLowerInvariant()))) return true;
            return false;
        }

        /// <summary>Усі запити з налаштувань, з підставленими тестовими фільмами.</summary>
        public static List<string> ExpandQueries(FinderSettings s) {
            var res = new List<string>();
            foreach (var q in s.Queries ?? new List<string>()) {
                if (string.IsNullOrWhiteSpace(q)) continue;
                if (!q.Contains("{")) { res.Add(q.Trim()); continue; }
                foreach (var t in SiteProbe.DefaultTitles) {
                    string x = q.Replace("{title}", t.Title ?? "").Replace("{orig}", t.Orig ?? "").Replace("{year}", t.Year > 0 ? t.Year.ToString() : "");
                    x = Regex.Replace(x, @"\s+", " ").Trim();
                    if (!res.Contains(x)) res.Add(x);
                }
            }
            return res;
        }

        /// <summary>Домени з видачі пошуковиків у порядку появи (домен, джерело, запит).</summary>
        public static async Task<List<(string domain, string origin, string query)>> CollectCandidatesAsync(FinderSettings s, CancellationToken ct) {
            var res = new List<(string, string, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool useBrave = !string.IsNullOrWhiteSpace(s.BraveApiKey);
            bool useDdg = s.UseDuckDuckGo;
            if (!useBrave && !s.UseDuckDuckGo) { Errors.Add("Не вибрано жодного пошуковика: вкажіть ключ Brave або увімкніть DuckDuckGo"); return res; }

            using (var client = CreateClient()) {
                foreach (var q in ExpandQueries(s)) {
                    ct.ThrowIfCancellationRequested();
                    CurrentDomain = q;
                    var urls = new List<(string url, string origin)>();
                    if (useBrave) {
                        try { foreach (var u in await BraveAsync(client, s.BraveApiKey, q, ct)) urls.Add((u, "brave")); }
                        catch (Exception ex) when (!(ex is OperationCanceledException)) {
                            AddError($"Brave: {ex.Message}");
                            // Ліміт або неправильний ключ — до кінця запуску Brave не чіпаємо.
                            if (ex.Message.Contains("429") || ex.Message.Contains("401") || ex.Message.Contains("422") || ex is HostCooldownException) useBrave = false;
                        }
                    }
                    if (useDdg) {
                        // Паузу між запитами (4 с) тримає PoliteHandler (api_interval_ms у scan_policy.json).
                        try { foreach (var u in await DuckDuckGoAsync(client, q, ct)) urls.Add((u, "duckduckgo")); }
                        catch (Exception ex) when (!(ex is OperationCanceledException)) {
                            AddError($"DuckDuckGo: {ex.Message}");
                            // Після капчі кожен наступний запит лише продовжує блокування — вимикаємо DDG до кінця запуску.
                            if (ex.Message.Contains("капча") || ex is HostCooldownException) useDdg = false;
                        }
                    }
                    if (!useBrave && !useDdg) { AddError("Пошуковики обмежили запити, вебпошук зупинено до наступного запуску"); break; }
                    foreach (var (u, origin) in urls) {
                        string host = BalancerFingerprints.HostOf(u);
                        if (IsExcluded(host, s) || !seen.Add(host)) continue;
                        res.Add((host, origin, q));
                    }
                }
            }
            CurrentDomain = "";
            return res;
        }

        private static void AddError(string e) {
            if (Errors.Count < 20 && !Errors.Contains(e)) Errors.Add(e);
            AppLogger.Log($"[Finder] ⚠️ {e}");
        }

        /// <summary>Brave Search API: адреси з web.results.</summary>
        public static async Task<List<string>> BraveAsync(HttpClient client, string key, string q, CancellationToken ct) {
            var list = new List<string>();
            string url = $"https://api.search.brave.com/res/v1/web/search?q={Uri.EscapeDataString(q)}&count=20&country=UA&search_lang=uk&safesearch=off";
            using (var req = new HttpRequestMessage(HttpMethod.Get, url)) {
                req.Headers.TryAddWithoutValidation("X-Subscription-Token", key.Trim());
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                var r = await client.SendAsync(req, ct);
                string body = await r.Content.ReadAsStringAsync();
                if (!r.IsSuccessStatusCode) throw new Exception($"HTTP {(int)r.StatusCode}" + ((int)r.StatusCode == 401 || (int)r.StatusCode == 422 ? " (перевірте ключ)" : (int)r.StatusCode == 429 ? " (вичерпано ліміт)" : ""));
                var json = JObject.Parse(body);
                foreach (var it in json["web"]?["results"] ?? new JArray()) {
                    string u = it["url"]?.ToString();
                    if (!string.IsNullOrEmpty(u)) list.Add(u);
                }
            }
            return list;
        }

        /// <summary>DuckDuckGo HTML: адреси результатів (з переадресацій //duckduckgo.com/l/?uddg=...).</summary>
        public static async Task<List<string>> DuckDuckGoAsync(HttpClient client, string q, CancellationToken ct) {
            string url = $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(q)}&kl=ua-uk";
            string html = null;
            var r = await client.GetAsync(url, ct);
            if (r.IsSuccessStatusCode) html = await r.Content.ReadAsStringAsync();
            if (string.IsNullOrEmpty(html) || !html.Contains("result__a")) {
                // Капча для запитів із серверів — пробуємо через браузер.
                if (SiteProbe.BrowserFetch != null) {
                    try { html = await SiteProbe.BrowserFetch(url); } catch { }
                }
                if (string.IsNullOrEmpty(html) || !html.Contains("result__a"))
                    throw new Exception(html != null && html.Contains("anomaly") ? "капча (забагато запитів)" : $"порожня відповідь ({(int)r.StatusCode})");
            }
            return ParseDuckDuckGo(html);
        }

        public static List<string> ParseDuckDuckGo(string html) {
            var list = new List<string>();
            foreach (Match m in Regex.Matches(html, @"<a[^>]+class=""result__a""[^>]+href=""([^""]+)""|<a[^>]+href=""([^""]+)""[^>]+class=""result__a""", RegexOptions.IgnoreCase)) {
                string href = WebUtility.HtmlDecode(m.Groups[1].Success && m.Groups[1].Value != "" ? m.Groups[1].Value : m.Groups[2].Value);
                var uddg = Regex.Match(href, @"[?&]uddg=([^&]+)");
                string u = uddg.Success ? Uri.UnescapeDataString(uddg.Groups[1].Value) : href;
                if (u.StartsWith("//")) u = "https:" + u;
                if (u.StartsWith("http") && !u.Contains("duckduckgo.com/y.js")) list.Add(u);
            }
            return list;
        }
    }
}
