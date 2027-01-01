using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Календар виходу всіх серіалів і фільмів на 30 днів для плагіна Lampa (CalendarPlugin).
    /// Серії — один запит api.tvmaze.com/schedule/full на добу (CC BY-SA); назву, постер і id картки дає TMDb за IMDb/TheTVDB.
    /// Фільми — TMDb: прокат в Україні, а для решти помітних фільмів світова прем'єра.
    /// </summary>
    public static class ReleaseCalendar
    {
        public const int Days = 30;
        private const string Tmdb = "https://api.themoviedb.org/3/";
        private const string DataPath = "database/Harvester/release_calendar.json";
        private const string TitlesPath = "database/Harvester/release_calendar_titles.json";

        // Новини, токшоу, спорт та ігрові шоу виходять щодня і забили б календар.
        private static readonly HashSet<string> ShowTypes = new HashSet<string> { "Scripted", "Animation", "Documentary", "Reality" };
        private static readonly HashSet<string> BlockedCountries = new HashSet<string> { "RU", "BY" };

        public class Item
        {
            [JsonProperty("type")] public string Type;       // tv | movie
            [JsonProperty("id")] public long Id;             // TMDb
            [JsonProperty("title")] public string Title;
            [JsonProperty("original")] public string Original;
            [JsonProperty("poster")] public string Poster;
            [JsonProperty("year")] public string Year;
            [JsonProperty("vote")] public double Vote;
            [JsonProperty("s")] public int Season;
            [JsonProperty("from")] public int From;
            [JsonProperty("to")] public int To;
            [JsonProperty("name")] public string Name;       // назва серії, коли вона одна
            [JsonProperty("world")] public bool World;       // фільм: світова прем'єра, а не прокат в Україні
            [JsonProperty("weight")] public double Weight;   // 0..100, популярність для порядку; фільми в українському прокаті — понад 100, щоб не губились серед серіалів
        }

        private class Title
        {
            public long Id;                                  // 0 — на TMDb немає
            public string Name, Original, Poster, Year;
            public double Vote;
            public DateTime At;
        }

        private class Data
        {
            public DateTime At;
            public Dictionary<string, List<Item>> Days = new Dictionary<string, List<Item>>();
        }

        private static readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
        private static readonly object _loadLock = new object();
        private static volatile Data _data;
        private static DateTime _failedAt = DateTime.MinValue;
        public static int Done { get; private set; }
        public static int Total { get; private set; }
        public static bool IsBuilding => _lock.CurrentCount == 0;

        /// <summary>Зібраний календар; null — ще не готовий. Застарілий оновлює у фоні, а поки віддає наявний.</summary>
        public static IReadOnlyDictionary<string, List<Item>> Get() {
            if (_data == null) lock (_loadLock) _data ??= ReadFile<Data>(DataPath);
            var data = _data;
            bool stale = data == null || DateTime.UtcNow - data.At > TimeSpan.FromHours(26);
            // Після збою не повторюємо запити на кожне відкриття екрана.
            if (stale && !IsBuilding && DateTime.UtcNow - _failedAt > TimeSpan.FromMinutes(5)) _ = Task.Run(() => BuildAsync());
            return data?.Days;
        }

        public static async Task BuildAsync(CancellationToken ct = default) {
            if (!await _lock.WaitAsync(0, ct)) return;
            ScanContext.MarkBackground();
            Done = 0; Total = 0;
            try {
                using var client = ScanHttp.CreateClient(TimeSpan.FromSeconds(60));
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "KMM.Harvester/1.0");
                var from = DateTime.UtcNow.Date.AddDays(-1); // запас на часові пояси глядачів
                var to = from.AddDays(Days + 2);

                var days = new Dictionary<string, List<Item>>();
                void Add(string date, Item item) {
                    if (!days.TryGetValue(date, out var list)) days[date] = list = new List<Item>();
                    if (!list.Any(x => x.Type == item.Type && x.Id == item.Id && x.Season == item.Season && x.From == item.From)) list.Add(item);
                }

                await AddSeriesAsync(client, from, to, Add, ct);
                await AddMoviesAsync(client, from, to, Add, ct);

                var data = new Data { At = DateTime.UtcNow, Days = days };
                WriteFile(DataPath, data);
                _data = data;
                AppLogger.Log($"[Календар] ✅ Виходів на {Days} днів: серіали {days.Values.Sum(x => x.Count(i => i.Type == "tv"))}, фільми {days.Values.Sum(x => x.Count(i => i.Type == "movie"))}.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) {
                _failedAt = DateTime.UtcNow;
                AppLogger.Log($"[Календар] ❌ Не оновлено: {ex.Message}");
            }
            finally { _lock.Release(); }
        }

        // ---------- Серіали ----------

        private static async Task AddSeriesAsync(HttpClient client, DateTime from, DateTime to, Action<string, Item> add, CancellationToken ct) {
            string a = Iso(from), b = Iso(to);
            if (!(await GetAsync(client, "https://api.tvmaze.com/schedule/full", ct) is JArray schedule)) throw new HttpRequestException("TVmaze: немає розкладу");

            var shows = schedule.OfType<JObject>()
                .Where(e => string.CompareOrdinal((string)e["airdate"], a) >= 0 && string.CompareOrdinal((string)e["airdate"], b) <= 0 && IsAllowed(e["_embedded"]?["show"]))
                .GroupBy(e => (int)e["_embedded"]["show"]["id"]).ToList();

            // Серіали нашої бази, яких немає на TVmaze (здебільшого українські): дати останньої й наступної серії з TMDb.
            var own = HarvesterDB.Cache.Values.Where(x => x.Type == "TV" && x.TvMazeId <= 0 && x.Calendar != null
                && x.Calendar.Any(e => string.CompareOrdinal(e.Date, a) >= 0 && string.CompareOrdinal(e.Date, b) <= 0)).ToList();

            var titles = ReadFile<Dictionary<string, Title>>(TitlesPath) ?? new Dictionary<string, Title>();
            Total = shows.Count + own.Count;
            try {
                foreach (var show in shows) {
                    var info = show.First()["_embedded"]["show"];
                    var title = await TitleAsync(client, titles, "maze" + show.Key, async () => {
                        var found = await FindAsync(client, info["externals"], ct);
                        if (found != null && !IsReadable(found.Name)) found.Name = (string)info["name"]; // на TVmaze назви латиницею
                        return found;
                    });
                    Done++;
                    if (title == null) continue;
                    double weight = info["weight"]?.Value<double?>() ?? 0;
                    foreach (var day in show.Where(e => (e["season"]?.Value<int?>() ?? 0) > 0 && (e["number"]?.Value<int?>() ?? 0) > 0).GroupBy(e => ((string)e["airdate"], (int)e["season"]))) {
                        var numbers = day.Select(e => (int)e["number"]).ToList();
                        add(day.Key.Item1, TvItem(title, day.Key.Item2, numbers.Min(), numbers.Max(), numbers.Count == 1 ? EpisodeName((string)day.First()["name"]) : null, weight));
                    }
                }
                foreach (var item in own) {
                    var title = await TitleAsync(client, titles, "tmdb" + item.TmdbId, async () => ToTitle(await GetAsync(client, $"{Tmdb}tv/{item.TmdbId}?language=uk-UA&api_key={TvInfo.TmdbApiKey}", ct)));
                    Done++;
                    if (title == null) continue;
                    foreach (var e in item.Calendar.Where(e => string.CompareOrdinal(e.Date, a) >= 0 && string.CompareOrdinal(e.Date, b) <= 0))
                        add(e.Date, TvItem(title, e.S, e.E, e.E, null, 50));
                }
            }
            finally {
                // Знайдені назви зберігаємо навіть після збою, щоб наступна спроба не починала з нуля.
                foreach (var key in titles.Where(x => DateTime.UtcNow - x.Value.At > TimeSpan.FromDays(60)).Select(x => x.Key).ToList()) titles.Remove(key);
                WriteFile(TitlesPath, titles);
            }
        }

        private static bool IsAllowed(JToken show) {
            if (show == null || !ShowTypes.Contains((string)show["type"] ?? "") || (string)show["language"] == "Russian") return false;
            string Country(string key) => show[key] is JObject ch && ch["country"] is JObject c ? (string)c["code"] : null;
            return !BlockedCountries.Contains(Country("network") ?? "") && !BlockedCountries.Contains(Country("webChannel") ?? "");
        }

        private static Item TvItem(Title t, int season, int first, int last, string name, double weight) => new Item {
            Type = "tv", Id = t.Id, Title = t.Name, Original = t.Original, Poster = t.Poster, Year = t.Year, Vote = t.Vote,
            Season = season, From = first, To = last, Name = name, Weight = weight
        };

        /// <summary>Без перекладу TMDb дає назву мовою оригіналу, зокрема ієрогліфами.</summary>
        private static bool IsReadable(string name) => name != null && name.Any(c => (char.IsLetter(c) && c < 0x0530) || char.IsAsciiDigit(c)) && !name.Any(c => char.IsLetter(c) && c >= 0x0590 && c < 0x1E00 || c >= 0x3040);

        /// <summary>«TBA» та «Episode 5» нічого не додають до номера серії.</summary>
        private static string EpisodeName(string name) =>
            string.IsNullOrWhiteSpace(name) || name == "TBA" || System.Text.RegularExpressions.Regex.IsMatch(name, @"^Episode \d+$") ? null : name;

        /// <summary>Назва з кешу (знайдені — місяць, відсутні на TMDb — тиждень). null — картки немає.</summary>
        private static async Task<Title> TitleAsync(HttpClient client, Dictionary<string, Title> cache, string key, Func<Task<Title>> load) {
            if (!cache.TryGetValue(key, out var t) || DateTime.UtcNow - t.At > TimeSpan.FromDays(t.Id > 0 ? 30 : 7)) {
                t = await load() ?? new Title();
                t.At = DateTime.UtcNow;
                cache[key] = t;
            }
            return t.Id > 0 ? t : null;
        }

        private static async Task<Title> FindAsync(HttpClient client, JToken ids, CancellationToken ct) {
            foreach (var (key, source) in new[] { ("imdb", "imdb_id"), ("thetvdb", "tvdb_id") }) {
                string id = ids?[key]?.ToString();
                if (string.IsNullOrEmpty(id)) continue;
                var json = await GetAsync(client, $"{Tmdb}find/{Uri.EscapeDataString(id)}?external_source={source}&language=uk-UA&api_key={TvInfo.TmdbApiKey}", ct);
                if (json?["tv_results"] is JArray arr && arr.Count > 0) return ToTitle(arr[0]);
            }
            return null;
        }

        private static Title ToTitle(JToken j) {
            if (j == null || j["adult"]?.Value<bool?>() == true) return null;
            string date = (string)j["first_air_date"] ?? (string)j["release_date"];
            return new Title {
                Id = j["id"].Value<long>(), Name = (string)j["name"] ?? (string)j["title"], Original = (string)j["original_name"] ?? (string)j["original_title"],
                Poster = (string)j["poster_path"], Vote = Math.Round(j["vote_average"]?.Value<double?>() ?? 0, 1), Year = date?.Length >= 4 ? date.Substring(0, 4) : null
            };
        }

        // ---------- Фільми ----------

        private static async Task AddMoviesAsync(HttpClient client, DateTime from, DateTime to, Action<string, Item> add, CancellationToken ct) {
            string a = Iso(from), b = Iso(to);
            var seen = new HashSet<long>();

            async Task AddMovieAsync(JToken m, string date, bool world) {
                var t = ToTitle(m);
                if (t == null) return;
                if (!IsReadable(t.Name)) {
                    t.Name = (string)(await GetAsync(client, $"{Tmdb}movie/{t.Id}?language=en-US&api_key={TvInfo.TmdbApiKey}", ct))?["title"];
                    if (!IsReadable(t.Name)) return;
                }
                double popularity = m["popularity"]?.Value<double?>() ?? 0;
                add(date, new Item { Type = "movie", Id = t.Id, Title = t.Name, Original = t.Original, Poster = t.Poster, Year = t.Year, Vote = t.Vote, World = world, Weight = world ? Math.Min(100, popularity * 4) : 100 + popularity });
            }

            // Прокат в Україні (2, 3 — кінотеатри, 4 — онлайн). У списку стоїть загальна дата, українську беремо окремо.
            await foreach (var m in DiscoverAsync(client, $"region=UA&with_release_type=2%7C3%7C4&release_date.gte={a}&release_date.lte={b}", 5, ct)) {
                long id = m["id"].Value<long>();
                if (!seen.Add(id)) continue;
                var releases = await GetAsync(client, $"{Tmdb}movie/{id}/release_dates?api_key={TvInfo.TmdbApiKey}", ct);
                string date = releases?["results"]?.Where(r => (string)r["iso_3166_1"] == "UA").SelectMany(r => r["release_dates"])
                    .Where(r => r["type"]?.Value<int>() is 2 or 3 or 4).Select(r => ((string)r["release_date"])?.Split('T')[0])
                    .Where(d => string.CompareOrdinal(d, a) >= 0 && string.CompareOrdinal(d, b) <= 0).Min();
                if (date != null) await AddMovieAsync(m, date, false);
            }

            // Без української дати — світова прем'єра, але лише помітні фільми: таких записів на TMDb понад тисячу на місяць.
            await foreach (var m in DiscoverAsync(client, $"primary_release_date.gte={a}&primary_release_date.lte={b}", 5, ct)) {
                string date = (string)m["release_date"];
                if ((m["popularity"]?.Value<double?>() ?? 0) < 3 || string.IsNullOrEmpty((string)m["poster_path"]) || string.IsNullOrEmpty(date)) continue;
                if (seen.Add(m["id"].Value<long>())) await AddMovieAsync(m, date, true);
            }
        }

        private static async IAsyncEnumerable<JToken> DiscoverAsync(HttpClient client, string query, int maxPages, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) {
            for (int page = 1; page <= maxPages; page++) {
                var json = await GetAsync(client, $"{Tmdb}discover/movie?language=uk-UA&sort_by=popularity.desc&{query}&page={page}&api_key={TvInfo.TmdbApiKey}", ct);
                if (!(json?["results"] is JArray list)) yield break;
                foreach (var m in list) if ((string)m["original_language"] != "ru") yield return m;
                if (page >= (json["total_pages"]?.Value<int>() ?? 0)) yield break;
            }
        }

        // ---------- Спільне ----------

        private static string Iso(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        /// <summary>null — 404. Інші помилки — виняток. Дати лишаються рядками.</summary>
        private static async Task<JToken> GetAsync(HttpClient client, string url, CancellationToken ct) {
            using var res = await client.GetAsync(url, ct);
            if (res.StatusCode == HttpStatusCode.NotFound) return null;
            res.EnsureSuccessStatusCode();
            using var reader = new JsonTextReader(new StringReader(await res.Content.ReadAsStringAsync(ct))) { DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(reader);
        }

        private static T ReadFile<T>(string path) where T : class {
            try { return File.Exists(path) ? JsonConvert.DeserializeObject<T>(File.ReadAllText(path)) : null; }
            catch (Exception ex) when (ex is IOException or JsonException) { return null; }
        }

        private static void WriteFile(string path, object value) {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path + ".tmp", JsonConvert.SerializeObject(value, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
            File.Move(path + ".tmp", path, true);
        }
    }
}
