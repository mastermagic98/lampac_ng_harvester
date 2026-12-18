using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors;

namespace KMM.Harvester.SearchEngine
{
    public static partial class BruteForcer
    {
        private static readonly ConcurrentDictionary<string, DateTime> _deadSites = new ConcurrentDictionary<string, DateTime>();

        /// <summary>
        /// Підміна набору увімкнених сайтів лише для поточного async-потоку (тест одного сайту).
        /// Раніше тест вимикав сайти в глобальному HarvesterConfig.Sites, і під час тесту пошуки користувачів
        /// та фонові задачі нічого не знаходили й записували NOT_FOUND.
        /// </summary>
        public static readonly AsyncLocal<Dictionary<string, Dictionary<string, bool>>> SitesOverride = new AsyncLocal<Dictionary<string, Dictionary<string, bool>>>();

        // Однакові пошуки, що вже йдуть (кілька користувачів відкрили одну картку) — чекаємо той самий результат.
        private static readonly ConcurrentDictionary<string, Task<bool>> _inFlight = new ConcurrentDictionary<string, Task<bool>>();
        private static SemaphoreSlim _liveSlots;
        private static int _liveSlotsSize;

        private static SemaphoreSlim LiveSlots() {
            int n = Math.Max(1, ScanPolicy.Current.LiveParallelSearches);
            if (_liveSlots == null || _liveSlotsSize != n) { _liveSlots = new SemaphoreSlim(n, n); _liveSlotsSize = n; }
            return _liveSlots;
        }

        public static void ResetDeadSites() {
            _deadSites.Clear();
        }

        /// <summary>Балансери розділу «Аніме» (аніме й азійські дорами). Перші три мають екстрактори.</summary>
        public static readonly string[] AnimeBalancers = { "AnimeON", "Mikai", "BamBoo", "Kodik", "Anixart", "AnimeLib", "Shikimori" };

        public static string GetBalancerCategory(string balancer) {
            string custom = CustomBalancers.GetCategory(balancer);
            if (custom != null) return custom;
            var ua = new[] { "Teleportal", "1plus1", "VidLink", "Liveam", "DTube" };
            if (ua.Contains(balancer, StringComparer.OrdinalIgnoreCase)) return "ua";
            if (AnimeBalancers.Contains(balancer, StringComparer.OrdinalIgnoreCase)) return "anime";
            return "world";
        }

        private static bool IsSiteActive(string balancer, Dictionary<string, Dictionary<string, bool>> activeSites) {
            var key = activeSites.Keys.FirstOrDefault(k => k.Equals(balancer, StringComparison.OrdinalIgnoreCase));
            if (key != null) return activeSites[key].Values.Any(v => v == true);
            return false;
        }

        private static bool IsDomainDead(string domain) {
            if (_deadSites.TryGetValue(domain, out var deadUntil)) {
                if (DateTime.Now < deadUntil) {
                    AppLogger.Log($"[BruteForcer] ⏳ Пропуск {domain} (тимчасово недоступний до {deadUntil:HH:mm})");
                    return true;
                }
                _deadSites.TryRemove(domain, out _);
            }
            return false;
        }

        /// <summary>Фоновий пошук пропускає сайт, який зараз обмежив нам запити (429/Cloudflare).</summary>
        private static bool IsCoolingDown(string domain) {
            if (!ScanContext.IsBackground) return false;
            string host = Uri.TryCreate(domain.StartsWith("http") ? domain : "https://" + domain, UriKind.Absolute, out var u) ? u.Host : domain;
            if (!PoliteHandler.IsCoolingDown(host)) return false;
            AppLogger.Log($"[BruteForcer] 🐢 Пропуск {host}: сайт обмежив запити, чекаємо.");
            return true;
        }

        private static void MarkDomainDead(string domain) {
            var until = DateTime.Now.AddHours(2);
            _deadSites[domain] = until;
            AppLogger.Log($"[BruteForcer] 🛑 Сайт {domain} не відповідає. Блокування запитів до {until:HH:mm}");
        }

