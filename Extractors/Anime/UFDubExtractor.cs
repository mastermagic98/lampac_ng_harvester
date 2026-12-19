using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors.Anime
{
    /// <summary>
    /// ufdub.com — українська фандаб-студія (переважно аніме, також мультсеріали й фільми). DLE-пошук POST index.php?do=search.
    /// Сторінка: &lt;h1 class="top-title"&gt;Українська назва (Сезон N)&lt;br&gt;&lt;div class="short-t-or"&gt;Original (Season N)&lt;/div&gt;,
    /// рік — /xfsearch/year/YYYY. Кожен сезон — окрема сторінка.
    /// Плеєр video.ufdub.com/V2/VP.php?ID={id}: масив a=[['1','mp4','https://ufdub.com/video/VIDEOS.php?ID=..&amp;TAB=..&amp;Seriya=1&amp;POS=1'], ...].
    /// VIDEOS.php відповідає 302 на постійний mp4 (api.ufdub.com/UFDUB_UPLOAD/VIDEO/...mp4): переадресацію розкриваємо під час сканування,
    /// щоб проксі Lampac одразу бачив mp4.
    /// </summary>
    public class UFDubExtractor
    {
        public const string Provider = "UFDub";
        public const string PlayerReferer = "https://video.ufdub.com/";
        private const int MaxPages = 6;
        private readonly HttpClient _client;

        // Окремий клієнт без переадресацій: потрібен лише заголовок Location від VIDEOS.php.
        private static readonly HttpClient _noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(10) };

        public UFDubExtractor(HttpClient client) { _client = client; }

        public async Task<bool> ExtractAsync(string domain, AnimeQuery q, long tmdbId) {
            string host = domain.TrimEnd('/');
            var ours = new[] { q.Title, q.OrigTitle, q.EnTitle }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(AnimeText.Norm).Where(x => x.Length > 1).Distinct().ToList();
            if (ours.Count == 0) return false;

            // Картки пошуку пишуть назви по-різному ("Укр / Orig", "Укр Orig (Сезон 4)"), тож тут лише грубий відбір: назва входить у текст картки.
            var links = new List<string>();
            foreach (var text in q.SearchTexts()) {
                string html = await PostSearchAsync(host, text);
                if (html == null) continue;
                foreach (Match m in Regex.Matches(html, "<a class=\"short-t\"\\s+href=\"(https?://[^\"]+\\.html)\"[^>]*>([^<]*)<")) {
                    string card = AnimeText.Norm(HttpUtility.HtmlDecode(m.Groups[2].Value));
                    if (!ours.Any(o => card.Contains(o))) continue;
                    if (!links.Contains(m.Groups[1].Value)) links.Add(m.Groups[1].Value);
                }
                if (links.Count >= MaxPages) break;
            }
            if (links.Count == 0) {
                AppLogger.Log($"[{Provider}] 🔍 Не знайдено: {q.EnTitle ?? q.OrigTitle ?? q.Title}");
                return false;
            }

            var tree = new VoiceTree();
            string firstPage = null;
            foreach (var link in links.Take(MaxPages)) {
                string page = await GetHtmlAsync(link, host + "/");
                if (page == null) continue;

                var h1 = Regex.Match(page, "<h1[^>]*class=\"top-title\"[^>]*>(.*?)</h1>", RegexOptions.Singleline);
                if (!h1.Success) continue;
                string uaName = HtmlText(Regex.Replace(h1.Groups[1].Value, "<br.*$", "", RegexOptions.Singleline));
                string origName = HtmlText(Regex.Match(h1.Groups[1].Value, "short-t-or[^>]*>(.*?)</div>", RegexOptions.Singleline).Groups[1].Value);

                int season = 0;
                bool nameOk = false;
                foreach (var name in new[] { uaName, origName }) {
                    if (NameMatches(name, ours, !q.TitleEndsWithNumber, out int s)) { nameOk = true; if (s > 0) season = s; }
                }
                if (!nameOk) continue;
                if (season <= 0) {
                    var slug = Regex.Match(link, @"(?:sezon|season)-(\d{1,2})(?:\D|$)", RegexOptions.IgnoreCase);
                    season = slug.Success ? int.Parse(slug.Groups[1].Value) : 1;
                }

                string playerUrl = Regex.Match(page, @"https?://video\.ufdub\.com/[^""'\s]*VP\.php\?ID=\d+").Value;
                if (string.IsNullOrEmpty(playerUrl)) continue;
                string player = await GetHtmlAsync(playerUrl, host + "/");
                if (player == null) continue;

                var items = ParsePlayer(player);
                if (items.Count == 0) continue;

                bool looksSerial = items.Count > 1 || Regex.IsMatch(items[0].title, @"^\d+$|сер[іi]я|episode", RegexOptions.IgnoreCase) && link.IndexOf("/film/", StringComparison.OrdinalIgnoreCase) < 0;
                if (looksSerial != q.IsTv) continue;

                int.TryParse(Regex.Match(page, @"/xfsearch/year/(\d{4})").Groups[1].Value, out int year);
                if (q.Year > 0 && year > 0) {
                    bool yearOk = Math.Abs(year - q.Year) <= 1 || (q.IsTv && season > 1 && year >= q.Year);
                    if (!yearOk) continue;
                }

                firstPage ??= link;
                int n = 0;
                foreach (var it in items) {
                    n++;
                    string file = await ResolveMp4Async(it.url);
                    int ep = int.TryParse(Regex.Match(it.title ?? "", @"(\d+)").Groups[1].Value, out int e) ? e : n;
                    tree.Add(string.IsNullOrWhiteSpace(it.tab) || it.tab == "Основа" ? "UFDub" : $"UFDub ({it.tab})", season, ep, file);
                }
            }

            if (tree.EpisodeCount == 0) {
                AppLogger.Log($"[{Provider}] 🔍 Сторінки знайдено, але жодна не збіглася з тайтлом: {q.EnTitle ?? q.OrigTitle ?? q.Title}");
                return false;
            }

            string title = q.Title ?? q.OrigTitle;
            HarvesterDB.AddIframeUrl(tmdbId, Provider, firstPage, q.IsTv);
            HarvesterDB.AddStream(tmdbId, title, q.Year, q.IsTv ? tree.ToSerialJson() : tree.ToMovieJson(), Provider, q.IsTv);
            AppLogger.Log($"[{Provider}] ✅ Знайдено: {title} ({tree.EpisodeCount} серій)");
            return true;
        }

        /// <summary>Назва зі сторінки збігається з нашою; "(Сезон N)" / "(Season N)" або число в кінці — номер сезону.</summary>
        private static bool NameMatches(string name, List<string> ours, bool trailingIsSeason, out int season) {
            season = 0;
            if (string.IsNullOrWhiteSpace(name)) return false;
            var sm = Regex.Match(name, @"\((?:сезон|season)\s*(\d{1,2})\)", RegexOptions.IgnoreCase);
            if (sm.Success) { season = int.Parse(sm.Groups[1].Value); name = name.Remove(sm.Index, sm.Length); }

            foreach (var part in name.Split('/')) {
                string n = AnimeText.Norm(part);
                if (n.Length == 0) continue;
                if (ours.Contains(n)) return true;
                if (!trailingIsSeason) continue;
                var m = Regex.Match(n, @"^(.*?)(\d{1,2})$");
                if (m.Success && ours.Contains(m.Groups[1].Value)) { if (season == 0) season = int.Parse(m.Groups[2].Value); return true; }
            }
            return false;
        }

        /// <summary>a=[['назва','mp4','url'], ...]; записи 'web' (сторонні iframe) пропускаємо. TAB з url — озвучка/версія.</summary>
        public static List<(string title, string url, string tab)> ParsePlayer(string html) {
            var res = new List<(string, string, string)>();
            var a = Regex.Match(html ?? "", @"\ba\s*=\s*\[(.*?)\]\s*\]\s*;", RegexOptions.Singleline);
            if (!a.Success) return res;
            foreach (Match m in Regex.Matches(a.Groups[1].Value + "]", @"\[\s*'([^']*)'\s*,\s*'([^']*)'\s*,\s*'([^']*)'")) {
                if (!m.Groups[2].Value.Equals("mp4", StringComparison.OrdinalIgnoreCase)) continue;
                string url = m.Groups[3].Value.Trim();
                if (url.StartsWith("//")) url = "https:" + url;
                if (!url.StartsWith("http")) continue;
                string tab = HttpUtility.UrlDecode(Regex.Match(url, @"[?&]TAB=([^&]*)").Groups[1].Value);
                res.Add((m.Groups[1].Value.Trim(), url, tab));
            }
            return res;
        }

        /// <summary>VIDEOS.php → 302 на mp4. Якщо переадресації немає — лишаємо як є.</summary>
        private static async Task<string> ResolveMp4Async(string url) {
            if (url.Contains(".mp4", StringComparison.OrdinalIgnoreCase)) return url;
            try {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                // Неповний Chrome-UA сайт відсікає (403), тому повний Firefox-UA.
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64; rv:158.0) Gecko/20100101 Firefox/158.0");
                req.Headers.TryAddWithoutValidation("Referer", PlayerReferer);
                using var res = await _noRedirect.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                var loc = res.Headers.Location;
                if (loc != null && ((int)res.StatusCode / 100 == 3)) {
                    // AbsoluteUri: пробіли й кирилиця в імені файлу екрануються.
                    string target = loc.IsAbsoluteUri ? loc.AbsoluteUri : new Uri(new Uri(url), loc).AbsoluteUri;
                    if (target.StartsWith("http")) return target;
                }
            } catch { }
            return url;
        }

        private static string HtmlText(string s) => Regex.Replace(HttpUtility.HtmlDecode(Regex.Replace(s ?? "", "<[^>]+>", " ")), @"\s+", " ").Trim();

        private async Task<string> PostSearchAsync(string host, string text) {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{host}/index.php?do=search") {
                Content = new FormUrlEncodedContent(new[] {
                    new KeyValuePair<string, string>("do", "search"),
                    new KeyValuePair<string, string>("subaction", "search"),
                    new KeyValuePair<string, string>("story", text)
                })
            };
            req.Headers.TryAddWithoutValidation("Referer", host + "/");
            return await SendAsync(req);
        }

        private async Task<string> GetHtmlAsync(string url, string referer) {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", referer);
            return await SendAsync(req);
        }

        private async Task<string> SendAsync(HttpRequestMessage req) {
            HttpResponseMessage res;
            try { res = await _client.SendAsync(req); }
            catch (Exception ex) { throw new SourceDownException(ex.Message); }
            using (res) {
                int code = (int)res.StatusCode;
                if (code >= 500 || code == 403 || code == 429) throw new SourceDownException($"HTTP {code}");
                if (!res.IsSuccessStatusCode) return null;
                string html = await res.Content.ReadAsStringAsync();
                if (html.Contains("Just a moment") || html.Contains("cf-browser-verification")) throw new SourceDownException("Cloudflare");
                return html;
            }
        }
    }
}
