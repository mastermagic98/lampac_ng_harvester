using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Anime;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>
    /// uakino.best: за Cloudflare. Простий запит отримує "Attention Required", але повний набір
    /// заголовків браузера (Firefox, sec-fetch-*, priority) Cloudflare пропускає — так робить core (src/providers/uakino/web.ts).
    /// З хмарного середовища сайт не перевірено (Cloudflare блокує його IP), тож якщо й тут прийде сторінка захисту,
    /// сайт просто нічого не знаходить і пише про це в журнал.
    /// Пошук: POST /engine/lazydev/dle_search/ajax.php (story, thisUrl=/ua/) → JSON {content: HTML} з .search-result-link.
    /// Плеєр: GET /engine/ajax/playlists.php?news_id={id}&amp;xfield=playlist → {success, response: HTML}
    /// з &lt;li data-file="ashdi.vip/vod/..." data-voice="..."&gt;. Кожен сезон — окрема сторінка ("... 2 сезон").
    /// Беремо лише Ashdi, серії зберігаються мітками [ASHDI_VOD].
    /// </summary>
    public class UakinoBest : AshdiSite
    {
        public override string[] Hosts => new[] { "uakino.best" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uakino.best", true) };
        public override int Order => 16;

        public override bool IsDirect => true;
        public override bool SupportsImdbSearch => false;

        private const int MaxPages = 8;

        private static void BrowserHeaders(HttpRequestMessage req, bool ajax, string baseDomain) {
            req.Version = HttpVersion.Version20;
            req.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64; rv:161.0) Gecko/20100101 Firefox/161.0");
            req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
            req.Headers.TryAddWithoutValidation("Sec-GPC", "1");
            if (ajax) {
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
                req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                req.Headers.TryAddWithoutValidation("Origin", baseDomain);
                req.Headers.TryAddWithoutValidation("Referer", baseDomain + "/ua/");
            } else {
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "document");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "navigate");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-User", "?1");
            }
            req.Headers.TryAddWithoutValidation("Priority", "u=0, i");
        }

        private static async Task<string> SendAsync(HttpClient client, HttpRequestMessage req, CancellationToken ct) {
            using var res = await client.SendAsync(req, ct);
            string body = await res.Content.ReadAsStringAsync();
            if (CfBrowser.IsProtectionPage(body) || body.Contains("Attention Required")) {
                AppLogger.Log($"[ASHDI] 🛡️ uakino.best: Cloudflare не пропустив запит ({(int)res.StatusCode})");
                return null;
            }
            return res.IsSuccessStatusCode ? body : null;
        }

        private static string HtmlText(string s) => Regex.Replace(HttpUtility.HtmlDecode(Regex.Replace(s ?? "", "<[^>]+>", " ")), @"\s+", " ").Trim();

        private static int SeasonOf(string title) {
            var m = Regex.Match(title ?? "", @"(\d+)\s*(?:сезон|season)", RegexOptions.IgnoreCase);
            if (!m.Success) m = Regex.Match(title ?? "", @"(?:сезон|season)\s*(\d+)", RegexOptions.IgnoreCase);
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }

        public override async Task<AshdiDirectResult> ResolveDirectAsync(HttpClient client, string baseDomain, AshdiQuery q, CancellationToken ct)
        {
            if (q.IsImdbSearch) return null;

            using var sreq = new HttpRequestMessage(HttpMethod.Post, $"{baseDomain}/engine/lazydev/dle_search/ajax.php") {
                Content = new StringContent($"story={Uri.EscapeDataString(q.Query)}&thisUrl=%2Fua%2F", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded")
            };
            BrowserHeaders(sreq, true, baseDomain);
            string raw = await SendAsync(client, sreq, ct);
            if (string.IsNullOrEmpty(raw)) return null;
            string html = raw;
            if (raw.TrimStart().StartsWith("{")) { try { html = JObject.Parse(raw)["content"]?.ToString() ?? ""; } catch { } }

            var pages = new List<(string id, string title, int season)>();
            foreach (Match m in Regex.Matches(html, @"<a[^>]+class=""[^""]*search-result-link[^""]*""[^>]+href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.Singleline)) {
                string href = m.Groups[1].Value;
                string id = Regex.Match(href, @"/(\d+)-[^/]*\.html").Groups[1].Value;
                if (string.IsNullOrEmpty(id)) continue;
                string block = m.Groups[2].Value;
                string title = HtmlText(Regex.Match(block, @"class=""(?:searchheading|search-result-title)""[^>]*>(.*?)</", RegexOptions.Singleline).Groups[1].Value);
                string orig = HtmlText(Regex.Match(block, @"class=""(?:search-orig-title|search-result-orig)""[^>]*>(.*?)</", RegexOptions.Singleline).Groups[1].Value);
                int year = int.TryParse(Regex.Match(HtmlText(block), @"\b(19\d\d|20\d\d)\b").Groups[1].Value, out int y) ? y : 0;

                int season = SeasonOf(title);
                bool isTvPage = season > 0 || href.Contains("/seriesss/") || href.Contains("/anime-series/");
                if (isTvPage != q.IsTv) continue;

                string bare = Regex.Replace(title, @"\s*\d+\s*(?:сезон|season).*$", "", RegexOptions.IgnoreCase).Trim();
                if (!TitleMatch.CardMatches(new SearchCard(href, bare, orig), q.CleanTitle, q.OrigTitle, q.Title)) continue;
                // Рік: фільм і перший сезон — ±1, наступні сезони виходять пізніше.
                if (q.Year > 0 && year > 0 && !(Math.Abs(year - q.Year) <= 1 || (q.IsTv && season > 1 && year >= q.Year))) continue;
                if (!pages.Any(p => p.id == id)) pages.Add((id, title, season));
            }
            if (pages.Count == 0) return null;

            var tree = new VoiceTree();
            foreach (var page in pages.Take(q.IsTv ? MaxPages : 1)) {
                using var preq = new HttpRequestMessage(HttpMethod.Get, $"{baseDomain}/engine/ajax/playlists.php?news_id={page.id}&xfield=playlist");
                BrowserHeaders(preq, true, baseDomain);
                string pj = await SendAsync(client, preq, ct);
                if (string.IsNullOrEmpty(pj) || !pj.TrimStart().StartsWith("{")) continue;
                var root = JObject.Parse(pj);
                if (root["success"]?.Value<bool>() != true) continue;
                string list = root["response"]?.ToString() ?? "";

                int n = 0;
                foreach (Match li in Regex.Matches(list, @"<li([^>]*\bdata-file=""[^""]+""[^>]*)>(.*?)</li>", RegexOptions.Singleline)) {
                    string attrs = li.Groups[1].Value;
                    string file = HttpUtility.HtmlDecode(Regex.Match(attrs, @"data-file=""([^""]+)""").Groups[1].Value);
                    if (file.StartsWith("//")) file = "https:" + file;
                    if (!Regex.IsMatch(file, @"ashdi\.(?:vip|me)/vod/\d+", RegexOptions.IgnoreCase)) continue;
                    string voice = HttpUtility.HtmlDecode(Regex.Match(attrs, @"data-voice=""([^""]*)""").Groups[1].Value);
                    string text = HtmlText(li.Groups[2].Value);
                    n++;
                    if (!q.IsTv) { tree.Add(string.IsNullOrWhiteSpace(voice) ? text : voice, 1, 1, MikaiExtractor.Marker + file); continue; }

                    var em = Regex.Match(text, @"(?:серія|сер|епізод|ep|e)\s*(\d+)", RegexOptions.IgnoreCase);
                    if (!em.Success) em = Regex.Match(text, @"(\d+)\s*(?:серія|сер|епізод)", RegexOptions.IgnoreCase);
                    if (!em.Success) em = Regex.Match(text, @"^(\d+)$");
                    int ep = em.Success ? int.Parse(em.Groups[1].Value) : n;
                    tree.Add(voice, page.season > 0 ? page.season : 1, ep, MikaiExtractor.Marker + file);
                }
            }

            if (tree.EpisodeCount == 0) return null;
            return new AshdiDirectResult {
                StreamJson = q.IsTv ? tree.ToSerialJson() : tree.ToMovieJson(),
                Summary = $"сторінок: {Math.Min(pages.Count, q.IsTv ? MaxPages : 1)}, серій/озвучок: {tree.EpisodeCount}"
            };
        }
    }
}