        /// <summary>Увімкнені сайти балансера (ключі з config.json без службових ключів на кшталт enable_balancer).</summary>
        private static List<string> GetActiveSiteKeys(Dictionary<string, Dictionary<string, bool>> activeSites, string providerName) {
            var res = new List<string>();
            if (activeSites.TryGetValue(providerName, out var sites)) {
                foreach (var site in sites.Where(s => s.Value)) {
                    if (HarvesterDomains.IsSiteKey(site.Key)) res.Add(site.Key);
                }
            }
            return res;
        }

        private static string RemoveSuffix(string input) {
            if (string.IsNullOrWhiteSpace(input)) return input;
            return Regex.Replace(input, @"\s+(?:\d+|I{1,3}|IV|VI{1,3}|IX|X)$", "", RegexOptions.IgnoreCase).Trim();
        }

        /// <summary>
        /// Розділ «Аніме»: AnimeON і Mikai (українське аніме, плеєр Ashdi) — лише для анімації;
        /// BamBoo (азійські дорами українською) — для будь-якого тайтлу цього розділу.
        /// Сайт, що не відповідає (5xx/403/Cloudflare), ставимо на паузу і не пишемо NOT_FOUND.
        /// </summary>
        private static async Task<bool> SearchAnimeAsync(HttpClient client, Dictionary<string, Dictionary<string, bool>> activeSites, string title, string origTitle, int year, long tmdbId, bool isTv, string imdbId, bool animation, string targetBalancer)
        {
            var providers = new List<string>();
            if (animation) { providers.Add("AnimeON"); providers.Add("Mikai"); }
            providers.Add("BamBoo");
            providers = providers.Where(p => IsSiteActive(p, activeSites) && (string.IsNullOrEmpty(targetBalancer) || p.Equals(targetBalancer, StringComparison.OrdinalIgnoreCase))).ToList();
            if (providers.Count == 0) return false;

            // Англійська назва та IMDb з TMDB: японські/корейські оригінальні назви джерела часто не знаходять.
            var q = new Extractors.Anime.AnimeQuery { Title = title, OrigTitle = origTitle, ImdbId = imdbId, Year = year, IsTv = isTv };
            if (tmdbId > 0) {
                try {
                    var en = JObject.Parse(await client.GetStringAsync($"https://api.themoviedb.org/3/{(isTv ? "tv" : "movie")}/{tmdbId}?api_key=4ef0d7355d9ffb5151e987764708ce96&language=en-US&append_to_response=external_ids"));
                    q.EnTitle = isTv ? en["name"]?.ToString() : en["title"]?.ToString();
                    if (string.IsNullOrEmpty(q.ImdbId)) q.ImdbId = en["external_ids"]?["imdb_id"]?.ToString();
                    if (string.IsNullOrEmpty(q.OrigTitle)) q.OrigTitle = isTv ? en["original_name"]?.ToString() : en["original_title"]?.ToString();
                } catch { }
            }
            if (q.ImdbId != null && !q.ImdbId.StartsWith("tt")) q.ImdbId = null;

            AppLogger.Log($"[СТАРТ] Аніме-пошук '{q.EnTitle ?? q.OrigTitle ?? title}' (ID: {tmdbId}) у: {string.Join(", ", providers)}");
            bool any = false;
            foreach (var providerName in providers) {
                var entry = HarvesterDB.GetEntry(tmdbId, isTv);
                if (entry != null && entry.Balancers.TryGetValue(providerName, out var have)) {
                    if (have != "NOT_FOUND") { any = true; continue; }
                    if ((DateTime.Now - entry.UpdatedAt).TotalDays < 7) continue;
                }

                bool found = false, attempted = false;
                foreach (var siteKey in GetActiveSiteKeys(activeSites, providerName)) {
                    if (found) break;
                    string domain = await HarvesterDomains.ResolveAsync(siteKey, IsDomainDead, force: !string.IsNullOrEmpty(targetBalancer));
                    if (string.IsNullOrEmpty(domain)) continue;
                    if (!string.IsNullOrEmpty(targetBalancer)) _deadSites.TryRemove(domain, out _);
                    else if (IsDomainDead(domain)) continue;
                    if (IsCoolingDown(domain)) continue;

                    try {
                        if (providerName == "AnimeON") found = await new Extractors.Anime.AnimeOnExtractor(client).ExtractAsync(domain, q, tmdbId);
                        else if (providerName == "Mikai") found = await new Extractors.Anime.MikaiExtractor(client).ExtractAsync(domain, q, tmdbId);
                        else if (providerName == "BamBoo") found = await new Extractors.Anime.BamBooExtractor(client).ExtractAsync(domain, q, tmdbId);
                        attempted = true;
                    }
                    catch (Extractors.Anime.SourceDownException ex) { AppLogger.Log($"[{providerName}] ⚠️ {domain}: {ex.Message}"); MarkDomainDead(domain); }
                    catch (Exception ex) { AppLogger.Log($"[BruteForcer] ❌ {providerName} Помилка: {ex.Message}"); attempted = true; }
                }

                if (found) { any = true; AppLogger.Log($"[BruteForcer] ✅ [{providerName}] Успішно отримано контент"); }
                else if (attempted) HarvesterDB.MarkNotFound(tmdbId, title, year, providerName, isTv);
            }
            return any;
        }

