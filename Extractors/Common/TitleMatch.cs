using System.Text.RegularExpressions;

namespace KMM.Harvester.Extractors.Common
{
    /// <summary>Порівняння назв, однакове для всіх DLE-екстракторів.</summary>
    public static class TitleMatch
    {
        /// <summary>Чи схожа картка з пошуку на шуканий фільм (до відкриття сторінки).</summary>
        public static bool CardMatches(SearchCard card, string cleanTitle, string origTitle, string title)
        {
            string resTitle = Regex.Replace(card.Title, "<.*?>", string.Empty).ToLower().Trim();
            string resOrigTitle = Regex.Replace(card.OrigTitle, "<.*?>", string.Empty).ToLower().Trim();

            string t1 = (cleanTitle ?? "").ToLower().Trim();
            string t2 = (origTitle ?? "").ToLower().Trim();
            string t3 = (title ?? "").ToLower().Trim();

            if (!string.IsNullOrEmpty(t1) && (resTitle == t1 || resOrigTitle == t1)) return true;
            if (!string.IsNullOrEmpty(t2) && (resTitle == t2 || resOrigTitle == t2)) return true;
            if (!string.IsNullOrEmpty(t3) && (resTitle == t3 || resOrigTitle == t3)) return true;

            string r1 = Regex.Replace(resTitle, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");
            string r2 = Regex.Replace(resOrigTitle, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");
            string f1 = Regex.Replace(t1, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");
            string f2 = Regex.Replace(t2, @"[^\w\s_а-яієїґa-z0-9]", "").Replace(" ", "");

            return (!string.IsNullOrEmpty(f1) && (r1 == f1 || r2 == f1 || r1.Contains(f1) || r2.Contains(f1))) ||
                   (!string.IsNullOrEmpty(f2) && (r1 == f2 || r2 == f2 || r1.Contains(f2) || r2.Contains(f2)));
        }
    }

    /// <summary>Що знайшлося на сторінці фільму: назва, TMDB, IMDb, рік.</summary>
    public class PageCheck
    {
        public bool IsImdbSearch;
        public bool TitleMatch;
        public bool TmdbMatch;
        public bool ImdbMatch;
        public bool YearMatch;
        public bool HasYear;
        /// <summary>Оригінальна назва стоїть на сторінці окремим елементом (">Breaking Bad<").</summary>
        public bool OrigTitleExact;

        /// <param name="mainContent">Частина сторінки, де шукається назва.</param>
        /// <param name="fullHtml">Уся сторінка, де шукаються TMDB, IMDb і рік.</param>
        public static PageCheck Build(string mainContent, string fullHtml, string cleanTitle, string origTitle, string title, long tmdbId, string imdbId, int year, bool isImdbSearch)
        {
            string decodedHtml = System.Net.WebUtility.HtmlDecode(mainContent);
            string cleanHtml = Regex.Replace(decodedHtml, "<.*?>", " ").ToLower();
            cleanHtml = Regex.Replace(cleanHtml, @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

            string t1_m = Normalize(cleanTitle);
            string t2_m = Normalize(origTitle);
            string t3_m = Normalize(title);

            return new PageCheck {
                IsImdbSearch = isImdbSearch,
                TitleMatch = (!string.IsNullOrEmpty(t1_m) && cleanHtml.Contains(t1_m)) ||
                             (!string.IsNullOrEmpty(t2_m) && cleanHtml.Contains(t2_m)) ||
                             (!string.IsNullOrEmpty(t3_m) && cleanHtml.Contains(t3_m)),
                TmdbMatch = tmdbId > 0 && fullHtml.Contains(tmdbId.ToString()),
                ImdbMatch = !string.IsNullOrEmpty(imdbId) && fullHtml.Contains(imdbId),
                YearMatch = year > 0 && (fullHtml.Contains($">{year}<") || fullHtml.Contains($">{year - 1}<") || fullHtml.Contains($">{year + 1}<") || fullHtml.Contains($"year/{year}")),
                HasYear = year > 0,
                OrigTitleExact = !string.IsNullOrWhiteSpace(origTitle) && System.Net.WebUtility.HtmlDecode(fullHtml).Contains($">{origTitle.Trim()}<")
            };
        }

        private static string Normalize(string s) =>
            string.IsNullOrEmpty(s) ? "" : Regex.Replace(System.Net.WebUtility.HtmlDecode(s).ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

        // Готові правила, якими сайти вирішують, чи сторінка — саме той фільм.

        /// <summary>Будь-який збіг: TMDB, IMDb або назва.</summary>
        public bool AnyMatch => TmdbMatch || ImdbMatch || TitleMatch;

        /// <summary>IMDb або назва; при пошуку за IMDb обов'язково IMDb.</summary>
        public bool ImdbOrTitle => (!IsImdbSearch || ImdbMatch) && (ImdbMatch || TitleMatch);

        /// <summary>Назва і (якщо рік відомий) рік.</summary>
        public bool TitleAndYear => TitleMatch && (!HasYear || YearMatch);
    }
}
