using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared.Models.Online.Settings;
using Shared.Services;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Балансер, доданий з адмінки (вкладка «Налаштування» → «Свої балансери»), без змін у коді.
    /// Працює на будь-якому сайті, де фільм шукається пошуком (DLE або свій шаблон адреси),
    /// а на сторінці фільму є iframe з плеєром PlayerJS (file: "...") або пряме посилання на відео.
    /// </summary>
    public class CustomBalancer
    {
        /// <summary>Ключ у config.json і в базі, латиниця/цифри (наприклад "MoonAnime"). У Lampa — kmm_{name в нижньому регістрі}.</summary>
        [JsonProperty("name")] public string Name { get; set; } = "";
        [JsonProperty("displayName")] public string DisplayName { get; set; } = "";
        /// <summary>Адреса іконки. Порожньо — favicon першого сайту.</summary>
        [JsonProperty("icon")] public string Icon { get; set; } = "";
        /// <summary>world | ua | anime — у якому розділі адмінки і для яких фільмів шукати.</summary>
        [JsonProperty("category")] public string Category { get; set; } = "world";

        /// <summary>Сайти (домени) за замовчуванням. Далі їх вмикають/вимикають у звичайному списку сайтів балансера.</summary>
        [JsonProperty("sites")] public List<string> Sites { get; set; } = new List<string>();

        // ---------- Пошук ----------
        /// <summary>dle_post | dle_get | url</summary>
        [JsonProperty("searchMode")] public string SearchMode { get; set; } = "dle_post";
        /// <summary>Для searchMode=url: {domain}, {query}, {year}, {imdb}, {tmdb}. Напр. {domain}/search?q={query}</summary>
        [JsonProperty("searchUrl")] public string SearchUrl { get; set; } = "";
        [JsonProperty("searchByImdb")] public bool SearchByImdb { get; set; }
        [JsonProperty("searchByTitle")] public bool SearchByTitle { get; set; } = true;
        /// <summary>Необов'язковий regex посилання на сторінку фільму в результатах пошуку (група 1 — адреса). Порожньо — картки DLE.</summary>
        [JsonProperty("resultLinkRegex")] public string ResultLinkRegex { get; set; } = "";
        /// <summary>any | imdb_or_title | title_and_year — коли сторінка вважається потрібним фільмом.</summary>
        [JsonProperty("matchRule")] public string MatchRule { get; set; } = "imdb_or_title";

        // ---------- Плеєр ----------
        /// <summary>Частина адреси iframe плеєра (напр. "ashdi.vip"). Порожньо — будь-який iframe, крім трейлерів.</summary>
        [JsonProperty("playerHost")] public string PlayerHost { get; set; } = "";
        /// <summary>iframe_playerjs — file: у плеєрі з iframe; page — file: або пряме .m3u8/.mp4 на самій сторінці фільму.</summary>
        [JsonProperty("playerMode")] public string PlayerMode { get; set; } = "iframe_playerjs";
        /// <summary>Referer для відтворення. Порожньо — адреса плеєра (або сайту для playerMode=page).</summary>
        [JsonProperty("referer")] public string Referer { get; set; } = "";

        [JsonIgnore] public string SysName => "kmm_" + (Name ?? "").ToLowerInvariant();

        public string GetIcon() {
            if (!string.IsNullOrWhiteSpace(Icon)) return Icon.Trim();
            var first = Sites?.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            if (first == null) return "";
            string host = first.Replace("https://", "").Replace("http://", "").Trim('/').Split('/')[0];
            return $"https://icons.duckduckgo.com/ip3/{host}.ico";
        }

        public string GetReferer() {
            if (!string.IsNullOrWhiteSpace(Referer)) return EnsureSlash(Referer.Trim());
            if (PlayerMode != "page" && !string.IsNullOrWhiteSpace(PlayerHost)) {
                string h = PlayerHost.Trim().Replace("https://", "").Replace("http://", "").Trim('/').Split('/')[0];
                if (h.Contains('.')) return $"https://{h}/";
            }
            var first = Sites?.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
            return first == null ? "" : EnsureSlash(HarvesterDomains.DefaultUrl(first));
        }

        private static string EnsureSlash(string s) => s.EndsWith("/") ? s : s + "/";
    }

    public static class CustomBalancers
    {
        public static string path = "database/Harvester/custom_balancers.json";
        private static readonly object _lock = new object();
        private static List<CustomBalancer> _list = new List<CustomBalancer>();
        private static DateTime _loadedFileTime = DateTime.MinValue;
        private static readonly ConcurrentDictionary<string, OnlinesSettings> _settings = new ConcurrentDictionary<string, OnlinesSettings>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Імена вбудованих балансерів і службові ключі: свій балансер не може так називатися
        /// і не може їх містити (частина коду порівнює імена через Contains).
        /// </summary>
        private static readonly string[] Reserved = {
            "uakino", "tortuga", "ashdi", "uaflix", "hdvbua", "franko", "cissedici", "moviestape", "dtube",
            "vidlink", "1plus1", "liveam", "teleportal", "uaserials", "uafilm", "animeon", "mikai", "bamboo",
            "kodik", "anixart", "animelib", "shikimori", "enable", "hide", "allow", "uakinotv", "uafix"
        };

        public static List<CustomBalancer> All {
            get { Load(); lock (_lock) return _list.ToList(); }
        }

        public static CustomBalancer Find(string name) {
            if (string.IsNullOrEmpty(name)) return null;
            Load();
            lock (_lock) return _list.FirstOrDefault(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>За параметром source з маршруту lite/kmm_{source}.</summary>
        public static CustomBalancer FindBySource(string source) {
            if (string.IsNullOrEmpty(source)) return null;
            string s = source.StartsWith("kmm_", StringComparison.OrdinalIgnoreCase) ? source.Substring(4) : source;
            return Find(s);
        }

        public static bool IsCustom(string name) => Find(name) != null;

        public static void Load() {
            lock (_lock) {
                try {
                    if (!File.Exists(path)) { _list = new List<CustomBalancer>(); _loadedFileTime = DateTime.MinValue; return; }
                    var t = File.GetLastWriteTimeUtc(path);
                    if (t == _loadedFileTime) return;
                    _list = (JsonConvert.DeserializeObject<List<CustomBalancer>>(File.ReadAllText(path)) ?? new List<CustomBalancer>())
                        .Where(b => b != null && Validate(b, null).Count == 0).ToList();
                    _loadedFileTime = t;
                } catch (Exception ex) {
                    AppLogger.Log($"[Custom] ❌ Не вдалося прочитати {path}: {ex.Message}");
                }
            }
        }

        private static void SaveList(List<CustomBalancer> list) {
            lock (_lock) {
                if (!Directory.Exists("database/Harvester")) Directory.CreateDirectory("database/Harvester");
                File.WriteAllText(path, JsonConvert.SerializeObject(list, Formatting.Indented));
                _list = list;
                _loadedFileTime = File.GetLastWriteTimeUtc(path);
            }
        }

        /// <summary>Помилки опису балансера (порожньо — усе гаразд). originalName — ім'я при редагуванні.</summary>
        public static List<string> Validate(CustomBalancer b, string originalName) {
            var errors = new List<string>();
            if (b == null) { errors.Add("Порожній опис"); return errors; }
            string name = (b.Name ?? "").Trim();
            if (!Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9]{1,23}$"))
                errors.Add("Назва: латинські літери й цифри, 2–24 символи, з літери");
            else {
                string lower = name.ToLowerInvariant();
                if (Reserved.Any(r => lower.Contains(r))) errors.Add($"Назва «{name}» збігається з вбудованим балансером або службовим словом");
            }
            if (b.Category != "world" && b.Category != "ua" && b.Category != "anime") errors.Add("Розділ: world, ua або anime");
            if (b.SearchMode != "dle_post" && b.SearchMode != "dle_get" && b.SearchMode != "url") errors.Add("Спосіб пошуку: dle_post, dle_get або url");
            if (b.SearchMode == "url" && (string.IsNullOrWhiteSpace(b.SearchUrl) || !b.SearchUrl.Contains("{query}")))
                errors.Add("Шаблон адреси пошуку має містити {query}");
            if (!b.SearchByImdb && !b.SearchByTitle) errors.Add("Увімкніть пошук за IMDb або за назвою");
            if (b.MatchRule != "any" && b.MatchRule != "imdb_or_title" && b.MatchRule != "title_and_year") errors.Add("Правило перевірки: any, imdb_or_title або title_and_year");
            if (b.PlayerMode != "iframe_playerjs" && b.PlayerMode != "page") errors.Add("Тип плеєра: iframe_playerjs або page");
            if (!string.IsNullOrWhiteSpace(b.ResultLinkRegex)) {
                try { var r = new Regex(b.ResultLinkRegex); if (r.GetGroupNumbers().Length < 2) errors.Add("Regex посилання має містити групу (...) з адресою"); }
                catch (Exception ex) { errors.Add("Regex посилання некоректний: " + ex.Message); }
            }
            var sites = (b.Sites ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (sites.Count == 0) errors.Add("Додайте хоча б один сайт");
            foreach (var s in sites) if (HarvesterDomains.Normalize(s) == null) errors.Add($"Некоректна адреса сайту «{s}»");
            return errors;
        }

        /// <summary>Ключ сайту в config.json: домен без схеми і кінцевого слеша.</summary>
        public static string SiteKey(string s) {
            var n = HarvesterDomains.Normalize(s);
            return n == null ? s.Trim() : Regex.Replace(n, "^https?://", "", RegexOptions.IgnoreCase);
        }

        private static CustomBalancer Clean(CustomBalancer b) {
            b.Name = b.Name.Trim();
            b.DisplayName = string.IsNullOrWhiteSpace(b.DisplayName) ? b.Name : b.DisplayName.Trim();
            b.Icon = (b.Icon ?? "").Trim();
            b.SearchUrl = (b.SearchUrl ?? "").Trim();
            b.ResultLinkRegex = (b.ResultLinkRegex ?? "").Trim();
            b.PlayerHost = (b.PlayerHost ?? "").Trim();
            b.Referer = (b.Referer ?? "").Trim();
            b.Sites = (b.Sites ?? new List<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Select(SiteKey)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return b;
        }

        /// <summary>Додає або змінює балансер. Повертає помилки (порожньо — збережено).</summary>
        public static List<string> Upsert(CustomBalancer b, string originalName) {
            var errors = Validate(b, originalName);
            if (errors.Count > 0) return errors;
            b = Clean(b);
            Load();
            List<CustomBalancer> next;
            lock (_lock) next = _list.ToList();

            bool renaming = !string.IsNullOrEmpty(originalName) && !originalName.Equals(b.Name, StringComparison.OrdinalIgnoreCase);
            if (next.Any(x => x.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase)) && (renaming || string.IsNullOrEmpty(originalName))) {
                errors.Add($"Балансер «{b.Name}» уже є");
                return errors;
            }
            if (HarvesterConfig.Sites.ContainsKey(b.Name) && Find(b.Name) == null) {
                errors.Add($"Назва «{b.Name}» уже зайнята в config.json");
                return errors;
            }

            int idx = string.IsNullOrEmpty(originalName) ? -1 : next.FindIndex(x => x.Name.Equals(originalName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) next[idx] = b; else next.Add(b);
            SaveList(next);

            lock (HarvesterConfig._dbLock) {
                Dictionary<string, bool> prev = null;
                if (renaming && HarvesterConfig.Sites.TryGetValue(originalName, out prev)) HarvesterConfig.Sites.Remove(originalName);
                if (!HarvesterConfig.Sites.TryGetValue(b.Name, out var current)) current = prev ?? new Dictionary<string, bool> { { "enable_balancer", true } };
                // Сайти, яких більше немає в описі, прибираємо; нові додаємо увімкненими.
                var list = new Dictionary<string, bool>();
                list["enable_balancer"] = !current.TryGetValue("enable_balancer", out bool en) || en;
                foreach (var s in b.Sites) list[s] = !current.TryGetValue(s, out bool on) || on;
                HarvesterConfig.Sites[b.Name] = list;
            }
            HarvesterConfig.Save();
            if (renaming) _settings.TryRemove(originalName, out _);
            _settings.TryRemove(b.Name, out _);
            AppLogger.Log($"[Custom] 💾 Балансер {b.Name} збережено ({b.Sites.Count} сайт.)");
            return errors;
        }

        public static bool Delete(string name) {
            Load();
            List<CustomBalancer> next;
            lock (_lock) next = _list.ToList();
            int removed = next.RemoveAll(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (removed == 0) return false;
            SaveList(next);
            lock (HarvesterConfig._dbLock) HarvesterConfig.Sites.Remove(name);
            HarvesterConfig.Save();
            _settings.TryRemove(name, out _);
            SyncSearch(name, false);
            AppLogger.Log($"[Custom] 🗑️ Балансер {name} видалено");
            return true;
        }

        /// <summary>Додає в конфіг сайти своїх балансерів, яких там немає (наприклад, після скидання config.json).</summary>
        public static void EnsureInConfig(Dictionary<string, Dictionary<string, bool>> sites) {
            foreach (var b in All) {
                if (!sites.TryGetValue(b.Name, out var cur)) { cur = new Dictionary<string, bool> { { "enable_balancer", true } }; sites[b.Name] = cur; }
                foreach (var s in b.Sites) if (!cur.ContainsKey(s)) cur[s] = true;
            }
        }

        /// <summary>Налаштування для Lampa (kmm_{name}). Створюються при першому зверненні, тож новий балансер видно без перезапуску.</summary>
        public static OnlinesSettings GetSettings(CustomBalancer b, int index) {
            if (_settings.TryGetValue(b.Name, out var cached) && cached.displayname == b.DisplayName) return cached;
            var def = new OnlinesSettings(b.SysName, "{localhost}/lite/" + b.SysName, streamproxy: true) { displayname = b.DisplayName, displayindex = index };
            var defaults = JObject.FromObject(def);
            defaults["enable"] = true;
            OnlinesSettings conf;
            try {
                var j = ModuleInvoke.Init(b.SysName, defaults);
                j["enable"] = true;
                j["displayname"] = b.DisplayName;
                conf = j.ToObject<OnlinesSettings>();
            } catch { conf = def; }
            _settings[b.Name] = conf;
            SyncSearch(b.Name, true);
            return conf;
        }

        /// <summary>Чи показувати балансер у пошуку Lampa (conf.online.with_search).</summary>
        public static void SyncSearch(string name, bool enabled) {
            try {
                var ws = Shared.CoreInit.conf.online.with_search;
                if (ws == null) { ws = new HashSet<string>(); Shared.CoreInit.conf.online.with_search = ws; }
                string sys = "kmm_" + name.ToLowerInvariant();
                if (enabled) ws.Add(sys); else ws.Remove(sys);
            } catch { }
        }

        public static string GetCategory(string name) => Find(name)?.Category;
    }
}