        public static Task<bool> SearchAsync(string title, string origTitle, int year, long tmdbId, bool isTv, string imdbId, string forceCategory = null, string targetBalancer = null)
        {
            // Тест сайту (з підміною набору сайтів) не об'єднуємо з іншими пошуками.
            if (SitesOverride.Value != null || tmdbId <= 0)
                return RunAsync(title, origTitle, year, tmdbId, isTv, imdbId, forceCategory, targetBalancer);

            string key = $"{(isTv ? "tv" : "movie")}_{tmdbId}|{forceCategory}|{targetBalancer}";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var existing = _inFlight.GetOrAdd(key, tcs.Task);
            if (existing != tcs.Task) return existing;

            return RunShared();

            async Task<bool> RunShared() {
                try {
                    bool r = await RunAsync(title, origTitle, year, tmdbId, isTv, imdbId, forceCategory, targetBalancer);
                    tcs.TrySetResult(r);
                    return r;
                } catch (Exception ex) {
                    tcs.TrySetException(ex);
                    throw;
                } finally {
                    _inFlight.TryRemove(key, out _);
                }
            }
        }

        private static async Task<bool> RunAsync(string title, string origTitle, int year, long tmdbId, bool isTv, string imdbId, string forceCategory, string targetBalancer)
        {
            // Пошуки користувачів: не більше live_parallel_searches одночасно, і фонові задачі поступаються їм.
            bool live = !ScanContext.IsBackground;
            SemaphoreSlim slots = null;
            if (live) {
                ScanJobs.LiveEnter();
                slots = LiveSlots();
                await slots.WaitAsync();
            }
            try {
                return await SearchCoreAsync(title, origTitle, year, tmdbId, isTv, imdbId, forceCategory, targetBalancer);
            } finally {
                if (live) { slots.Release(); ScanJobs.LiveExit(); }
            }
        }

