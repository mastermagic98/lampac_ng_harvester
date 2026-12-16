using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

namespace KMM.Harvester.SearchEngine.SourceFinder
{
    /// <summary>Плеєр, знайдений на сторінці фільму.</summary>
    public class FoundPlayer
    {
        /// <summary>Назва відомого балансера або "Невідомий".</summary>
        public string Balancer { get; set; }
        /// <summary>Ключ у config.json, якщо модуль має екстрактор.</summary>
        public string ConfigKey { get; set; }
        /// <summary>Хост плеєра.</summary>
        public string Host { get; set; }
        /// <summary>Приклад адреси iframe.</summary>
        public string SampleUrl { get; set; }
        /// <summary>Чи вдалося отримати робочий потік (m3u8/mp4 відповів).</summary>
        public bool Playable { get; set; }
        /// <summary>Що показала перевірка відтворення.</summary>
        public string PlayNote { get; set; }
    }

    /// <summary>Один рядок таблиці пошуку джерел: сайт, спосіб пошуку, балансер, стан.</summary>
    public class SourceCandidate
    {
        /// <summary>Домен без схеми й www (ключ).</summary>
        public string Domain { get; set; }
        /// <summary>Адреса, на яку сайт реально відповів (після переадресацій).</summary>
        public string Url { get; set; }
        /// <summary>Звідки взявся кандидат: "manual", "brave", "duckduckgo".</summary>
        public string Origin { get; set; } = "manual";
        /// <summary>Пошуковий запит, яким знайдено сайт (для вебпошуку).</summary>
        public string FoundBy { get; set; }

        public int HttpStatus { get; set; }
        /// <summary>"none", "cloudflare" (пройдено браузером) або "blocked" (не пройдено).</summary>
        public string Protection { get; set; } = "none";
        /// <summary>"dle", "wordpress" або "other".</summary>
        public string Engine { get; set; }
        /// <summary>Чи сайт україномовний (lang="uk" або переважають українські літери).</summary>
        public bool IsUkrainian { get; set; }

        // Способи пошуку, що реально привели на сторінку потрібного фільму.
        public bool SearchByImdb { get; set; }
        public bool SearchByTmdb { get; set; }
        public bool SearchByTitle { get; set; }
        public bool SearchByOrigTitle { get; set; }
        /// <summary>Чи на сторінці фільму є рік (уточнення за роком працює).</summary>
        public bool YearOnPage { get; set; }
        /// <summary>Шаблон адреси пошуку, {q} — запит. Для DLE: стандартний index.php?do=search.</summary>
        public string SearchUrlTemplate { get; set; }
        /// <summary>Сторінка фільму, на якій перевірено плеєр.</summary>
        public string SamplePage { get; set; }

        public List<FoundPlayer> Players { get; set; } = new List<FoundPlayer>();

        /// <summary>Балансери, у config.json яких цей домен уже є.</summary>
        public List<string> AlreadyIn { get; set; } = new List<string>();

        /// <summary>
        /// Підсумок: "can_add" (є балансер з екстрактором, пошук працює), "needs_extractor" (плеєр невідомий
        /// або без екстрактора), "known" (уже в конфігу), "no_player", "not_ukrainian", "unreachable", "error".
        /// </summary>
        public string Status { get; set; }
        /// <summary>Пояснення для адміна.</summary>
        public string Note { get; set; }
        /// <summary>Хід перевірки, коротко.</summary>
        public List<string> Log { get; set; } = new List<string>();

        public DateTime CheckedAt { get; set; } = DateTime.Now;
        /// <summary>Адмін приховав рядок.</summary>
        public bool Dismissed { get; set; }

        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public bool AnySearch => SearchByImdb || SearchByTmdb || SearchByTitle || SearchByOrigTitle;

        /// <summary>Балансери з екстрактором, у які можна додати сайт.</summary>
        [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
        public IEnumerable<string> AddableTo => Players
            .Where(p => !string.IsNullOrEmpty(p.ConfigKey) && BalancerFingerprints.All.Any(f => f.ConfigKey == p.ConfigKey && f.AcceptsNewSites))
            .Select(p => p.ConfigKey).Distinct().Where(k => !AlreadyIn.Contains(k));
    }

    /// <summary>Знайдені сайти. Зберігаються в database/Harvester/source_finder.json.</summary>
    public static class SourceFinderStore
    {
        public static string path = "database/Harvester/source_finder.json";
        private static readonly object _lock = new object();
        private static bool _loaded;
        public static ConcurrentDictionary<string, SourceCandidate> Items = new ConcurrentDictionary<string, SourceCandidate>(StringComparer.OrdinalIgnoreCase);

        public static void Load() {
            lock (_lock) {
                if (_loaded) return;
                _loaded = true;
                try {
                    if (!File.Exists(path)) return;
                    var list = JsonConvert.DeserializeObject<List<SourceCandidate>>(File.ReadAllText(path));
                    if (list != null) foreach (var c in list) if (!string.IsNullOrEmpty(c.Domain)) Items[c.Domain] = c;
                } catch { }
            }
        }

        public static void Save() {
            lock (_lock) {
                try {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var list = Items.Values.OrderBy(c => c.Domain).ToList();
                    File.WriteAllText(path, JsonConvert.SerializeObject(list, Formatting.Indented));
                } catch { }
            }
        }

        public static void Put(SourceCandidate c) {
            Load();
            if (Items.TryGetValue(c.Domain, out var old)) {
                c.Dismissed = old.Dismissed;
                if (c.Origin == "manual" && !string.IsNullOrEmpty(old.Origin)) { c.Origin = old.Origin; c.FoundBy ??= old.FoundBy; }
            }
            Items[c.Domain] = c;
            Save();
        }

        public static List<SourceCandidate> All() { Load(); return Items.Values.OrderBy(c => c.Domain).ToList(); }
    }
}
