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

        static JObject Card(long id, string name, string image)
        {
            var card = new JObject { ["id"] = id, ["name"] = name };
            var img = TmdbImage.Match(image ?? "");
            if (img.Success) card["profile_path"] = img.Groups[1].Value;
            return card;
        }

        /// <summary>Люди зі списку: зі schema.org, якщо він там є, інакше з карток сторінки (фільтри й пошук).</summary>
        public static List<JObject> People(string html)
        {
            var list = new List<JObject>();
            var items = Ld(html).Select(x => x["mainEntity"]?["itemListElement"] as JArray).FirstOrDefault(x => x != null);
            if (items != null)
            {
                foreach (var p in items.Select(x => x["item"]).OfType<JObject>())
                    if (long.TryParse(((string)p["url"])?.Split('/').Last(), out long id))
                        list.Add(Card(id, (string)p["name"], (string)p["image"]));
            }
            return list.Count > 0 ? list : Links(html);
        }

        static List<JObject> Links(string html)
        {
            var list = new List<JObject>();
            foreach (Match m in PersonLink.Matches(html))
            {
                var name = SpanText.Match(m.Groups[2].Value);
                if (name.Success && long.TryParse(m.Groups[1].Value, out long id) && list.All(x => (long)x["id"] != id))
                    list.Add(Card(id, WebUtility.HtmlDecode(name.Groups[1].Value), m.Groups[2].Value));
            }
            return list;
        }

        /// <summary>Сторінка людини: description, height, countries, awards, partners. null — розмітки немає.</summary>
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
                ["partners"] = partners
            };
        }

        // schema.org дозволяє і одне значення, і масив.
        static IEnumerable<JToken> Many(JToken t) => t == null || t.Type == JTokenType.Null ? Enumerable.Empty<JToken>() : t is JArray a ? a : new[] { t };
        #endregion
    }
}
