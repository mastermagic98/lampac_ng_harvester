using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Дані для модуля «Особи» (Core/PersonsPlugin.cs): популярні актори, пошук за ім'ям, сторінка особи.
    /// Люди, біографія, нагороди й колеги беруться з getshows.io (GetShowsPersons), фільмографія — з TMDB:
    /// id людей однакові, а картки з TMDB id відкриваються в Lampa і перевіряються через UaFlag.
    /// Якщо getshows.io недоступний або людини там немає, усе береться з TMDB.
    /// </summary>
    public static class Persons
    {
        const string Api = "https://api.themoviedb.org/3/";
        const int CacheLimit = 500;

        static readonly HttpClient _http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(15) };
        static readonly ConcurrentDictionary<string, (DateTime until, JObject json)> _cache = new();

        // Ток-шоу, новини, реаліті: гостьові появи, які інакше витісняють ролі.
        static readonly HashSet<int> ShowGenres = new HashSet<int> { 10763, 10764, 10767 };

        #region запити
        static async Task<JObject> Get(string path, string query, TimeSpan life)
        {
            string key = path + "?" + query;
            if (_cache.TryGetValue(key, out var hit) && hit.until > DateTime.UtcNow) return hit.json;

            using var res = await _http.GetAsync($"{Api}{path}?api_key={TvInfo.TmdbApiKey}&{query}");
            if (!res.IsSuccessStatusCode) return null;
            var json = JObject.Parse(await res.Content.ReadAsStringAsync());

            Remember(key, json, life);
            return json;
        }

        static void Remember(string key, JObject json, TimeSpan life)
        {
            if (_cache.Count >= CacheLimit)
                foreach (var old in _cache.OrderBy(x => x.Value.until).Take(CacheLimit / 4).Select(x => x.Key).ToList()) _cache.TryRemove(old, out _);
            _cache[key] = (DateTime.UtcNow + life, json);
        }

        /// <summary>null — сторінки немає або getshows.io недоступний; відповідь кешується лише після вдалого запиту.</summary>
        static async Task<JObject> GetShowsPage(string path, TimeSpan life, Func<string, JObject> parse)
        {
            string key = "gs:" + path;
            if (_cache.TryGetValue(key, out var hit) && hit.until > DateTime.UtcNow) return hit.json;

            string html = await GetShowsPersons.Page(path);
            if (html == null) return null;
            var json = html == "" ? null : parse(html);
            Remember(key, json, life);
            return json;
        }

        static Task<JObject> GetShowsList(string path, TimeSpan life) =>
            GetShowsPage(path, life, html => new JObject { ["results"] = new JArray(GetShowsPersons.People(html)) });

        /// <summary>Рядки головної сторінки, як на getshows.io/persons. Без сайту — лише популярні з TMDB.</summary>
        public static async Task<JObject> Home()
        {
            // «Народилися сьогодні» міняється щодня.
            var hub = await GetShowsPage("/persons", TimeSpan.FromHours(4), GetShowsPersons.Hub);
            if (hub?["rows"].HasValues == true) return hub;
            var popular = People(await Get("person/popular", "language=uk-UA&page=1", TimeSpan.FromHours(12)), onlyKnown: true);
            return popular == null ? null : new JObject
            {
                ["total"] = "",
                ["rows"] = new JArray(new JObject { ["title"] = "Зараз популярні", ["type"] = "persons", ["results"] = popular["results"] })
            };
        }

        static readonly Dictionary<string, string> Filters = new Dictionary<string, string>
        {
            ["actor"] = "prof=actor&", ["director"] = "prof=director&", ["female"] = "gender=female&", ["male"] = "gender=male&", ["ua"] = "ua=1&"
        };

        /// <summary>Усі люди: filter — ключ Filters або порожньо. Без сайту працює лише список без фільтра (TMDB).</summary>
        public static async Task<JObject> List(string filter, int page)
        {
            string query = Filters.GetValueOrDefault(filter ?? "", "");
            var list = await GetShowsList($"/persons?{query}page={page}", TimeSpan.FromHours(12));
            if (list != null) return list;
            if (query != "") return null;
            return People(await Get("person/popular", $"language=uk-UA&page={page}", TimeSpan.FromHours(12)), onlyKnown: true);
        }

        /// <summary>Спершу знайдені в каталозі getshows.io, далі решта з TMDB: там людей значно більше.</summary>
        public static async Task<JObject> Search(string name)
        {
            string q = Uri.EscapeDataString(name);
            var site = GetShowsList("/persons?q=" + q, TimeSpan.FromHours(6));
            var tmdb = People(await Get("search/person", $"language=uk-UA&include_adult=false&query={q}", TimeSpan.FromHours(6)), onlyKnown: false);
            var first = await site;
            if (first == null && tmdb == null) return null;

            return new JObject
            {
                ["results"] = new JArray(Items(first?["results"]).Concat(Items(tmdb?["results"]))
                    .GroupBy(x => (long)x["id"]).Select(g => g.First().DeepClone()))
            };
        }

        public static async Task<JObject> Info(long id)
        {
            var site = GetShowsPage($"/persons/{id}", TimeSpan.FromHours(24), GetShowsPersons.Person);
            var src = await Get($"person/{id}", "language=uk-UA&append_to_response=combined_credits,translations", TimeSpan.FromHours(24));
            var extra = await site;
            return src == null ? null : Page(src, extra, UaFlag.Check);
        }
        #endregion

        #region перетворення
        static JObject People(JObject src, bool onlyKnown)
        {
            if (src == null) return null;
            var list = new JArray();
            foreach (var p in Items(src["results"]))
            {
                if (p.Value<bool?>("adult") == true) continue;
                if (onlyKnown && (string.IsNullOrEmpty((string)p["profile_path"]) || !p["known_for"].HasValues)) continue;
                var card = Pick(p, "id", "name", "profile_path", "gender", "known_for_department");
                card["note"] = string.Join(", ", Items(p["known_for"]).Select(x => (string)(x["title"] ?? x["name"])).Where(x => !string.IsNullOrEmpty(x)).Take(2));
                list.Add(card);
            }
            return new JObject { ["results"] = list };
        }

        /// <summary>Сторінка особи: src — відповідь TMDB, extra — GetShowsPersons.Person або null, uaFlag(id, isTv) — значення UaFlag.</summary>
        public static JObject Page(JObject src, JObject extra, Func<long, bool, int> uaFlag)
        {
            var person = Pick(src, "id", "name", "profile_path", "birthday", "deathday", "place_of_birth", "known_for_department", "gender");
            // Української біографії часто немає: тоді короткий опис з getshows.io і повна англійська окремо.
            string bio = ((string)src["biography"])?.Trim();
            if (string.IsNullOrEmpty(bio))
            {
                bio = ((string)extra?["description"])?.Trim();
                person["biography_en"] = ((string)Items(src["translations"]?["translations"]).FirstOrDefault(t => (string)t["iso_639_1"] == "en")?["data"]?["biography"])?.Trim() ?? "";
            }
            person["biography"] = bio ?? "";
            if (extra != null)
                foreach (string n in new[] { "height", "countries", "awards", "prizes" }) person[n] = extra[n]?.DeepClone();

            var cast = Works(src["combined_credits"]?["cast"]);
            var crew = Works(src["combined_credits"]?["crew"]);
            var roles = cast.Where(x => !IsShow(x)).ToList();

            var rows = new JArray();
            void Add(string type, IEnumerable<JObject> items)
            {
                var arr = new JArray(items.Select(Card));
                if (arr.Count > 0) rows.Add(new JObject { ["type"] = type, ["results"] = arr });
            }

            Add("ua", roles.Concat(crew).GroupBy(Key).Select(g => g.First())
                .Where(x => uaFlag((long)x["id"], IsTv(x)) == UaFlag.Found).OrderByDescending(Votes));
            // Для режисера чи сценариста його роботи важливіші за епізодичні ролі.
            bool actor = (string)src["known_for_department"] is null or "" or "Acting";
            if (!actor) Add("crew", crew);
            Add("movie", roles.Where(x => !IsTv(x)));
            Add("tv", roles.Where(IsTv));
            if (actor) Add("crew", crew);
            Add("show", cast.Where(IsShow));

            return new JObject { ["person"] = person, ["rows"] = rows, ["partners"] = extra?["partners"]?.DeepClone() ?? new JArray() };
        }

        static List<JObject> Works(JToken list) => Items(list)
            .Where(x => x.Value<bool?>("adult") != true && x.Value<long?>("id") > 0 && (string)x["media_type"] is "movie" or "tv")
            .GroupBy(Key).Select(g => g.First()) // одна робота кілька разів: різні ролі чи посади
            .OrderByDescending(Votes).ToList();

        static JObject Card(JObject x)
        {
            var card = Pick(x, "id", "title", "original_title", "name", "original_name", "release_date", "first_air_date",
                "poster_path", "backdrop_path", "vote_average", "vote_count", "overview", "genre_ids", "original_language", "media_type");
            card["source"] = "tmdb";
            return card;
        }

        static IEnumerable<JObject> Items(JToken list) => (list as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>();
        static bool IsTv(JObject x) => (string)x["media_type"] == "tv";
        static bool IsShow(JObject x) => IsTv(x) && x["genre_ids"] is JArray g && g.Any(i => ShowGenres.Contains((int)i));
        static string Key(JObject x) => (string)x["media_type"] + (string)x["id"];
        static int Votes(JObject x) => x.Value<int?>("vote_count") ?? 0;

        static JObject Pick(JObject src, params string[] names)
        {
            var res = new JObject();
            foreach (string n in names)
                if (src[n] != null && src[n].Type != JTokenType.Null) res[n] = src[n].DeepClone();
            return res;
        }
        #endregion
    }
}
