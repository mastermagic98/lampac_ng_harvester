using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Читає сторінки людей з getshows.io. API сайту (/developers) дає про людей лише пошук
    /// і потребує особистого ключа; біографії, нагород і популярних там немає. У сторінках є розмітка schema.org (JSON-LD),
    /// а id людей збігаються з TMDB. robots.txt просить паузу 1 с між запитами: запити йдуть по одному.
    /// </summary>
    public static class GetShowsPersons
    {
        public const string Host = "https://getshows.io";
        static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);
        static readonly TimeSpan PauseAfterError = TimeSpan.FromMinutes(5);

        static readonly HttpClient _http = CreateClient();
        static readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        static DateTime _next = DateTime.MinValue;
        static DateTime _pausedUntil = DateTime.MinValue;

        static HttpClient CreateClient()
        {
            var c = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(8) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("KMM.Harvester");
            return c;
        }

        #region запити
        /// <summary>HTML сторінки; "" — сторінки немає (404); null — сайт недоступний.</summary>
        public static async Task<string> Page(string path)
        {
            if (DateTime.UtcNow < _pausedUntil) return null;
            await _gate.WaitAsync();
            try
            {
                if (DateTime.UtcNow < _pausedUntil) return null;
                var wait = _next - DateTime.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);

                using var res = await _http.GetAsync(Host + path);
                if (res.StatusCode == HttpStatusCode.NotFound) return "";
                if (res.IsSuccessStatusCode) return await res.Content.ReadAsStringAsync();
                Console.WriteLine($"KMM.Harvester getshows: {(int)res.StatusCode} {path}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Console.WriteLine("KMM.Harvester getshows: " + ex.Message);
            }
            finally
            {
                _next = DateTime.UtcNow + Gap;
                _gate.Release();
            }
            _pausedUntil = DateTime.UtcNow + PauseAfterError; // поки сайт не відповідає, працює лише TMDB
            return null;
        }
        #endregion

        #region розбір
        static readonly Regex LdJson = new Regex(@"<script type=""application/ld\+json"">(.*?)</script>", RegexOptions.Singleline | RegexOptions.Compiled);
        static readonly Regex PersonLink = new Regex(@"<a\b[^>]*?href=""https://getshows\.io/persons/(\d+)""[^>]*>(.*?)</a>", RegexOptions.Singleline | RegexOptions.Compiled);
        static readonly Regex TmdbImage = new Regex(@"image\.tmdb\.org/t/p/\w+(/[\w.-]+)", RegexOptions.Compiled);
        static readonly Regex SpanText = new Regex(@"<span\b[^>]*>\s*([^<>]*[^<>\s])\s*</span>", RegexOptions.Compiled);

        static IEnumerable<JObject> Ld(string html)
        {
            foreach (Match m in LdJson.Matches(html))
            {
                JObject json = null;
                try { json = JToken.Parse(m.Groups[1].Value) as JObject; } catch (Newtonsoft.Json.JsonException) { }
                if (json != null) yield return json;
            }
        }

        static readonly Regex FilmTitle = new Regex(@"<a\b[^>]*?href=""https://getshows\.io/films/(\d+)""[^>]*>\s*([^<>]*[^<>\s])\s*</a>", RegexOptions.Compiled);
        static readonly Regex Heading = new Regex(@"<h2\b[^>]*>(.*?)</h2>", RegexOptions.Singleline | RegexOptions.Compiled);
        static readonly Regex Total = new Regex(@"</h1>\s*<p[^>]*>\s*([\d\s]+)<", RegexOptions.Compiled);
        const string AllPeople = "id=\"people-heading\"";

        /// <summary>Головна /persons: total — людей у каталозі, rows — рядки сайту (title, results); у рядка з фільмами type = films.</summary>
        public static JObject Hub(string html)
        {
            int end = html.IndexOf(AllPeople, StringComparison.Ordinal);
            string top = end > 0 ? html.Substring(0, end) : html;
            var heads = Heading.Matches(top);
            var rows = new JArray();
            for (int i = 0; i < heads.Count; i++)
            {
                int from = heads[i].Index + heads[i].Length;
                string part = top.Substring(from, (i + 1 < heads.Count ? heads[i + 1].Index : top.Length) - from);
                var films = Films(part);
                var items = films.Count > 0 ? films : Links(part);
                if (items.Count < 3) continue;
                rows.Add(new JObject { ["title"] = Text(heads[i].Groups[1].Value), ["type"] = films.Count > 0 ? "films" : "persons", ["results"] = new JArray(items) });
            }
            return new JObject { ["total"] = Regex.Replace(Total.Match(html).Groups[1].Value, @"\s", ""), ["rows"] = rows };
        }

        /// <summary>Люди зі сторінки списку чи пошуку. На головній рядки над розділом «Усі люди» пропускаються.</summary>
        public static List<JObject> People(string html)
        {
            int from = html.IndexOf(AllPeople, StringComparison.Ordinal);
            return Links(from > 0 ? html.Substring(from) : html);
        }

        // «Зараз у кіно»: постер і назва окремими посиланнями, далі актори фільму.
        static List<JObject> Films(string html)
        {
            var list = new List<JObject>();
            var titles = FilmTitle.Matches(html);
            int from = 0;
            for (int i = 0; i < titles.Count; i++)
            {
                int to = i + 1 < titles.Count ? titles[i + 1].Index : html.Length;
                // Постер іде перед назвою, після акторів попереднього фільму: беремо останнє зображення перед назвою поза <noscript>.
                string poster = TmdbImage.Matches(html.Substring(from, titles[i].Index - from)).LastOrDefault()?.Groups[1].Value;
                int start = titles[i].Index + titles[i].Length;
                var film = new JObject
                {
                    ["id"] = long.Parse(titles[i].Groups[1].Value),
                    ["title"] = WebUtility.HtmlDecode(titles[i].Groups[2].Value),
                    ["note"] = string.Join(", ", Links(html.Substring(start, to - start)).Select(x => (string)x["name"])),
                    ["media_type"] = "movie",
                    ["source"] = "tmdb"
                };
                if (poster != null) film["poster_path"] = poster;
                list.Add(film);
                from = start;
            }
            return list;
        }

        static string Text(string html) => WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, "<[^>]+>", " "), @"\s+", " ")).Trim();

        // note — другий рядок картки: «Скрудж і духи Різдва · 2026», «48 років», «54 фільми й серіали».
        static List<JObject> Links(string html)
        {
            var list = new List<JObject>();
            foreach (Match m in PersonLink.Matches(html))
            {
                var texts = SpanText.Matches(m.Groups[2].Value).Select(x => WebUtility.HtmlDecode(x.Groups[1].Value)).Distinct().ToList();
                if (texts.Count == 0 || !long.TryParse(m.Groups[1].Value, out long id) || list.Any(x => (long)x["id"] == id)) continue;
                var card = new JObject { ["id"] = id, ["name"] = texts[0] };
                var img = TmdbImage.Match(m.Groups[2].Value);
                if (img.Success) card["profile_path"] = img.Groups[1].Value;
                if (texts.Count > 1) card["note"] = texts[1];
                list.Add(card);
            }
            return list;
        }

        /// <summary>Сторінка людини: description, height, countries, awards (список рядків), prizes (вкладка «Нагороди»), partners. null — розмітки немає.</summary>
        public static JObject Person(string html)
        {
            var ld = Ld(html).FirstOrDefault(x => (string)x["@type"] == "Person");
            if (ld == null) return null;

            var partners = new JArray();
            int from = html.IndexOf("Часто працює з", StringComparison.Ordinal);
            if (from > 0)
            {
                int to = html.IndexOf("<h2", from, StringComparison.Ordinal);
                foreach (var p in Links(to > 0 ? html.Substring(from, to - from) : html.Substring(from))) partners.Add(p);
            }

            return new JObject
            {
                ["description"] = (string)ld["description"],
                ["height"] = ld["height"]?["value"],
                ["countries"] = new JArray(Many(ld["nationality"]).Select(x => (string)x["name"]).Where(x => x != null)),
                ["awards"] = new JArray(Many(ld["award"]).Select(x => (string)x)),
                ["prizes"] = Prizes(html),
                ["partners"] = partners
            };
        }

        static readonly Regex PrizePanel = new Regex(@"<section\s[^>]*id=""award-panel-[^>]*>(.*?)</section>", RegexOptions.Singleline | RegexOptions.Compiled);
        // Усередині панелі по черзі йдуть рік, група («Перемоги» / «Номінації») і самі записи.
        static readonly Regex PrizeToken = new Regex(@"<h4 class=""ta-year""[^>]*>(?<year>.*?)</h4>|<li class=""(?<cls>ta-entry[^""]*)""[^>]*>(?<entry>.*?)</li>", RegexOptions.Singleline | RegexOptions.Compiled);
        static readonly Regex OtherPrize = new Regex(@"<li class=""pp-award""[^>]*>(.*?)</li>", RegexOptions.Singleline | RegexOptions.Compiled);
        static readonly Regex WorkLink = new Regex(@"getshows\.io/(films|series)/(\d+)""", RegexOptions.Compiled);

        /// <summary>Вкладка «Нагороди»: summary, list (премії із записами) і other («Інші відзнаки»). null — нагород немає.</summary>
        static JObject Prizes(string html)
        {
            var list = new JArray();
            foreach (Match panel in PrizePanel.Matches(html))
            {
                string body = panel.Groups[1].Value;
                string label = ByClass(body, "ta-label");
                string name = Text(Regex.Match(body, "<em>(.*?)</em>", RegexOptions.Singleline).Groups[1].Value);
                string years = label.StartsWith(name) ? label.Substring(name.Length).Trim(' ', '·') : "";
                string year = years.Contains('–') ? "" : years; // одна церемонія: окремого заголовка року немає
                var entries = new JArray();
                foreach (Match t in PrizeToken.Matches(body))
                {
                    if (t.Groups["year"].Success) { year = Text(t.Groups["year"].Value); continue; }
                    string e = t.Groups["entry"].Value;
                    string title = ByClass(e, "ta-work__title"), category = ByClass(e, "ta-work__category");
                    var entry = new JObject
                    {
                        ["year"] = year,
                        ["win"] = !t.Groups["cls"].Value.Contains("nominee"),
                        ["title"] = title == "" && category == "" ? Text(e) : title,
                        ["category"] = category
                    };
                    var work = WorkLink.Match(e);
                    if (work.Success) { entry["tv"] = work.Groups[1].Value == "series"; entry["id"] = long.Parse(work.Groups[2].Value); }
                    var poster = TmdbImage.Match(e);
                    if (poster.Success) entry["poster_path"] = poster.Groups[1].Value;
                    entries.Add(entry);
                }
                if (name == "" || entries.Count == 0) continue;
                list.Add(new JObject
                {
                    ["name"] = name,
                    ["years"] = years,
                    ["score"] = ByClass(body, "ta-key", "div"),
                    ["image"] = Regex.Match(body, @"class=""ta-head__statue""[^>]*src=""(https://getshows\.io/[^""]+)""").Groups[1].Value,
                    ["entries"] = entries
                });
            }

            var other = new JArray(OtherPrize.Matches(html).Select(m => m.Groups[1].Value).Select(x => new JObject
            {
                ["name"] = ByClass(x, "pp-award__name"), ["category"] = ByClass(x, "pp-award__cat"), ["years"] = ByClass(x, "pp-award__years")
            }).Where(x => (string)x["name"] != ""));

            if (list.Count == 0 && other.Count == 0) return null;
            return new JObject { ["summary"] = ByClass(html, "ta-summary"), ["list"] = list, ["other"] = other };
        }

        /// <summary>Текст першого елемента, у якого клас починається з cls.</summary>
        static string ByClass(string html, string cls, string tag = @"\w+") =>
            Text(Regex.Match(html, $@"<({tag})\s[^>]*?class=""{cls}[""\s][^>]*>(.*?)</\1>", RegexOptions.Singleline).Groups[2].Value);

        // schema.org дозволяє і одне значення, і масив.
        static IEnumerable<JToken> Many(JToken t) => t == null || t.Type == JTokenType.Null ? Enumerable.Empty<JToken>() : t is JArray a ? a : new[] { t };
        #endregion
    }
}
