using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Ashdi;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Custom
{
    /// <summary>Що знайшов свій балансер: дані для бази (як у ASHDI: JSON-плейлист або "url|||субтитри") і хід пошуку.</summary>
    public class CustomResult
    {
        public bool Found;
        public string Data;
        public string IframeUrl;
        public string PageUrl;
        public List<string> Trace = new List<string>();
        public void Log(string s) { Trace.Add(s); }
    }

    /// <summary>
    /// Загальний екстрактор для балансерів з адмінки (Core/CustomBalancers.cs).
    /// Порядок: пошук на сайті → картки DLE або свій regex → сторінка фільму → перевірка (назва/IMDb/рік)
    /// → iframe плеєра → file: з PlayerJS (або пряме .m3u8/.mp4).
    /// </summary>
    public class CustomExtractor
    {
        private readonly HttpClient _client;
        private readonly CustomBalancer _b;
        private string Tag => $"[{_b.Name}]";

        public CustomExtractor(HttpClient client, CustomBalancer balancer) {
            _client = client;
            _b = balancer;
        }

        /// <summary>Пошук для BruteForcer: записує результат у базу.</summary>
        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle) {
            // Спершу пряме посилання на плеєр з минулого разу.
            var entry = HarvesterDB.GetEntry(tmdbId, isTv);
            if (_b.PlayerMode == "iframe_playerjs" && entry != null && entry.IframeUrls.TryGetValue(_b.Name, out string directIframe) && !string.IsNullOrEmpty(directIframe)) {
                var quick = new CustomResult();
                string data = await ReadPlayerAsync(directIframe, domain, quick);
                if (!string.IsNullOrEmpty(data)) {
                    HarvesterDB.AddStream(tmdbId, title, year, data, _b.Name, isTv);
                    return true;
                }
            }

            var res = await RunAsync(domain, query, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle);
            foreach (var line in res.Trace) AppLogger.Log($"{Tag} {line}");
            if (!res.Found) return false;
            if (!string.IsNullOrEmpty(res.IframeUrl)) HarvesterDB.AddIframeUrl(tmdbId, _b.Name, res.IframeUrl, isTv);
            HarvesterDB.AddStream(tmdbId, title, year, res.Data, _b.Name, isTv);
            return true;
        }

        /// <summary>Один пошук без запису в базу (для кнопки «Перевірити» в адмінці і для ExtractAsync).</summary>
        public async Task<CustomResult> RunAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle) {
            var res = new CustomResult();
            string baseDomain = domain.TrimEnd('/');
            bool isImdbSearch = !string.IsNullOrEmpty(query) && query.StartsWith("tt") && query == imdbId;

            if (isImdbSearch && !_b.SearchByImdb) { res.Log("пошук за IMDb вимкнено"); return res; }
            if (!isImdbSearch && !_b.SearchByTitle) { res.Log("пошук за назвою вимкнено"); return res; }
            if (string.IsNullOrWhiteSpace(query)) return res;

            try {
                SetHeaders(baseDomain);
                string searchUrl = BuildSearchUrl(baseDomain, query, year, imdbId, tmdbId);
                res.Log($"🔍 Пошук «{query}»: {(_b.SearchMode == "dle_post" ? baseDomain + "/index.php?do=search (POST)" : searchUrl)}");

                string html;
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10))) {
                    try {
                        if (CfBrowser.IsKnownProtected(baseDomain)) html = "Cloudflare";
                        else if (_b.SearchMode == "dle_post") html = await DleSearch.PostAsync(_client, baseDomain, query, cts.Token);
                        else html = await DleSearch.GetAsync(_client, searchUrl, cts.Token);
                    } catch (Exception ex) { res.Log($"⚠️ помилка запиту: {ex.GetBaseException().Message}"); html = "Cloudflare"; }
                }
                if (CfBrowser.IsProtectionPage(html)) {
                    res.Log("🛡️ захист на сайті, відкриваю браузером");
                    html = await GetWithBrowserAsync(searchUrl);
                }
                if (string.IsNullOrEmpty(html) || CfBrowser.IsProtectionPage(html)) { res.Log("⛔ сторінку пошуку не отримано"); return res; }

                var cards = ParseResults(html, baseDomain);
                res.Log($"🔗 знайдено посилань: {cards.Count}");
                // Картки, чия назва збігається, — першими. Решту теж перевіряємо (до 6 сторінок загалом):
                // верстка карток на різних сайтах різна і назва з картки не завжди розпізнається;
                // остаточно фільм підтверджує перевірка сторінки.
                if (!isImdbSearch) {
                    var matching = cards.Where(c => TitleMatch.CardMatches(c, cleanTitle, origTitle, title)).ToList();
                    cards = matching.Concat(cards.Where(c => !matching.Contains(c))).ToList();
                    if (cards.Count > 0) res.Log($"🔎 назва збіглася в картках: {matching.Count}");
                }
                cards = cards.Take(6).ToList();

                foreach (var card in cards) {
                    string url = Absolute(card.Link, baseDomain);

                    string pageHtml = await GetPageAsync(url, baseDomain + "/");
                    if (string.IsNullOrEmpty(pageHtml)) { res.Log($"⚠️ {url}: сторінка не відкрилась"); continue; }

                    var check = PageCheck.Build(pageHtml, pageHtml, cleanTitle, origTitle, title, tmdbId, imdbId, year, isImdbSearch);
                    if (!Accept(check)) { res.Log($"⏭️ {url}: не той фільм (назва {Yes(check.TitleMatch)}, IMDb {Yes(check.ImdbMatch)}, рік {Yes(check.YearMatch)})"); continue; }
                    res.Log($"📄 {url}: підходить");

                    if (_b.PlayerMode == "page") {
                        string data = ExtractPlayerData(pageHtml);
                        if (!string.IsNullOrEmpty(data)) { res.Found = true; res.Data = data; res.PageUrl = url; res.Log("✅ відео на сторінці"); return res; }
                        res.Log("⚠️ на сторінці немає file: чи .m3u8/.mp4");
                        continue;
                    }

                    var iframes = FindPlayerIframes(pageHtml);
                    if (iframes.Count == 0) { res.Log($"⚠️ на сторінці немає iframe{(string.IsNullOrEmpty(_b.PlayerHost) ? "" : " з «" + _b.PlayerHost + "»")}"); continue; }
                    foreach (var iframe in iframes) {
                        res.Log($"🎬 плеєр: {iframe}");
                        string data = await ReadPlayerAsync(iframe, url, res);
                        if (!string.IsNullOrEmpty(data)) {
                            res.Found = true; res.Data = data; res.IframeUrl = iframe; res.PageUrl = url;
                            res.Log($"✅ знайдено потік ({(data.StartsWith("[") ? "плейлист" : "посилання")})");
                            return res;
                        }
                    }
                }
            } catch (Exception ex) {
                res.Log($"❌ {ex.GetBaseException().Message}");
            }
            return res;
        }

        private static string Yes(bool b) => b ? "так" : "ні";

        private bool Accept(PageCheck c) => _b.MatchRule switch {
            "any" => c.AnyMatch,
            "title_and_year" => c.IsImdbSearch ? c.ImdbMatch : c.TitleAndYear,
            _ => c.ImdbOrTitle
        };

        private void SetHeaders(string baseDomain) {
            _client.DefaultRequestHeaders.Clear();
            _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "uk,en;q=0.9");
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Origin", baseDomain);
            _client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", baseDomain + "/");
        }

        private string BuildSearchUrl(string baseDomain, string query, int year, string imdbId, long tmdbId) {
            if (_b.SearchMode != "url") return DleSearch.GetUrl(baseDomain, query);
            string t = _b.SearchUrl;
            if (!t.Contains("{domain}") && !t.StartsWith("http", StringComparison.OrdinalIgnoreCase)) t = "{domain}" + (t.StartsWith("/") ? "" : "/") + t;
            return t.Replace("{domain}", baseDomain)
                    .Replace("{query}", Uri.EscapeDataString(query))
                    .Replace("{year}", year > 0 ? year.ToString() : "")
                    .Replace("{imdb}", imdbId ?? "")
                    .Replace("{tmdb}", tmdbId > 0 ? tmdbId.ToString() : "");
        }

        private List<SearchCard> ParseResults(string html, string baseDomain) {
            if (!string.IsNullOrWhiteSpace(_b.ResultLinkRegex)) {
                var list = new List<SearchCard>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match m in Regex.Matches(html, _b.ResultLinkRegex, RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromSeconds(2))) {
                    string link = m.Groups[1].Value;
                    if (string.IsNullOrEmpty(link) || !seen.Add(link)) continue;
                    // Друга група, якщо є, — назва з картки.
                    string t = m.Groups.Count > 2 ? Regex.Replace(m.Groups[2].Value, "<.*?>", "").Trim() : "";
                    list.Add(new SearchCard(link, t, ""));
                }
                return list;
            }
            string content = html;
            int dleIdx = html.IndexOf("id=\"dle-content\"", StringComparison.OrdinalIgnoreCase);
            if (dleIdx < 0) dleIdx = html.IndexOf("id='dle-content'", StringComparison.OrdinalIgnoreCase);
            if (dleIdx > 0) content = html.Substring(dleIdx);
            bool nothing = html.IndexOf("нічого не знайдено", StringComparison.OrdinalIgnoreCase) >= 0
                        || html.IndexOf("не дав жодних результатів", StringComparison.OrdinalIgnoreCase) >= 0;
            return AshdiSite.Generic.ParseSearchResults(content, baseDomain, nothing);
        }

        private static string Absolute(string link, string baseDomain) {
            link = System.Net.WebUtility.HtmlDecode(link).Replace("\\/", "/");
            if (link.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return link;
            if (link.StartsWith("//")) return "https:" + link;
            return baseDomain + (link.StartsWith("/") ? "" : "/") + link;
        }

        private async Task<string> GetPageAsync(string url, string referer) {
            string html = "";
            if (CfBrowser.IsKnownProtected(url)) html = "Cloudflare";
            else using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10))) {
                try {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    if (!string.IsNullOrEmpty(referer)) req.Headers.Referrer = new Uri(referer);
                    using var resp = await _client.SendAsync(req, cts.Token);
                    html = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync() : "Cloudflare";
                } catch { html = "Cloudflare"; }
            }
            if (CfBrowser.IsProtectionPage(html)) html = await GetWithBrowserAsync(url);
            return CfBrowser.IsProtectionPage(html) ? "" : html;
        }

        private async Task<string> GetWithBrowserAsync(string url) {
            string html = await CfBrowser.GetHtmlAsync(url, 45, Tag);
            if (html != null) return html;
            return await HeadlessBrowser.GetHtmlAsync(url, new Dictionary<string, string> { { "accept-language", "uk,en;q=0.9" } }, CfBrowser.IsProtectionPage, null, Tag);
        }

        /// <summary>Адреси iframe плеєра на сторінці фільму (без трейлерів).</summary>
        private List<string> FindPlayerIframes(string pageHtml) {
            string safe = Regex.Replace(pageHtml, @"<div[^>]*id=['""]trailer(?:_place|-place)['""][^>]*>.*?<\/div>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            var res = new List<string>();
            void Add(string src) {
                src = System.Net.WebUtility.HtmlDecode(src).Replace("\\/", "/").Trim();
                if (src.StartsWith("//")) src = "https:" + src;
                if (!src.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
                string l = src.ToLowerInvariant();
                if (l.Contains("youtube") || l.Contains("trailer") || l.Contains("tr=1") || l.Contains("facebook.com") || l.Contains("googletagmanager")) return;
                if (!string.IsNullOrEmpty(_b.PlayerHost) && l.IndexOf(_b.PlayerHost.ToLowerInvariant(), StringComparison.Ordinal) < 0) return;
                if (!res.Contains(src)) res.Add(src);
            }
            foreach (Match m in Regex.Matches(safe, @"<(?:iframe|div|video|li|a)[^>]+(?:src|data-src|data-iframe|data-player|data-url)=['""]([^'""]+)['""]", RegexOptions.IgnoreCase)) {
                string tag = m.Value.ToLowerInvariant();
                // Для div/li/a беремо тільки адреси, схожі на плеєр, щоб не ходити по звичайних посиланнях.
                if (!tag.StartsWith("<iframe") && string.IsNullOrEmpty(_b.PlayerHost)) continue;
                Add(m.Groups[1].Value);
            }
            foreach (Match m in Regex.Matches(pageHtml, @"""embedUrl""\s*:\s*""([^""]+)""")) Add(m.Groups[1].Value);
            return res.Take(4).ToList();
        }

        /// <summary>Відкриває плеєр і дістає file: (PlayerJS) або пряме посилання. Порожньо — нічого.</summary>
        private async Task<string> ReadPlayerAsync(string iframeUrl, string referer, CustomResult res) {
            string html = "";
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8))) {
                try {
                    using var req = new HttpRequestMessage(HttpMethod.Get, iframeUrl);
                    if (!string.IsNullOrEmpty(referer) && Uri.TryCreate(referer, UriKind.Absolute, out var r)) req.Headers.Referrer = r;
                    req.Headers.TryAddWithoutValidation("sec-fetch-dest", "iframe");
                    using var resp = await _client.SendAsync(req, cts.Token);
                    html = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync() : "";
                    if (!resp.IsSuccessStatusCode) res.Log($"⚠️ плеєр відповів HTTP {(int)resp.StatusCode}");
                } catch (Exception ex) { res.Log($"⚠️ плеєр не відкрився: {ex.GetBaseException().Message}"); }
            }
            if (CfBrowser.IsProtectionPage(html)) { res.Log("🛡️ захист на плеєрі, відкриваю браузером"); html = await GetWithBrowserAsync(iframeUrl); }
            if (string.IsNullOrEmpty(html)) return null;
            string data = ExtractPlayerData(html);
            if (string.IsNullOrEmpty(data)) res.Log("⚠️ у плеєрі немає file: чи .m3u8/.mp4 (можливо, шифрування — тоді потрібен окремий екстрактор)");
            return data;
        }

        private static string ExtractJsVar(string html, string varName) {
            var m1 = Regex.Match(html, @"[\s{,""']" + varName + @"[""']?\s*:\s*'((?:\\'|[^'])*)'");
            if (m1.Success) return m1.Groups[1].Value.Replace("\\'", "'").Replace("\\/", "/");
            var m2 = Regex.Match(html, @"[\s{,""']" + varName + @"[""']?\s*:\s*""((?:\\""|[^""])*)""");
            if (m2.Success) return m2.Groups[1].Value.Replace("\\\"", "\"").Replace("\\/", "/");
            var m3 = Regex.Match(html, @"[\s{,""']" + varName + @"[""']?\s*:\s*(\[.*?\])\s*[,}]", RegexOptions.Singleline);
            if (m3.Success) return m3.Groups[1].Value;
            return "";
        }

        /// <summary>Дані для бази у форматі, який уже вміє показувати HarvesterController (як у ASHDI).</summary>
        public static string ExtractPlayerData(string html) {
            string file = ExtractJsVar(html, "file");
            string sub = ExtractJsVar(html, "subtitle");
            if (!string.IsNullOrEmpty(file)) {
                if (file.StartsWith("[{") || file.StartsWith("{")) {
                    try { JToken.Parse(file); return file; } catch { }
                } else if (file.Contains("http") || file.StartsWith("//")) {
                    return string.IsNullOrEmpty(sub) ? file : file + "|||" + sub;
                }
            }
            // Пряме посилання на потік.
            var direct = Regex.Match(html.Replace("\\/", "/"), @"((?:https?:)?\/\/[^\s""'<>\\]+?\.(?:m3u8|mp4)(?:\?[^\s""'<>\\]*)?)", RegexOptions.IgnoreCase);
            if (direct.Success) {
                string u = direct.Groups[1].Value;
                return u.StartsWith("//") ? "https:" + u : u;
            }
            return null;
        }
    }
}
