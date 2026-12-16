using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.SearchEngine.SourceFinder
{
    /// <summary>Фільм, яким перевіряється сайт.</summary>
    public class ProbeTitle
    {
        public string Title;
        public string Orig;
        public int Year;
        public long Tmdb;
        public string Imdb;
        public bool IsTv;
    }

    /// <summary>
    /// Перевірка одного сайту: чи він живий і україномовний, якими способами на ньому шукається фільм
    /// (IMDb, TMDB, назва, оригінальна назва, рік на сторінці), який балансер стоїть у плеєрі
    /// і чи віддає плеєр робочий потік. Нічого не пише в базу фільмів.
    /// </summary>
    public class SiteProbe : IDisposable
    {
        /// <summary>Популярні фільми й серіали, які є майже на кожному українському сайті.</summary>
        public static readonly List<ProbeTitle> DefaultTitles = new List<ProbeTitle> {
            new ProbeTitle { Title = "Оппенгеймер", Orig = "Oppenheimer", Year = 2023, Tmdb = 872585, Imdb = "tt15398776" },
            new ProbeTitle { Title = "Венздей", Orig = "Wednesday", Year = 2022, Tmdb = 119051, Imdb = "tt13443470", IsTv = true },
            new ProbeTitle { Title = "Дюна: Частина друга", Orig = "Dune: Part Two", Year = 2024, Tmdb = 693134, Imdb = "tt15239678" },
            new ProbeTitle { Title = "Гра в кальмара", Orig = "Squid Game", Year = 2021, Tmdb = 93405, Imdb = "tt10919420", IsTv = true },
        };

        /// <summary>
        /// Відкриття сторінки в браузері, коли сайт показує захист. За замовчуванням — headless Playwright з NG.
        /// Можна підмінити (наприклад, у тестах без браузера — повернути null).
        /// </summary>
        public static Func<string, Task<string>> BrowserFetch = url =>
            HeadlessBrowser.GetHtmlAsync(url, HeadlessBrowser.EdgeHeaders(), CfBrowser.IsProtectionPage, null, "[Finder]");

        private const string UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36";

        private readonly HttpClient _client;
        private readonly CancellationToken _ct;
        private SourceCandidate _c;
        private bool _useBrowser;
        private readonly Dictionary<string, string> _pageCache = new Dictionary<string, string>();

        public SiteProbe(CancellationToken ct = default) {
            _ct = ct;
            var handler = new HttpClientHandler {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                UseCookies = true,
                CookieContainer = new CookieContainer()
            };
            // Через PoliteHandler: паузи між запитами до сайту і пауза після 429/Cloudflare, спільні з рештою модуля.
            _client = new HttpClient(ScanHttp.Wrap(handler)) { Timeout = TimeSpan.FromSeconds(15) };
            _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UA);
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "uk,en;q=0.8");
        }

        public void Dispose() => _client.Dispose();

        /// <summary>Перевірити сайт. domain — "site.tv" або повна адреса.</summary>
        public static async Task<SourceCandidate> CheckAsync(string domain, IList<ProbeTitle> titles = null, CancellationToken ct = default) {
            using (var p = new SiteProbe(ct)) return await p.RunAsync(domain, titles ?? DefaultTitles);
        }

        private void Log(string s) { _c.Log.Add(s); }

        public async Task<SourceCandidate> RunAsync(string domain, IList<ProbeTitle> titles) {
            string baseUrl = HarvesterDomains.Normalize(domain);
            _c = new SourceCandidate { Domain = BalancerFingerprints.HostOf(baseUrl ?? domain ?? ""), Url = baseUrl, CheckedAt = DateTime.Now };
            if (baseUrl == null) { _c.Status = "error"; _c.Note = "Некоректна адреса"; return _c; }

            try {
                MarkAlreadyKnown();

                // 1. Головна сторінка: живий, захист, мова, рушій, форма пошуку.
                var home = await FetchAsync(baseUrl, allowBrowser: true);
                _c.HttpStatus = home.status;
                if (string.IsNullOrEmpty(home.html)) {
                    _c.Status = "unreachable";
                    _c.Note = home.status > 0 ? $"Сайт відповів {home.status}" : "Сайт не відповідає";
                    return _c;
                }
                if (CfBrowser.IsProtectionPage(home.html)) {
                    _c.Protection = "blocked";
                    _c.Status = "unreachable";
                    _c.Note = "Захист (Cloudflare/DDoS-Guard) не пройдено";
                    return _c;
                }
                if (!string.IsNullOrEmpty(home.finalUrl)) {
                    string fin = HarvesterDomains.Normalize(new Uri(home.finalUrl).GetLeftPart(UriPartial.Authority));
                    if (fin != null && !fin.Equals(baseUrl, StringComparison.OrdinalIgnoreCase)) {
                        Log($"Переадресація на {fin}");
                        baseUrl = fin;
                        _c.Url = fin;
                    }
                }

                _c.IsUkrainian = LooksUkrainian(home.html);
                _c.Engine = DetectEngine(home.html);
                Log($"Рушій: {_c.Engine}, українська: {(_c.IsUkrainian ? "так" : "ні")}, захист: {_c.Protection}");

                var searchTemplates = BuildSearchTemplates(home.html, baseUrl);

                // 2. Пошук фільмів різними способами і перевірка сторінок.
                // Невдача пошуку за ID на одному фільмі ще нічого не означає, тому пробуємо щонайменше два фільми.
                int tried = 0;
                foreach (var t in titles) {
                    if (_ct.IsCancellationRequested) break;
                    await ProbeTitleAsync(t, baseUrl, searchTemplates);
                    tried++;
                    bool allMethods = _c.SearchByImdb && _c.SearchByTmdb && _c.SearchByTitle && _c.SearchByOrigTitle;
                    if (_c.AnySearch && _c.Players.Any(p => p.Playable) && (tried >= 2 || allMethods)) break;
                }

                Summarize();
            } catch (OperationCanceledException) {
                _c.Status = "error"; _c.Note = "Перевірку зупинено";
            } catch (Exception ex) {
                _c.Status = "error"; _c.Note = ex.Message;
            }
            return _c;
        }

        // ---------------- Крок 1: сайт ----------------

        private void MarkAlreadyKnown() {
            try {
                if (HarvesterConfig.Sites == null || HarvesterConfig.Sites.Count == 0) HarvesterConfig.Load();
                foreach (var b in HarvesterConfig.Sites) {
                    foreach (var key in b.Value.Keys) {
                        if (!HarvesterDomains.IsSiteKey(key)) continue;
                        if (BalancerFingerprints.HostOf(HarvesterDomains.DefaultUrl(key)) == _c.Domain) { _c.AlreadyIn.Add(b.Key); break; }
                    }
                }
            } catch { }
        }

        public static bool LooksUkrainian(string html) {
            if (Regex.IsMatch(html, @"<html[^>]+lang=[""']?uk", RegexOptions.IgnoreCase)) return true;
            string text = Regex.Replace(html, @"<script.*?</script>|<style.*?</style>|<[^>]+>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase).ToLowerInvariant();
            int ua = text.Count(ch => ch == 'і' || ch == 'ї' || ch == 'є' || ch == 'ґ');
            int ru = text.Count(ch => ch == 'ы' || ch == 'э' || ch == 'ъ' || ch == 'ё');
            return ua >= 20 && ua > ru * 3;
        }

        public static string DetectEngine(string html) {
            if (html.IndexOf("dle-content", StringComparison.OrdinalIgnoreCase) >= 0
                || html.IndexOf("DataLife Engine", StringComparison.OrdinalIgnoreCase) >= 0
                || html.IndexOf("index.php?do=", StringComparison.OrdinalIgnoreCase) >= 0
                || html.IndexOf("/engine/classes/", StringComparison.OrdinalIgnoreCase) >= 0
                || html.IndexOf("dle_root", StringComparison.OrdinalIgnoreCase) >= 0
                || Regex.IsMatch(html, @"name=[""']do[""'][^>]*value=[""']search", RegexOptions.IgnoreCase)) return "dle";
            if (html.IndexOf("/wp-content/", StringComparison.OrdinalIgnoreCase) >= 0 || html.IndexOf("/wp-json/", StringComparison.OrdinalIgnoreCase) >= 0) return "wordpress";
            return "other";
        }

        /// <summary>Шаблони адрес пошуку ({q} — запит): з форми на сайті, потім типові.</summary>
        private List<string> BuildSearchTemplates(string html, string baseUrl) {
            var res = new List<string>();
            if (_c.Engine == "dle") res.Add("dle");

            foreach (Match fm in Regex.Matches(html, @"<form([^>]*)>(.*?)</form>", RegexOptions.Singleline | RegexOptions.IgnoreCase)) {
                var input = Regex.Match(fm.Groups[2].Value, @"<input[^>]+name=[""'](story|s|q|query|search|keyword|text|title|do_search)[""']", RegexOptions.IgnoreCase);
                if (!input.Success) continue;
                if (input.Groups[1].Value.Equals("story", StringComparison.OrdinalIgnoreCase)) { if (!res.Contains("dle")) res.Insert(0, "dle"); continue; }
                string action = Regex.Match(fm.Groups[1].Value, @"action=[""']([^""']*)[""']", RegexOptions.IgnoreCase).Groups[1].Value;
                string abs;
                try { abs = new Uri(new Uri(baseUrl + "/"), WebUtility.HtmlDecode(string.IsNullOrEmpty(action) ? "/" : action)).ToString(); } catch { continue; }
                string tpl = abs + (abs.Contains("?") ? "&" : "?") + input.Groups[1].Value + "={q}";
                if (!res.Contains(tpl)) res.Add(tpl);
            }

            foreach (var t in new[] { "/?s={q}", "/search?q={q}", "/search/?q={q}", "/search/{q}" }) {
                string tpl = baseUrl + t;
                if (res.Count < 4 && !res.Contains(tpl)) res.Add(tpl);
            }
            return res;
        }

        // ---------------- Крок 2: пошук ----------------

        private async Task ProbeTitleAsync(ProbeTitle t, string baseUrl, List<string> templates) {
            var methods = new List<(string name, string query)>();
            if (!string.IsNullOrEmpty(t.Imdb)) methods.Add(("imdb", t.Imdb));
            if (t.Tmdb > 0) methods.Add(("tmdb", t.Tmdb.ToString()));
            if (!string.IsNullOrEmpty(t.Title)) methods.Add(("title", t.Title));
            if (!string.IsNullOrEmpty(t.Orig) && t.Orig != t.Title) methods.Add(("orig", t.Orig));

            foreach (var (name, query) in methods) {
                if (_ct.IsCancellationRequested) return;
                if (IsMethodKnown(name)) continue;

                foreach (var tpl in templates) {
                    string html;
                    if (tpl == "dle") {
                        string got = "";
                        try {
                            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct)) {
                                cts.CancelAfter(TimeSpan.FromSeconds(15));
                                got = await DleSearch.PostAsync(_client, baseUrl, query, cts.Token);
                            }
                        } catch { }
                        if (string.IsNullOrEmpty(got) || got == "Cloudflare" || CfBrowser.IsProtectionPage(got))
                            got = (await FetchAsync(DleSearch.GetUrl(baseUrl, query), allowBrowser: true)).html;
                        html = got;
                    } else {
                        html = (await FetchAsync(tpl.Replace("{q}", Uri.EscapeDataString(query)), allowBrowser: true)).html;
                    }
                    if (string.IsNullOrEmpty(html) || CfBrowser.IsProtectionPage(html) || IsNothingFound(html)) continue;

                    var links = ResultLinks(html, baseUrl, t, name == "imdb" || name == "tmdb");
                    bool ok = false;
                    foreach (var link in links.Take(3)) {
                        if (await CheckMoviePageAsync(link, t, name == "imdb")) { ok = true; break; }
                    }
                    if (ok) {
                        SetMethod(name);
                        if (tpl != "dle" && string.IsNullOrEmpty(_c.SearchUrlTemplate)) _c.SearchUrlTemplate = tpl;
                        if (tpl == "dle") _c.SearchUrlTemplate = baseUrl + "/index.php?do=search&subaction=search&story={q}";
                        Log($"✅ Пошук за {MethodName(name)} ('{query}') знайшов «{t.Title}»");
                        break;
                    }
                }
                if (!IsMethodKnown(name)) Log($"— Пошук за {MethodName(name)} ('{query}'): не знайдено");
            }
        }

        private static bool IsNothingFound(string html) =>
            Regex.IsMatch(html, @"не дав жодних результатів|нічого не знайдено|не дал никаких результатов|ничего не найдено|nothing found|no results found|результатів не знайдено", RegexOptions.IgnoreCase);

        private static string MethodName(string m) => m switch { "imdb" => "IMDb", "tmdb" => "TMDB", "title" => "назвою", _ => "ориг. назвою" };

        private bool IsMethodKnown(string m) => m switch {
            "imdb" => _c.SearchByImdb, "tmdb" => _c.SearchByTmdb, "title" => _c.SearchByTitle, _ => _c.SearchByOrigTitle
        };

        private void SetMethod(string m) {
            switch (m) {
                case "imdb": _c.SearchByImdb = true; break;
                case "tmdb": _c.SearchByTmdb = true; break;
                case "title": _c.SearchByTitle = true; break;
                default: _c.SearchByOrigTitle = true; break;
            }
        }

        private static readonly Regex AnchorRegex = new Regex(@"<a\s([^>]*?)href=[""']([^""'#]+)[""']([^>]*)>(.*?)</a>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex DleLink = new Regex(@"/\d+-[^/?#]+\.html$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly string[] NonContent = {
            "/tag/", "/tags/", "/xfsearch/", "/page/", "/user/", "/genre/", "/janr/", "/zhanr/", "/country/", "/year/", "/rik/",
            "/login", "/register", "/search", "do=search", "/news/", "/novyny/", "/category/", "/actors/", "/actor/", "/director/",
            "/collections/", "/catalog/", "/feedback", "/rules", "/dmca", "/privacy", "/contacts", "/top", "index.php?do=", "/wp-login",
            "?s=", "/feed", "/rss", "/sitemap", "/statti/", "/blog/", "/author/"
        };

        /// <summary>Посилання на сторінки фільмів у видачі, найімовірніші спершу.</summary>
        private static List<string> ResultLinks(string html, string baseUrl, ProbeTitle t, bool idSearch) {
            // Без шапки, меню й підвалу, там посилання на розділи й "популярне".
            string body = Regex.Replace(html, @"<(header|nav|footer)\b.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            int dle = body.IndexOf("dle-content", StringComparison.OrdinalIgnoreCase);
            if (dle > 0) body = body.Substring(dle);

            string host = BalancerFingerprints.HostOf(baseUrl);
            string nt = Norm(t.Title), no = Norm(t.Orig);
            // Одна картка часто має кілька посилань ("Дивитися" і назва) — беремо найкращий бал для адреси.
            var scored = new Dictionary<string, (int score, int idx)>();
            int idx = 0;

            foreach (Match m in AnchorRegex.Matches(body)) {
                string href = WebUtility.HtmlDecode(m.Groups[2].Value.Trim());
                if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) continue;
                string abs;
                try { abs = new Uri(new Uri(baseUrl + "/"), href).ToString(); } catch { continue; }
                if (BalancerFingerprints.HostOf(abs) != host) continue;
                string path = new Uri(abs).PathAndQuery.ToLowerInvariant();
                if (path.Length < 3 || NonContent.Any(n => path.Contains(n))) continue;
                if (Regex.IsMatch(path, @"\.(jpe?g|png|webp|gif|css|js|svg|ico)(\?|$)")) continue;

                string text = Norm(m.Groups[1].Value + " " + m.Groups[3].Value + " " + m.Groups[4].Value);
                int score = 0;
                if ((!string.IsNullOrEmpty(nt) && text.Contains(nt)) || (!string.IsNullOrEmpty(no) && text.Contains(no))) score += 3;
                if (DleLink.IsMatch(path)) score += 1;
                if (scored.TryGetValue(abs, out var prev)) { if (score > prev.score) scored[abs] = (score, prev.idx); continue; }
                scored[abs] = (score, idx++);
            }

            var useful = scored.Where(kv => kv.Value.score > 0 || idSearch).ToList();
            // При пошуку за ID у видачі має бути небагато карток, інакше це не пошук, а звичайний список.
            if (idSearch && useful.All(kv => kv.Value.score < 3) && useful.Count(kv => kv.Value.score > 0) > 12) return new List<string>();
            return useful.Where(kv => kv.Value.score > 0).OrderByDescending(kv => kv.Value.score).ThenBy(kv => kv.Value.idx).Select(kv => kv.Key).ToList();
        }

        private static string Norm(string s) =>
            string.IsNullOrEmpty(s) ? "" : Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(s, "<.*?>", " ")).ToLowerInvariant(), @"[^\wа-яієїґ0-9]", "");

        // ---------------- Крок 3: сторінка фільму і плеєр ----------------

        private async Task<bool> CheckMoviePageAsync(string url, ProbeTitle t, bool isImdbSearch) {
            if (!_pageCache.TryGetValue(url, out var page)) {
                page = (await FetchAsync(url, allowBrowser: true)).html ?? "";
                _pageCache[url] = page;
            }
            if (string.IsNullOrEmpty(page) || CfBrowser.IsProtectionPage(page)) return false;

            var check = PageCheck.Build(page, page, t.Title, t.Orig, t.Title, t.Tmdb, t.Imdb, t.Year, isImdbSearch);
            // Назву шукаємо лише в заголовку сторінки: у бічних блоках "популярне" бувають інші фільми.
            string head = Norm(CfBrowser.GetPageTitle(page) + " "
                + Regex.Match(page, @"<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline | RegexOptions.IgnoreCase).Groups[1].Value + " "
                + Regex.Match(page, @"property=[""']og:title[""'][^>]*content=[""']([^""']*)", RegexOptions.IgnoreCase).Groups[1].Value);
            string nt = Norm(t.Title), no = Norm(t.Orig);
            bool headTitle = (!string.IsNullOrEmpty(nt) && head.Contains(nt)) || (!string.IsNullOrEmpty(no) && head.Contains(no));
            bool sameMovie = headTitle && (!check.HasYear || check.YearMatch || check.ImdbMatch || check.TmdbMatch);
            if (!sameMovie) return false;
            if (check.YearMatch) _c.YearOnPage = true;

            if (_c.Players.Count == 0) {
                _c.SamplePage = url;
                if (!await DetectPlayersAsync(page, url) && !_useBrowser && BrowserFetch != null) {
                    // Плеєр може підвантажуватись скриптом — пробуємо відкрити сторінку в браузері.
                    string rendered = null;
                    try { rendered = await BrowserFetch(url); } catch { }
                    if (!string.IsNullOrEmpty(rendered) && !CfBrowser.IsProtectionPage(rendered)) {
                        Log("Сторінку відкрито в браузері (плеєр вантажиться скриптом)");
                        await DetectPlayersAsync(rendered, url);
                    }
                }
            }
            return true;
        }

        private static readonly Regex PlayerSrc = new Regex(
            @"(?:<iframe|<video|<source|<div|<a|<li|<span|<button)[^>]+(?:src|data-src|data-iframe|data-url|data-player|data-link|data-file)=[""']((?:https?:)?//[^""'\s]+)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex EmbedUrl = new Regex(@"""embedUrl""\s*:\s*""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex AnyPlayerUrl = new Regex(@"(?:https?:)?//[a-z0-9.-]+/[^\s""'<>\\]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private async Task<bool> DetectPlayersAsync(string page, string pageUrl) {
            string pageHost = BalancerFingerprints.HostOf(pageUrl);
            var urls = new List<string>();
            foreach (Match m in PlayerSrc.Matches(page)) urls.Add(m.Groups[1].Value);
            foreach (Match m in EmbedUrl.Matches(page)) urls.Add(m.Groups[1].Value.Replace("\\/", "/"));
            // Адреси відомих балансерів будь-де на сторінці (у скриптах, textarea тощо).
            foreach (Match m in AnyPlayerUrl.Matches(page))
                if (BalancerFingerprints.Match(m.Value) != null) urls.Add(m.Value);

            var byBalancer = new Dictionary<string, FoundPlayer>();
            var candidates = new Dictionary<string, List<string>>();
            foreach (var raw in urls) {
                string u = WebUtility.HtmlDecode(raw);
                if (u.StartsWith("//")) u = "https:" + u;
                if (BalancerFingerprints.IsIgnored(u)) continue;
                string host = BalancerFingerprints.HostOf(u);
                if (Regex.IsMatch(u, @"\.(jpe?g|png|webp|gif|css|js|svg|ico|woff2?)(\?|$)", RegexOptions.IgnoreCase)) continue;

                var fp = BalancerFingerprints.Match(u);
                // Невідомий плеєр: адреса схожа на плеєр; свій домен — лише явний embed/player/vod.
                if (fp == null && !LooksLikePlayerUrl(u)) continue;
                if (fp == null && host == pageHost && !Regex.IsMatch(u, @"embed|player|/vod", RegexOptions.IgnoreCase)) continue;

                string key = fp?.Name ?? host;
                if (!candidates.TryGetValue(key, out var list)) candidates[key] = list = new List<string>();
                if (!list.Contains(u)) list.Add(u);
                if (byBalancer.ContainsKey(key)) continue;
                byBalancer[key] = new FoundPlayer { Balancer = fp?.Name ?? "Невідомий", ConfigKey = fp?.ConfigKey, Host = host, SampleUrl = u };
            }

            // Tortuga кладе плеєр у зашифрований data-tag1 прямо на сторінці.
            if (!byBalancer.ContainsKey("Tortuga") && Regex.IsMatch(page, @"data-tag1\s*=", RegexOptions.IgnoreCase))
                byBalancer["Tortuga"] = new FoundPlayer { Balancer = "Tortuga", ConfigKey = "Tortuga", Host = pageHost, SampleUrl = pageUrl };

            foreach (var kv in byBalancer) {
                var p = kv.Value;
                // Перший плеєр може бути вже видалений (404) — пробуємо до трьох адрес цього балансера.
                var tries = candidates.TryGetValue(kv.Key, out var l) ? l.Take(3).ToList() : new List<string> { p.SampleUrl };
                foreach (var u in tries) {
                    p.SampleUrl = u;
                    await CheckPlayableAsync(p, pageUrl, page);
                    if (p.Playable) break;
                }
                _c.Players.Add(p);
                Log($"Плеєр: {p.Balancer} ({p.Host}) — {p.PlayNote}");
            }
            if (byBalancer.Count == 0) Log($"На сторінці {pageUrl} плеєр не знайдено");
            return byBalancer.Count > 0;
        }

        private static bool LooksLikePlayerUrl(string u) {
            string l = u.ToLowerInvariant();
            return l.Contains("embed") || l.Contains("player") || l.Contains("/video") || l.Contains("/vod") || l.Contains("/movie")
                || l.Contains("/serial") || l.Contains("/film") || l.Contains("/iframe") || l.Contains(".m3u8") || l.Contains("/e/")
                || l.Contains("/v/") || l.Contains("imdb") || l.Contains("kp=") || l.Contains("tmdb");
        }

        /// <summary>Відкриває iframe і перевіряє, що в ньому є потік і що потік відповідає.</summary>
        private async Task CheckPlayableAsync(FoundPlayer p, string pageUrl, string pageHtml) {
            try {
                string frame = p.SampleUrl == pageUrl ? pageHtml : null;
                if (frame == null) {
                    using (var req = new HttpRequestMessage(HttpMethod.Get, p.SampleUrl)) {
                        req.Headers.Referrer = new Uri(new Uri(pageUrl).GetLeftPart(UriPartial.Authority) + "/");
                        req.Headers.TryAddWithoutValidation("sec-fetch-dest", "iframe");
                        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct)) {
                            cts.CancelAfter(TimeSpan.FromSeconds(12));
                            var res = await _client.SendAsync(req, cts.Token);
                            if (!res.IsSuccessStatusCode) {
                                string ft = CfBrowser.GetPageTitle(await res.Content.ReadAsStringAsync());
                                p.PlayNote = $"плеєр відповів {(int)res.StatusCode}" + (string.IsNullOrEmpty(ft) ? "" : $" («{ft}»)");
                                return;
                            }
                            frame = await res.Content.ReadAsStringAsync();
                        }
                    }
                }
                if (CfBrowser.IsProtectionPage(frame)) { p.PlayNote = "плеєр за захистом"; return; }

                string fileData = ExtractFileVar(frame);
                if (p.Balancer == "Tortuga") {
                    var tag = Regex.Match(frame, @"data-tag1\s*=\s*(['""])(.*?)\1", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    string enc = tag.Success ? TortugaExtractor.HtmlDecode(tag.Groups[2].Value) : fileData;
                    string dec = string.IsNullOrEmpty(enc) ? "" : TortugaExtractor.DecryptUaserials(enc);
                    if (!string.IsNullOrEmpty(dec)) fileData = dec;
                }
                if (string.IsNullOrEmpty(fileData)) {
                    var direct = Regex.Match(frame, @"https?:[^\s""'<>]+?\.(?:m3u8|mp4)[^\s""'<>]*", RegexOptions.IgnoreCase);
                    if (direct.Success) fileData = direct.Value;
                }
                if (string.IsNullOrEmpty(fileData)) {
                    string ft = CfBrowser.GetPageTitle(frame);
                    p.PlayNote = "плеєр відкрився, але потік не знайдено" + (string.IsNullOrEmpty(ft) ? "" : $" («{ft}»)");
                    return;
                }

                fileData = DecodePlayerjs(fileData.Replace("\\/", "/"));
                var stream = Regex.Match(fileData, @"https?:[^\s""'\],]+?\.(?:m3u8|mp4)[^\s""'\],]*", RegexOptions.IgnoreCase);
                if (!stream.Success) { p.PlayNote = "потік є, але адресу не розібрано"; return; }
                string streamUrl = stream.Value;
                // Плейлист плеєрів Playerjs: "[720p]https://...,[1080p]https://...".
                streamUrl = Regex.Replace(streamUrl, @"^\[[^\]]*\]", "");

                using (var req = new HttpRequestMessage(HttpMethod.Get, streamUrl)) {
                    req.Headers.Referrer = new Uri(p.SampleUrl);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 2047);
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct)) {
                        cts.CancelAfter(TimeSpan.FromSeconds(12));
                        var res = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                        int code = (int)res.StatusCode;
                        if (code == 200 || code == 206) {
                            p.Playable = true;
                            p.PlayNote = $"потік відповідає ({code})";
                        } else p.PlayNote = $"потік відповів {code}";
                    }
                }
            } catch (Exception ex) {
                p.PlayNote = "помилка перевірки: " + ex.Message;
            }
        }

        /// <summary>
        /// Розкодовує рядок Playerjs виду "#2" + base64 зі вставками "//" + base64("klon_..."): прибирає вставки
        /// і декодує base64. Інші рядки повертає як є.
        /// </summary>
        public static string DecodePlayerjs(string s) {
            if (string.IsNullOrEmpty(s) || !s.StartsWith("#2")) return s;
            string body = s.Substring(2);
            // Вставка: "//" + base64 службового слова, що закінчується на "=". Вставки бувають вкладені одна в одну,
            // тому після кожного вилучення починаємо спочатку.
            for (int guard = 0; guard < 50; guard++) {
                bool removed = false;
                for (int pos = body.IndexOf("//", StringComparison.Ordinal); pos >= 0; pos = body.IndexOf("//", pos + 1, StringComparison.Ordinal)) {
                    int eq = body.IndexOf('=', pos + 2);
                    if (eq < 0) break;
                    int end = eq + 1;
                    if (end < body.Length && body[end] == '=') end++;
                    string seg = body.Substring(pos + 2, end - pos - 2);
                    if (seg.Length < 8 || seg.Length > 120 || !Regex.IsMatch(seg, @"^[A-Za-z0-9+/]+={1,2}$")) continue;
                    try {
                        string dec = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(seg));
                        if (!Regex.IsMatch(dec, @"^[\w-]+$")) continue;
                    } catch { continue; }
                    body = body.Remove(pos, end - pos);
                    removed = true;
                    break;
                }
                if (!removed) break;
            }
            try {
                string b = body.Replace('-', '+').Replace('_', '/');
                int pad = b.Length % 4; if (pad > 0) b += new string('=', 4 - pad);
                return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b));
            } catch { return s; }
        }

        private static string ExtractFileVar(string html) {
            var m1 = Regex.Match(html, @"file\s*:\s*'((?:\\'|[^'])*)'");
            if (m1.Success) return m1.Groups[1].Value;
            var m2 = Regex.Match(html, @"file\s*:\s*""((?:\\""|[^""])*)""");
            if (m2.Success) return m2.Groups[1].Value;
            var m3 = Regex.Match(html, @"file\s*:\s*(\[.*?\])\s*[,}]", RegexOptions.Singleline);
            if (m3.Success) return m3.Groups[1].Value;
            return "";
        }

        // ---------------- Підсумок ----------------

        private void Summarize() {
            var addable = _c.AddableTo.ToList();
            if (!_c.IsUkrainian && !_c.Players.Any(p => p.ConfigKey != null)) {
                _c.Status = "not_ukrainian"; _c.Note = "Сайт не схожий на україномовний";
            } else if (_c.Players.Count == 0) {
                _c.Status = "no_player";
                _c.Note = _c.AnySearch ? "Пошук працює, але плеєр на сторінці фільму не знайдено" : "Не вдалося знайти тестові фільми пошуком";
            } else if (addable.Count > 0 && _c.AnySearch) {
                _c.Status = "can_add";
                _c.Note = "Можна додати в: " + string.Join(", ", addable) + (_c.AlreadyIn.Count > 0 ? $" (уже є в: {string.Join(", ", _c.AlreadyIn)})" : "");
            } else if (_c.Players.All(p => IsCovered(p))) {
                _c.Status = "known";
                var parts = new List<string>();
                if (_c.AlreadyIn.Count > 0) parts.Add("Уже є в: " + string.Join(", ", _c.AlreadyIn));
                var direct = _c.Players.Where(p => IsDirect(p)).Select(p => p.Balancer).Distinct().ToList();
                if (direct.Count > 0) parts.Add($"Плеєр {string.Join(", ", direct)} модуль бере напряму за ID, сайт додавати не треба");
                _c.Note = string.Join(". ", parts);
            } else {
                _c.Status = "needs_extractor";
                var unknown = _c.Players.Where(p => !IsCovered(p))
                    .Select(p => p.Balancer == "Невідомий" ? p.Host : p.Balancer).Distinct();
                _c.Note = "Потрібен екстрактор: " + string.Join(", ", unknown);
            }
        }

        private static bool IsDirect(FoundPlayer p) => BalancerFingerprints.All.Any(f => f.ConfigKey != null && f.ConfigKey == p.ConfigKey && f.Direct);

        /// <summary>Плеєр уже покриває модуль: сайт є в балансері або балансер береться напряму.</summary>
        private bool IsCovered(FoundPlayer p) => IsDirect(p) || (p.ConfigKey != null && _c.AlreadyIn.Contains(p.ConfigKey));

        // ---------------- HTTP ----------------

        private async Task<(string html, int status, string finalUrl)> FetchAsync(string url, bool allowBrowser) {
            string html = null; int status = 0; string finalUrl = null;
            if (!_useBrowser) {
                try {
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_ct)) {
                        cts.CancelAfter(TimeSpan.FromSeconds(15));
                        var res = await _client.GetAsync(url, cts.Token);
                        status = (int)res.StatusCode;
                        finalUrl = res.RequestMessage?.RequestUri?.ToString();
                        html = await res.Content.ReadAsStringAsync();
                        if (!res.IsSuccessStatusCode && !CfBrowser.IsProtectionPage(html)) html = null;
                    }
                } catch (OperationCanceledException) when (_ct.IsCancellationRequested) { throw; }
                catch { }
            }

            if (allowBrowser && BrowserFetch != null && (_useBrowser || (!string.IsNullOrEmpty(html) && CfBrowser.IsProtectionPage(html)) || (html == null && (status == 403 || status == 503)))) {
                try {
                    string b = await BrowserFetch(url);
                    if (!string.IsNullOrEmpty(b) && !CfBrowser.IsProtectionPage(b)) {
                        if (!_useBrowser) Log("Сайт за захистом, далі через браузер");
                        _useBrowser = true;
                        _c.Protection = "cloudflare";
                        return (b, status == 0 ? 200 : status, finalUrl);
                    }
                    if (!string.IsNullOrEmpty(b)) html = b;
                } catch { }
            }
            return (html, status, finalUrl);
        }
    }
}
