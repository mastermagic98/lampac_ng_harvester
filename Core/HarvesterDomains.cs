using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace KMM.Harvester.Core
{
    /// <summary>Основна адреса і дзеркала одного сайту-джерела.</summary>
    public class SiteAddress
    {
        [JsonProperty("main")]
        [System.Text.Json.Serialization.JsonPropertyName("main")]
        public string Main { get; set; } = "";

        [JsonProperty("mirrors")]
        [System.Text.Json.Serialization.JsonPropertyName("mirrors")]
        public List<string> Mirrors { get; set; } = new List<string>();
    }

    /// <summary>
    /// Адреси сайтів-джерел. Ключ — ідентифікатор сайту з config.json (наприклад "uaserials.fm"),
    /// він не змінюється, коли змінюється адреса. Зберігається окремо в database/Harvester/domains.json,
    /// щоб не ламати формат config.json.
    /// </summary>
    public static class HarvesterDomains
    {
        public static string path = "database/Harvester/domains.json";
        private static readonly object _lock = new object();
        private static Dictionary<string, SiteAddress> _map = new Dictionary<string, SiteAddress>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _loadedFileTime = DateTime.MinValue;

        // Остання робоча адреса для сайту, щоб не перевіряти дзеркала на кожен пошук.
        private static readonly ConcurrentDictionary<string, (string url, DateTime until)> _resolved = new ConcurrentDictionary<string, (string, DateTime)>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan ResolveTtl = TimeSpan.FromMinutes(30);

        private static readonly HttpClient _probeClient = CreateProbeClient();

        private static HttpClient CreateProbeClient() {
            var handler = new HttpClientHandler {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                UseCookies = false
            };
            var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
            return c;
        }

        /// <summary>Службові ключі в config.json, які не є сайтами.</summary>
        public static bool IsSiteKey(string key) {
            if (string.IsNullOrWhiteSpace(key)) return false;
            return key != "enable_balancer" && key != "hide_others" && !key.StartsWith("allow_", StringComparison.Ordinal);
        }

        /// <summary>Приводить введене значення до виду https://host[:port][/path] без кінцевого слеша. null, якщо адреса некоректна.</summary>
        public static string Normalize(string input) {
            if (string.IsNullOrWhiteSpace(input)) return null;
            string s = input.Trim();
            if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                s = "https://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
            if (string.IsNullOrEmpty(uri.Host) || !uri.Host.Contains('.')) return null;
            string res = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return res;
        }

        public static string DefaultUrl(string siteKey) => Normalize(siteKey) ?? ("https://" + siteKey.Trim().TrimEnd('/'));

        public static void Load() {
            lock (_lock) {
                try {
                    if (!File.Exists(path)) { _map = new Dictionary<string, SiteAddress>(StringComparer.OrdinalIgnoreCase); return; }
                    var t = File.GetLastWriteTimeUtc(path);
                    if (t == _loadedFileTime) return;
                    var loaded = JsonConvert.DeserializeObject<Dictionary<string, SiteAddress>>(File.ReadAllText(path));
                    _map = new Dictionary<string, SiteAddress>(StringComparer.OrdinalIgnoreCase);
                    if (loaded != null) {
                        foreach (var kv in loaded) _map[kv.Key] = Clean(kv.Key, kv.Value);
                    }
                    _loadedFileTime = t;
                } catch (Exception ex) {
                    AppLogger.Log($"[Domains] ❌ Не вдалося прочитати {path}: {ex.Message}");
                }
            }
        }

        private static SiteAddress Clean(string siteKey, SiteAddress a) {
            var res = new SiteAddress();
            res.Main = Normalize(a?.Main) ?? DefaultUrl(siteKey);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { res.Main };
            foreach (var m in a?.Mirrors ?? new List<string>()) {
                var n = Normalize(m);
                if (n != null && seen.Add(n)) res.Mirrors.Add(n);
            }
            return res;
        }

        /// <summary>Адреси для всіх сайтів із config.json (з типовими значеннями там, де нічого не задано).</summary>
        public static Dictionary<string, SiteAddress> GetAll(IEnumerable<string> siteKeys) {
            Load();
            var res = new Dictionary<string, SiteAddress>(StringComparer.OrdinalIgnoreCase);
            lock (_lock) {
                foreach (var key in siteKeys.Where(IsSiteKey).Distinct(StringComparer.OrdinalIgnoreCase)) {
                    if (_map.TryGetValue(key, out var a)) res[key] = new SiteAddress { Main = a.Main, Mirrors = a.Mirrors.ToList() };
                    else res[key] = new SiteAddress { Main = DefaultUrl(key) };
                }
            }
            return res;
        }

        /// <summary>Зберігає адреси. Повертає список помилок валідації (порожній, якщо все добре).</summary>
        public static List<string> Save(Dictionary<string, SiteAddress> input) {
            var errors = new List<string>();
            var next = new Dictionary<string, SiteAddress>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in input ?? new Dictionary<string, SiteAddress>()) {
                if (!IsSiteKey(kv.Key)) continue;
                var a = kv.Value ?? new SiteAddress();
                if (!string.IsNullOrWhiteSpace(a.Main) && Normalize(a.Main) == null) errors.Add($"{kv.Key}: некоректна основна адреса «{a.Main}»");
                foreach (var m in a.Mirrors ?? new List<string>()) {
                    if (!string.IsNullOrWhiteSpace(m) && Normalize(m) == null) errors.Add($"{kv.Key}: некоректне дзеркало «{m}»");
                }
                var c = Clean(kv.Key, a);
                // Не зберігаємо записи, які збігаються з типовими, щоб файл лишався коротким.
                if (c.Mirrors.Count == 0 && string.Equals(c.Main, DefaultUrl(kv.Key), StringComparison.OrdinalIgnoreCase)) continue;
                next[kv.Key] = c;
            }
            if (errors.Count > 0) return errors;

            lock (_lock) {
                if (!Directory.Exists("database/Harvester")) Directory.CreateDirectory("database/Harvester");
                File.WriteAllText(path, JsonConvert.SerializeObject(next, Formatting.Indented));
                _map = next;
                _loadedFileTime = File.GetLastWriteTimeUtc(path);
            }
            _resolved.Clear();
            AppLogger.Log($"[Domains] 💾 Адреси збережено ({next.Count} змінених сайтів)");
            return errors;
        }

        /// <summary>Основна адреса, потім дзеркала.</summary>
        public static List<string> GetCandidates(string siteKey) {
            Load();
            var list = new List<string>();
            lock (_lock) {
                if (_map.TryGetValue(siteKey, out var a)) {
                    list.Add(a.Main);
                    list.AddRange(a.Mirrors);
                } else {
                    list.Add(DefaultUrl(siteKey));
                }
            }
            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Перевіряє, чи сайт відповідає. Будь-яка HTTP-відповідь (навіть 403 від Cloudflare) вважається «живою»;
        /// мертвим вважається тільки DNS/TCP/TLS-збій, тайм-аут або 5xx (крім 503, яку часто віддає Cloudflare).
        /// </summary>
        public static async Task<(bool ok, int status, long ms, string error)> ProbeAsync(string url, int timeoutSeconds = 8) {
            var sw = Stopwatch.StartNew();
            try {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
                using var req = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + "/");
                using var resp = await _probeClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                int code = (int)resp.StatusCode;
                bool ok = code < 500 || code == 503;
                return (ok, code, sw.ElapsedMilliseconds, ok ? null : $"HTTP {code}");
            } catch (OperationCanceledException) {
                return (false, 0, sw.ElapsedMilliseconds, "тайм-аут");
            } catch (Exception ex) {
                return (false, 0, sw.ElapsedMilliseconds, ex.GetBaseException().Message);
            }
        }

        /// <summary>
        /// Повертає адресу, за якою зараз шукати на сайті: основну або перше дзеркало, що відповідає.
        /// Якщо дзеркал немає, повертає основну адресу без перевірки (як і раніше).
        /// isDead — фільтр адрес, які BruteForcer тимчасово заблокував.
        /// </summary>
        public static async Task<string> ResolveAsync(string siteKey, Func<string, bool> isDead, bool force = false) {
            var candidates = GetCandidates(siteKey);
            if (candidates.Count == 0) return null;

            if (candidates.Count == 1) {
                var only = candidates[0];
                if (!force && isDead != null && isDead(only)) return null;
                return only;
            }

            if (!force && _resolved.TryGetValue(siteKey, out var cached) && cached.until > DateTime.Now
                && candidates.Contains(cached.url, StringComparer.OrdinalIgnoreCase)
                && (isDead == null || !isDead(cached.url))) {
                return cached.url;
            }

            foreach (var url in candidates) {
                if (!force && isDead != null && isDead(url)) continue;
                var probe = await ProbeAsync(url);
                if (probe.ok) {
                    if (!string.Equals(url, candidates[0], StringComparison.OrdinalIgnoreCase))
                        AppLogger.Log($"[Domains] 🔁 {siteKey}: основна адреса не відповідає, використовую дзеркало {url}");
                    _resolved[siteKey] = (url, DateTime.Now.Add(ResolveTtl));
                    return url;
                }
                AppLogger.Log($"[Domains] ⚠️ {siteKey}: {url} не відповідає ({probe.error})");
            }
            return null;
        }

        /// <summary>Скидає запам'ятовану робочу адресу (наприклад, після помилки екстрактора).</summary>
        public static void Forget(string siteKey) => _resolved.TryRemove(siteKey, out _);
    }
}
