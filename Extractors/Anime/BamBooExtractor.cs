using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors.Anime
{
    /// <summary>
    /// bambooua.com — азійські дорами українською (озвучення і субтитри). DLE-пошук index.php?do=search&amp;story=,
    /// на сторінці: "Оригінальна назва: English / 원제", "Рік прем'єри", а плеєр — `const playlist = [...]` (формат playerjs)
    /// з прямими посиланнями на m3u8 (hls.bambooua.com). Кожен сезон — окрема сторінка.
    /// </summary>
    public class BamBooExtractor
    {
        public const string Provider = "BamBoo";
        private const int MaxPages = 5;
        private readonly HttpClient _client;

        public BamBooExtractor(HttpClient client) { _client = client; }

        public async Task<bool> ExtractAsync(string domain, AnimeQuery q, long tmdbId) {
            string host = domain.TrimEnd('/');

            var links = new List<string>();
            foreach (var text in q.SearchTexts()) {
                string html = await GetHtmlAsync($"{host}/index.php?do=search&subaction=search&story={HttpUtility.UrlEncode(text)}", host + "/");
                if (html == null) continue;
                foreach (Match m in Regex.Matches(html, "class=\"link-title\"\\s+href=\"(https?://[^\"]+\\.html)\""))
                    if (!links.Contains(m.Groups[1].Value)) links.Add(m.Groups[1].Value);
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

                string origLine = HtmlText(Regex.Match(page, "Оригінальна назва:\\s*</span>\\s*<span[^>]*>(.*?)</span>", RegexOptions.Singleline).Groups[1].Value);
                int.TryParse(Regex.Match(page, "/xfsearch/year/(\\d{4})/").Groups[1].Value, out int year);
                int nameSeason = NameSeason(origLine, q, out bool nameOk);
                if (!nameOk) continue;

                var playlist = Regex.Match(page, @"const\s+playlist\s*=\s*(\[.*?\])\s*;", RegexOptions.Singleline);
                if (!playlist.Success) continue;
                JArray items;
                try { items = JArray.Parse(playlist.Groups[1].Value); } catch { continue; }

                var files = new List<(string voice, string ep, string file)>();
                Collect(items, null, null, files);
                if (files.Count == 0) continue;

                bool looksSerial = files.Count > 1 || files.Any(f => Regex.IsMatch(f.ep ?? "", "Сер[іи]я|Episode", RegexOptions.IgnoreCase));
                if (looksSerial != q.IsTv) continue;

                // Рік: фільм — ±1; серіал — перший сезон ±1, наступні сезони виходять пізніше.
                int pathSeason = files.Select(f => Regex.Match(f.file, @"/s(\d{1,2})/", RegexOptions.IgnoreCase)).Where(m => m.Success).Select(m => int.Parse(m.Groups[1].Value)).FirstOrDefault();
                int season = pathSeason > 0 ? pathSeason : (nameSeason > 0 ? nameSeason : 1);
                if (q.Year > 0 && year > 0) {
                    bool yearOk = Math.Abs(year - q.Year) <= 1 || (q.IsTv && season > 1 && year >= q.Year);
                    if (!yearOk) continue;
                }

                firstPage ??= link;
                int n = 0;
                foreach (var f in files) {
                    n++;
                    int ep = int.TryParse(Regex.Match(f.ep ?? "", @"(\d+)").Groups[1].Value, out int e) ? e : n;
                    tree.Add(f.voice, season, ep, f.file);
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

        /// <summary>Чи "Оригінальна назва" (через " / ") збігається з нашою; число в кінці (Love By Chance 2) — номер сезону.</summary>
        private static int NameSeason(string origLine, AnimeQuery q, out bool ok) {
            ok = false;
            if (string.IsNullOrWhiteSpace(origLine)) return 0;
            var ours = new[] { q.Title, q.OrigTitle, q.EnTitle }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(AnimeText.Norm).Where(x => x.Length > 0).Distinct().ToList();
            foreach (var part in origLine.Split('/')) {
                string n = AnimeText.Norm(part);
                if (n.Length == 0) continue;
                if (ours.Contains(n)) { ok = true; return 0; }
                var m = Regex.Match(n, @"^(.*?)(\d{1,2})$");
                if (m.Success && ours.Contains(m.Groups[1].Value)) { ok = true; return int.Parse(m.Groups[2].Value); }
            }
            return 0;
        }

        private static void Collect(JToken node, string voice, string ep, List<(string voice, string ep, string file)> res) {
            if (node is JArray arr) { foreach (var x in arr) Collect(x, voice, ep, res); return; }
            if (!(node is JObject o)) return;
            string title = o["title"]?.ToString();
            string file = o["file"]?.ToString();
            if (!string.IsNullOrEmpty(file)) {
                if (file.Contains(".m3u8") || file.Contains(".mp4")) res.Add((voice ?? title, voice == null ? null : title, file.StartsWith("//") ? "https:" + file : file));
                return;
            }
            if (o["folder"] != null) {
                // Перший рівень — озвучка/субтитри; глибші рівні (сезон) не змінюють озвучку.
                Collect(o["folder"], voice ?? title, ep, res);
            }
        }

        private static string HtmlText(string s) => HttpUtility.HtmlDecode(Regex.Replace(s ?? "", "<[^>]+>", " ")).Replace("&#58;", ":").Trim();

        private async Task<string> GetHtmlAsync(string url, string referer) {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", referer);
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
