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
    /// Фільмографія має TMDB id, тож картки відкриваються в Lampa, а UaFlag показує, що з неї є українською.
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

            if (_cache.Count >= CacheLimit)
                foreach (var old in _cache.OrderBy(x => x.Value.until).Take(CacheLimit / 4).Select(x => x.Key).ToList()) _cache.TryRemove(old, out _);
            _cache[key] = (DateTime.UtcNow + life, json);
            return json;
        }

        /// <summary>null — TMDB не відповів.</summary>
        public static async Task<JObject> Popular(int page) =>
            People(await Get("person/popular", $"language=uk-UA&page={page}", TimeSpan.FromHours(12)), onlyKnown: true);

        public static async Task<JObject> Search(string name, int page) =>
            People(await Get("search/person", $"language=uk-UA&include_adult=false&page={page}&query={Uri.EscapeDataString(name)}", TimeSpan.FromHours(6)), onlyKnown: false);

        public static async Task<JObject> Info(long id)
        {
            var src = await Get($"person/{id}", "language=uk-UA&append_to_response=combined_credits,translations", TimeSpan.FromHours(24));
            return src == null ? null : Page(src, UaFlag.Check);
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
                list.Add(Pick(p, "id", "name", "original_name", "profile_path", "gender", "known_for_department"));
            }
            return new JObject { ["results"] = list, ["page"] = src["page"], ["total_pages"] = src["total_pages"] };
        }

        /// <summary>Сторінка особи з відповіді TMDB. uaFlag(id, isTv) повертає значення UaFlag.</summary>
        public static JObject Page(JObject src, Func<long, bool, int> uaFlag)
        {
            var person = Pick(src, "id", "name", "profile_path", "birthday", "deathday", "place_of_birth", "known_for_department", "gender");
            string bio = ((string)src["biography"])?.Trim();
            string lang = "uk";
            if (string.IsNullOrEmpty(bio))
            {
                // Української біографії в TMDB часто немає: краще англійська з позначкою, ніж порожньо.
                lang = "en";
                bio = ((string)Items(src["translations"]?["translations"]).FirstOrDefault(t => (string)t["iso_639_1"] == "en")?["data"]?["biography"])?.Trim();
            }
            person["biography"] = bio ?? "";
            person["biography_lang"] = string.IsNullOrEmpty(bio) ? "" : lang;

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

            return new JObject { ["person"] = person, ["rows"] = rows };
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
