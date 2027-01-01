using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Які серії вже є українською у збережених плейлистах балансерів.
    /// Озвучки «Оригінал» і «Субтитри» не рахуються: нас цікавить саме дубляж.
    /// </summary>
    public static class UaEpisodes
    {
        private static readonly Regex NotDub = new Regex(@"оригінал|original|субтитр|subtitle|\beng(lish)?\b|англійськ", RegexOptions.IgnoreCase);
        private static readonly Regex SeasonRx = new Regex(@"(\d+)\s*[-–]?\s*(?:й|ий)?\s*(?:сезон|season)|(?:сезон|season)\s*№?\s*(\d+)", RegexOptions.IgnoreCase);
        private static readonly Regex EpisodeRx = new Regex(@"(\d+)\s*[-–]?\s*(?:а|я)?\s*(?:серія|серия|епізод|випуск|episode)|(?:серія|серия|епізод|випуск|episode)\s*№?\s*(\d+)|^\s*(\d+)\s*$", RegexOptions.IgnoreCase);

        // UAflix складає список серій за даними TMDb, не перевіряючи сторінки: там «є» навіть серії, які ще не вийшли.
        private const string Guessed = "[UAFLIX_URL]";

        /// <summary>Чи є хоча б один плейлист із серіями (з посилання на плеєр серій не видно).</summary>
        public static bool HasPlaylist(MediaItem item) => Playlists(item).Any();

        /// <summary>Пари (сезон, серія), наявні українською хоча б в одному балансері.</summary>
        public static HashSet<(int s, int e)> Collect(MediaItem item) {
            var res = new HashSet<(int, int)>();
            foreach (var json in Playlists(item)) Collect(json, res);
            return res;
        }

        private static IEnumerable<string> Playlists(MediaItem item) =>
            item.Balancers.Values.Where(v => !string.IsNullOrEmpty(v) && (v.StartsWith("[{") || v.StartsWith("{\"")) && !v.Contains(Guessed));

        public static void Collect(string json, HashSet<(int s, int e)> res) {
            try { Walk(JToken.Parse(json), 1, 0, res); }
            catch (Newtonsoft.Json.JsonException) { }
        }

        private static void Walk(JToken node, int season, int episode, HashSet<(int, int)> res) {
            if (node is JObject single) { WalkItem(single, season, episode, 0, res); return; }
            if (!(node is JArray arr)) return;
            int index = 0;
            foreach (var obj in arr.OfType<JObject>()) WalkItem(obj, season, episode, ++index, res);
        }

        private static void WalkItem(JObject obj, int season, int episode, int index, HashSet<(int, int)> res) {
            string title = Regex.Replace(obj["title"]?.ToString() ?? obj["comment"]?.ToString() ?? "", "<[^>]+>", " ");
            if (NotDub.IsMatch(title)) return;

            string rest = title;
            var ms = SeasonRx.Match(title);
            if (ms.Success) { season = Number(ms); rest = title.Remove(ms.Index, ms.Length); }
            var me = EpisodeRx.Match(rest);
            if (me.Success) episode = Number(me);

            string file = obj["file"]?.ToString() ?? obj["url"]?.ToString() ?? obj["link"]?.ToString();
            if (string.IsNullOrEmpty(file)) {
                var folder = obj["folder"] ?? obj["playlist"] ?? obj["seasons"] ?? obj["episodes"];
                if (folder != null) Walk(folder, season, episode, res);
                return;
            }
            if (file.StartsWith("[{")) {
                try { Walk(JToken.Parse(file), season, episode, res); } catch (Newtonsoft.Json.JsonException) { }
                return;
            }
            // Кілька озвучок в одному файлі: «{Озвучка 1}url;{Озвучка 2}url».
            var voices = Regex.Matches(file, @"\{([^}]+)\}");
            if (voices.Count > 0 && voices.All(v => NotDub.IsMatch(v.Groups[1].Value))) return;

            res.Add((season, episode > 0 ? episode : System.Math.Max(1, index)));
        }

        private static int Number(Match m) {
            for (int i = 1; i < m.Groups.Count; i++)
                if (m.Groups[i].Success && int.TryParse(m.Groups[i].Value, out int n)) return n;
            return 0;
        }
    }
}