        private static async Task<bool> SearchCoreAsync(string title, string origTitle, int year, long tmdbId, bool isTv, string imdbId, string forceCategory, string targetBalancer)
        {
            try {
                var activeSites = SitesOverride.Value ?? HarvesterConfig.Sites;
                if (activeSites.Count == 0 || activeSites.All(x => !x.Value.Any(v => v.Value))) return false;

                using var client = ScanHttp.CreateClient(TimeSpan.FromSeconds(15));

                client.DefaultRequestHeaders.Clear();
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8");
                client.DefaultRequestHeaders.Add("Accept-Language", "uk,en;q=0.9");

                bool tmdbIsAnime = false;
                bool tmdbIsAnimation = false;
                bool tmdbIsUaLocal = false;
                bool ignoreBlocks = forceCategory == "ignore_blocks";

                if (tmdbId > 0) {
                    try {
                        string tmdbUrl = $"https://api.themoviedb.org/3/{(isTv ? "tv" : "movie")}/{tmdbId}?api_key=4ef0d7355d9ffb5151e987764708ce96&language=uk-UA";
                        var details = JObject.Parse(await client.GetStringAsync(tmdbUrl));

                        if (details["adult"]?.Value<bool>() == true) {
                            AppLogger.Log($"[BruteForcer] 🚫 Блокування (Adult 18+): {title}");
                            return false;
                        }

                        string titleUa = isTv ? details["name"]?.ToString() : details["title"]?.ToString();
                        string originalName = isTv ? details["original_name"]?.ToString() : details["original_title"]?.ToString();

                        if (string.IsNullOrEmpty(origTitle)) origTitle = originalName;

                        bool hasUaTranslation = titleUa != originalName || Regex.IsMatch(titleUa ?? "", @"[а-яА-ЯіїєґІЇЄҐ]") || Regex.IsMatch(titleUa ?? "", @"^\d+$");

                        if (!hasUaTranslation && !ignoreBlocks) {
                            AppLogger.Log($"[BruteForcer] ⏭️ Пропуск (немає укр. перекладу): {originalName}");
                            return false;
                        }

                        string originalLanguage = details["original_language"]?.ToString();
                        var genres = details["genres"] as JArray;
                        var originCountries = details["origin_country"] as JArray;

                        var forbiddenLangs = new[] { "ru", "be", "th", "hi", "ta", "te", "kn", "mr", "pa", "ur", "ar", "zh", "ko", "ja" };
                        var forbiddenCountries = new[] { "RU", "BY", "TH", "IN", "PK", "AE", "SA", "EG", "IQ", "SY", "SG", "CN" };

                        if (forbiddenLangs.Contains(originalLanguage) || (originCountries != null && originCountries.Any(c => forbiddenCountries.Contains(c.ToString())))) {
                            if (originalLanguage == "ja" || originalLanguage == "ko") {
                                tmdbIsAnime = true;
                            } else if (!ignoreBlocks) {
                                AppLogger.Log($"[BruteForcer] 🚫 Блокування (Заборонена країна/мова): {titleUa}");
                                return false;
                            }
                        }

                        bool isAnimation = genres != null && genres.Any(g => g["id"]?.Value<int>() == 16);
                        tmdbIsAnimation = isAnimation;
                        if (isAnimation && originalLanguage == "ja") tmdbIsAnime = true;

                        if (originalLanguage == "uk" || (originCountries != null && originCountries.Any(c => c.ToString() == "UA"))) tmdbIsUaLocal = true;

                    } catch { }
                }

                if (tmdbIsUaLocal) {
                    forceCategory = "ua";
                }

                bool isAnime = forceCategory == "anime" || (string.IsNullOrEmpty(forceCategory) && tmdbIsAnime);
                bool isUaLocal = forceCategory == "ua" || (string.IsNullOrEmpty(forceCategory) && tmdbIsUaLocal);
                bool isWorld = forceCategory == "world" || forceCategory == "ignore_blocks" || (string.IsNullOrEmpty(forceCategory) && !tmdbIsAnime && !tmdbIsUaLocal);

                if (forceCategory == "ua") {
                    isUaLocal = true;
                    isAnime = false;
                    isWorld = false;
                } else if (forceCategory == "world") {
                    isWorld = true;
                    isAnime = false;
                    isUaLocal = false;
                }

                bool animeFound = false;
                if (isAnime) {
                    // Аніме (і корейські/японські дорами) — окремі джерела розділу «Аніме».
                    bool animation = tmdbIsAnimation || forceCategory == "anime";
                    animeFound = await SearchAnimeAsync(client, activeSites, title, origTitle, year, tmdbId, isTv, imdbId, animation, targetBalancer);
                    // Далі — лише свої балансери з розділом «Аніме», якщо такі є.
                    if (!CustomBalancers.All.Any(b => b.Category == "anime")) return animeFound;
                }

                string cleanTitle = Regex.Replace((title ?? "").ToLower(), @"[^\w\sа-яієїґ]", "").Trim();
                string t1 = title?.Trim(), t2 = origTitle?.Trim();
                var titleQueries = new List<string>();

                if (!string.IsNullOrWhiteSpace(t2)) {
                    titleQueries.Add(t2);
                    if (year > 0) titleQueries.Add($"{t2} {year}");
                    string b2 = RemoveSuffix(t2);
                    if (b2 != t2) { titleQueries.Add(b2); if (year > 0) titleQueries.Add($"{b2} {year}"); }
                }
                if (!string.IsNullOrWhiteSpace(t1) && t1 != t2) {
                    titleQueries.Add(t1);
                    if (year > 0) titleQueries.Add($"{t1} {year}");
                    string b1 = RemoveSuffix(t1);
                    if (b1 != t1) { titleQueries.Add(b1); if (year > 0) titleQueries.Add($"{b1} {year}"); }
                }

                string shortTitle = t2?.Split(new[] { '.', ':', '-' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                if (string.IsNullOrWhiteSpace(shortTitle) || shortTitle == t2) {
                    shortTitle = t1?.Split(new[] { '.', ':', '-' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
                }
                if (!string.IsNullOrWhiteSpace(shortTitle) && shortTitle != t1 && shortTitle != t2) titleQueries.Add(shortTitle);

                titleQueries = titleQueries.Distinct().ToList();
                if (titleQueries.Count == 0 && string.IsNullOrWhiteSpace(imdbId)) return false;

                AppLogger.Log($"[СТАРТ] Пошук '{(string.IsNullOrEmpty(t1) ? t2 : t1)}' (ID: {tmdbId}).");
                bool anyGlobalFound = false;

                if (isUaLocal)
                {
                    var oneplusoneExtractor = new OnePlusOneExtractor(client);
                    var teleportalExtractor = new TeleportalExtractor(client);
                    var vidlinkExtractor = new VidlinkExtractor(client);
                    var liveamExtractor = new LiveamExtractor(client);
                    var dtubeExtractor = new DTubeExtractor(client);

                    var uaSearchBalancers = new List<string>();
                    if (IsSiteActive("VidLink", activeSites)) uaSearchBalancers.Add("VidLink");
                    if (IsSiteActive("Liveam", activeSites)) uaSearchBalancers.Add("Liveam");
                    if (IsSiteActive("Teleportal", activeSites)) uaSearchBalancers.Add("Teleportal");
                    if (IsSiteActive("1plus1", activeSites)) uaSearchBalancers.Add("1plus1");
                    if (IsSiteActive("DTube", activeSites)) uaSearchBalancers.Add("DTube");

                    if (uaSearchBalancers.Count > 0)
                    {
                        foreach (var providerName in uaSearchBalancers)
                        {
                            if (!string.IsNullOrEmpty(targetBalancer) && !providerName.Equals(targetBalancer, StringComparison.OrdinalIgnoreCase)) continue;

                            var entry = HarvesterDB.GetEntry(tmdbId, isTv);
                            if (entry != null && entry.Balancers.ContainsKey(providerName)) {
                                if (entry.Balancers[providerName] != "NOT_FOUND" || (DateTime.Now - entry.UpdatedAt).TotalDays < 7) {
                                    if (entry.Balancers[providerName] != "NOT_FOUND") anyGlobalFound = true;
                                    continue;
                                }
                            }

                            bool providerFound = false;
                            bool attempted = false;

                            var activeSiteKeys = GetActiveSiteKeys(activeSites, providerName);

                            foreach(var siteKey in activeSiteKeys) {
                                if (providerFound) break;

                                string domain = await HarvesterDomains.ResolveAsync(siteKey, IsDomainDead, force: !string.IsNullOrEmpty(targetBalancer));
                                if (string.IsNullOrEmpty(domain)) continue;

                                if (!string.IsNullOrEmpty(targetBalancer)) _deadSites.TryRemove(domain, out _);
                                else if (IsDomainDead(domain)) continue;
                                if (IsCoolingDown(domain)) continue;
                                attempted = true;

                                if (providerName == "VidLink" || providerName == "DTube")
                                {
                                    string searchId = !string.IsNullOrEmpty(imdbId) ? imdbId : tmdbId.ToString();
                                    AppLogger.Log($"[{providerName}] 🔍 Перевірка наявності: {(providerName == "DTube" ? title + " " + tmdbId : searchId)} на {domain}");
                                    try {
                                        if (providerName == "VidLink") providerFound = await vidlinkExtractor.ExtractAsync(domain, "", year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                        else if (providerName == "DTube") providerFound = await dtubeExtractor.ExtractAsync(domain, "", year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                    }
                                    catch (Exception ex) { AppLogger.Log($"[BruteForcer] ❌ {providerName} Помилка: {ex.Message}"); MarkDomainDead(domain); }
                                }
                                else if (providerName == "Liveam")
                                {
                                    string liveamQuery = !string.IsNullOrEmpty(t1) ? t1 : t2;
                                    AppLogger.Log($"[{providerName}] 🔍 Пошук: {liveamQuery} на {domain}");
                                    try {
                                        providerFound = await liveamExtractor.ExtractAsync(domain, liveamQuery, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                    }
                                    catch (Exception ex) { AppLogger.Log($"[BruteForcer] ❌ {providerName} Помилка: {ex.Message}"); MarkDomainDead(domain); }
                                }
                                else
                                {
                                    foreach (var tQuery in titleQueries) {
                                        try {
                                            if (providerName == "Teleportal") providerFound = await teleportalExtractor.ExtractAsync(domain, tQuery, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                            else if (providerName == "1plus1") providerFound = await oneplusoneExtractor.ExtractAsync(domain, tQuery, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                        }
                                        catch (Exception ex) { AppLogger.Log($"[BruteForcer] ❌ {providerName} Помилка: {ex.Message}"); MarkDomainDead(domain); break; }
                                        if (providerFound) break;
                                    }
                                }
                            }

                            if (!providerFound && !attempted) {
                                // Усі сайти балансера зараз на паузі/недоступні — не пишемо NOT_FOUND, перевіримо пізніше.
                            } else if (!providerFound && (entry == null || !entry.Balancers.ContainsKey(providerName) || entry.Balancers[providerName] == "NOT_FOUND")) {
                                HarvesterDB.MarkNotFound(tmdbId, title, year, providerName, isTv);
                            } else {
                                anyGlobalFound = true;
                                AppLogger.Log($"[BruteForcer] ✅ [{providerName}] Успішно отримано контент");
                            }
                        }
                    }
                }

                if (isWorld)
                {
                    var hdvbuaExtractor = new HdvbuaExtractor(client);
                    var ashdiExtractor = new AshdiExtractor(client);
                    var tortugaExtractor = new TortugaExtractor(client);
                    var uaflixExtractor = new UaflixExtractor(client);
                    var frankoExtractor = new FrankoExtractor(client);
                    var moviesTapeExtractor = new MoviesTapeExtractor(client);
                    var uafilmExtractor = new UafilmExtractor(client);

                    // Лише балансери, для яких є екстрактор нижче: UAkinoTV (віртуальний) і службові ключі сюди не потрапляють.
                    var worldExtractable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ASHDI", "Hdvbua", "Tortuga", "UAflix", "Franko", "MoviesTape", "UAFilm" };
                    var worldBalancers = activeSites.Where(b =>
                        worldExtractable.Contains(b.Key) &&
                        b.Key != "Teleportal" && b.Key != "1plus1" && b.Key != "VidLink" && b.Key != "Liveam" && b.Key != "DTube" &&
                        !AnimeBalancers.Contains(b.Key, StringComparer.OrdinalIgnoreCase) &&
                        IsSiteActive(b.Key, activeSites)
                    ).Select(b => b.Key).ToList();

                    var forbiddenForUa = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ashdi", "tortuga", "uaflix", "hdvbua", "franko", "moviestape" };

                    foreach (var providerName in worldBalancers) {
                        if (!string.IsNullOrEmpty(targetBalancer) && !providerName.Equals(targetBalancer, StringComparison.OrdinalIgnoreCase)) continue;

                        var activeSiteKeys = GetActiveSiteKeys(activeSites, providerName);

                        var entry = HarvesterDB.GetEntry(tmdbId, isTv);
                        if (entry != null && entry.Balancers.ContainsKey(providerName)) {
                            if (entry.Balancers[providerName] != "NOT_FOUND" || (DateTime.Now - entry.UpdatedAt).TotalDays < 7) {
                                if (entry.Balancers[providerName] != "NOT_FOUND") anyGlobalFound = true;
                                continue;
                            }
                        }

                        bool providerFound = false;
                        bool attempted = false;

                        foreach(var siteKey in activeSiteKeys) {
                            if (providerFound) break;

                            if (tmdbIsUaLocal && forbiddenForUa.Contains(providerName)) {
                                if (!siteKey.Contains("uaserials", StringComparison.OrdinalIgnoreCase)) {
                                    continue;
                                }
                            }

                            string domain = await HarvesterDomains.ResolveAsync(siteKey, IsDomainDead, force: !string.IsNullOrEmpty(targetBalancer));
                            if (string.IsNullOrEmpty(domain)) continue;

                            if (!string.IsNullOrEmpty(targetBalancer)) _deadSites.TryRemove(domain, out _);
                            else if (IsDomainDead(domain)) continue;
                            if (IsCoolingDown(domain)) continue;
                            attempted = true;

                            async Task ExecuteExtractorAsync(string queryStr) {
                                if (providerName.Equals("ASHDI", StringComparison.OrdinalIgnoreCase)) await ashdiExtractor.ExtractAsync(domain, queryStr, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                else if (providerName.Equals("Hdvbua", StringComparison.OrdinalIgnoreCase)) await hdvbuaExtractor.ExtractAsync(domain, queryStr, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                else if (providerName.Equals("Tortuga", StringComparison.OrdinalIgnoreCase)) await tortugaExtractor.ExtractAsync(domain, queryStr, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                else if (providerName.Equals("UAflix", StringComparison.OrdinalIgnoreCase)) await uaflixExtractor.ExtractAsync(domain, queryStr, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                else if (providerName.Equals("Franko", StringComparison.OrdinalIgnoreCase)) await frankoExtractor.ExtractAsync(domain, queryStr, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                else if (providerName.Equals("MoviesTape", StringComparison.OrdinalIgnoreCase)) await moviesTapeExtractor.ExtractAsync(domain, queryStr, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
                                else if (providerName.Equals("UAFilm", StringComparison.OrdinalIgnoreCase) && !queryStr.StartsWith("tt")) await uafilmExtractor.ExtractAsync(domain, queryStr, year, tmdbId, title, origTitle, isTv, imdbId);
                            }

                            try {
                                if (!string.IsNullOrWhiteSpace(imdbId)) {
                                    await ExecuteExtractorAsync(imdbId);
                                    entry = HarvesterDB.GetEntry(tmdbId, isTv);
                                    if (entry != null && entry.Balancers.ContainsKey(providerName) && entry.Balancers[providerName] != "NOT_FOUND") providerFound = true;
                                }

                                if (!providerFound) {
                                    foreach (var tQuery in titleQueries) {
                                        await ExecuteExtractorAsync(tQuery);
                                        entry = HarvesterDB.GetEntry(tmdbId, isTv);
                                        if (entry != null && entry.Balancers.ContainsKey(providerName) && entry.Balancers[providerName] != "NOT_FOUND") {
                                            providerFound = true; break;
                                        }
                                    }
                                }
                            }
                            catch (Exception) { MarkDomainDead(domain); }
                        }

                        if (!providerFound && !attempted) {
                            // Усі сайти балансера зараз на паузі/недоступні — не пишемо NOT_FOUND, перевіримо пізніше.
                        } else if (!providerFound) {
                            HarvesterDB.MarkNotFound(tmdbId, title, year, providerName, isTv);
                        } else {
                            anyGlobalFound = true;
                            AppLogger.Log($"[BruteForcer] ✅ [{providerName}] Успішно отримано контент");
                        }
                    }
                }

                // Свої балансери з адмінки того самого розділу.
                string customCategory = isAnime ? "anime" : (isUaLocal ? "ua" : (isWorld ? "world" : null));
                if (customCategory != null && await SearchCustomAsync(client, customCategory, activeSites, title, origTitle, year, tmdbId, isTv, imdbId, cleanTitle, titleQueries, targetBalancer))
                    anyGlobalFound = true;

                return anyGlobalFound || animeFound;
            } catch (Exception) { return false; }
        }
    }
}
