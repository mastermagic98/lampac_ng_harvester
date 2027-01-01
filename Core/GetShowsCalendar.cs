using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Календар серій з getshows.io. Публічного API з датами там немає, тому читаємо відкриту сторінку /calendar
    /// (robots.txt її дозволяє): одна сторінка на місяць, id серіалів — це id TMDb.
    /// Дати — вихід оригіналу за країною виробництва; дат дубляжу там немає.
    /// </summary>
    public static class GetShowsCalendar
    {
        public const string Site = "https://getshows.io";

        /// <summary>Рядок календаря. Кілька серій за день сайт показує числом, тоді First може бути невідомим (0).</summary>
        public class Row
        {
            public long TmdbId;
            public string Date;
            public int Season, First, Count;
            public string Mark;
        }

        private static readonly Regex DayRx = new Regex("<section\\s+class=\"cal-lday", RegexOptions.Compiled);
        private static readonly Regex ItemRx = new Regex("<li\\s+class=\"cal-(?:row|card)", RegexOptions.Compiled);
        private static readonly Regex DateRx = new Regex("id=\"cal-day-(\\d{4}-\\d\\d-\\d\\d)\"", RegexOptions.Compiled);
        private static readonly Regex IdRx = new Regex("/series/(\\d+)[\"/]", RegexOptions.Compiled);
        private static readonly Regex SubRx = new Regex(@"Сезон\s+(\d+)\s*·\s*(?:серія\s+(\d+)|(\d+)\s+сері)", RegexOptions.Compiled);
        private static readonly Regex MarkRx = new Regex("cal-(?:row|card)__mark\">\\s*([^<]*)<", RegexOptions.Compiled);
        // Сітка місяця: посилання на день, далі його постери «Назва, S1 E1–14, новий серіал». Звідси номери, коли серій кілька.
        private static readonly Regex RangeRx = new Regex("day=(\\d{4}-\\d\\d-\\d\\d)#day\"|/series/(\\d+)\"[^>]*?title=\"[^\"]*, S(\\d+) E(\\d+)–(\\d+)", RegexOptions.Compiled);

        /// <summary>Місяці від from до to відносно поточного. Помилка будь-якої сторінки — виняток, щоб не зберегти неповний календар.</summary>
        public static async Task<List<Row>> FetchAsync(HttpClient client, int from, int to, CancellationToken ct) {
            var rows = new List<Row>();
            for (int month = from; month <= to; month++) {
                using var res = await client.GetAsync($"{Site}/calendar{(month == 0 ? "" : $"?month={month}")}", ct);
                res.EnsureSuccessStatusCode();
                string page = await res.Content.ReadAsStringAsync(ct);
                if (!DayRx.IsMatch(page)) throw new HttpRequestException($"getshows.io: на сторінці календаря (місяць {month}) немає днів, можливо, сайт змінив розмітку");
                rows.AddRange(Parse(page));
            }
            if (rows.Count == 0) throw new HttpRequestException("getshows.io: у календарі не знайдено жодної серії, можливо, сайт змінив розмітку");
            return rows;
        }

        public static List<Row> Parse(string page) {
            var rows = new List<Row>();
            var ranges = new Dictionary<(string, long, int, int), int>(); // (день, серіал, сезон, кількість) → перша серія
            string cell = null;
            foreach (Match m in RangeRx.Matches(page)) {
                if (m.Groups[1].Success) { cell = m.Groups[1].Value; continue; }
                int a = int.Parse(m.Groups[4].Value), b = int.Parse(m.Groups[5].Value);
                ranges[(cell, long.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), b - a + 1)] = a;
            }

            foreach (var day in DayRx.Split(page).Skip(1)) {
                var date = DateRx.Match(day);
                if (!date.Success) continue;
                foreach (var li in ItemRx.Split(day).Skip(1)) {
                    var id = IdRx.Match(li); var sub = SubRx.Match(li);
                    if (!id.Success || !sub.Success) continue; // фільм
                    var row = new Row { TmdbId = long.Parse(id.Groups[1].Value), Date = date.Groups[1].Value, Season = int.Parse(sub.Groups[1].Value), Count = 1 };
                    if (sub.Groups[2].Success) row.First = int.Parse(sub.Groups[2].Value);
                    else {
                        row.Count = int.Parse(sub.Groups[3].Value);
                        if (ranges.TryGetValue((row.Date, row.TmdbId, row.Season, row.Count), out int first)) row.First = first;
                    }
                    var mark = MarkRx.Match(li);
                    if (mark.Success) row.Mark = WebUtility.HtmlDecode(mark.Groups[1].Value).Trim();
                    rows.Add(row);
                }
            }
            return rows;
        }

        /// <summary>
        /// Рядки одного серіалу → окремі серії. Невідомі номери виводимо із сусідніх дат, прем'єри або даних TMDb;
        /// якщо не виходить, такий рядок пропускаємо, щоб не показати вигаданих номерів.
        /// </summary>
        public static List<CalendarEpisode> ToEpisodes(IEnumerable<Row> source, MediaItem item) {
            var rows = source.OrderBy(x => x.Date, StringComparer.Ordinal).ThenBy(x => x.First).ToList();
            var list = new List<CalendarEpisode>();
            for (int i = 0; i < rows.Count; i++) {
                var r = rows[i];
                int first = r.First;
                if (first == 0) {
                    int before = list.Where(x => x.S == r.Season).Select(x => x.E).DefaultIfEmpty(0).Max();
                    var next = rows.Skip(i + 1).FirstOrDefault(x => x.Season == r.Season && x.First > 0);
                    bool opens = r.Mark != null && (r.Mark.StartsWith("Прем", StringComparison.OrdinalIgnoreCase) || r.Mark.StartsWith("Новий", StringComparison.OrdinalIgnoreCase));
                    if (before > 0) first = before + 1;
                    else if (opens || (item.SeasonEpisodes != null && item.SeasonEpisodes.TryGetValue(r.Season, out int total) && total == r.Count)) first = 1;
                    else if (item.LastAiredSeason == r.Season && item.LastAiredDate?.ToString("yyyy-MM-dd") == r.Date) first = item.LastAiredEpisode - r.Count + 1;
                    else if (next != null && rows.IndexOf(next) == i + 1) first = next.First - r.Count;
                    if (first <= 0) continue;
                }
                // «Фінал» стосується останньої серії дня, решта позначок — першої.
                int marked = r.Mark != null && r.Mark.StartsWith("Фінал", StringComparison.OrdinalIgnoreCase) ? r.Count - 1 : 0;
                for (int n = 0; n < r.Count; n++) list.Add(new CalendarEpisode { S = r.Season, E = first + n, Date = r.Date, Mark = n == marked ? r.Mark : null });
            }
            return list;
        }
    }
}
