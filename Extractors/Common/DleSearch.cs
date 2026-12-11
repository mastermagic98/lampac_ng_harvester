using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace KMM.Harvester.Extractors.Common
{
    /// <summary>Стандартний пошук DataLife Engine (index.php?do=search), яким користується більшість сайтів.</summary>
    public static class DleSearch
    {
        /// <summary>Адреса пошуку GET-запитом (для браузера або пошуку за IMDb).</summary>
        public static string GetUrl(string baseDomain, string searchStr, bool withResultFrom = true) =>
            withResultFrom
                ? $"{baseDomain}/index.php?do=search&subaction=search&search_start=0&full_search=0&result_from=1&story={Uri.EscapeDataString(searchStr)}"
                : $"{baseDomain}/index.php?do=search&subaction=search&search_start=0&full_search=0&story={Uri.EscapeDataString(searchStr)}";

        /// <summary>Пошук POST-формою. Повертає HTML або "Cloudflare", якщо сайт відповів помилкою.</summary>
        public static async Task<string> PostAsync(HttpClient client, string baseDomain, string searchStr, CancellationToken ct)
        {
            var formParams = new List<KeyValuePair<string, string>> {
                new KeyValuePair<string, string>("do", "search"),
                new KeyValuePair<string, string>("subaction", "search"),
                new KeyValuePair<string, string>("story", searchStr),
                new KeyValuePair<string, string>("search_start", "0"),
                new KeyValuePair<string, string>("full_search", "0"),
                new KeyValuePair<string, string>("result_from", "1")
            };
            var res = await client.PostAsync($"{baseDomain}/index.php?do=search", new FormUrlEncodedContent(formParams), ct);
            return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync() : "Cloudflare";
        }

        /// <summary>GET-запит. Повертає HTML або "Cloudflare", якщо сайт відповів помилкою.</summary>
        public static async Task<string> GetAsync(HttpClient client, string url, CancellationToken ct)
        {
            var res = await client.GetAsync(url, ct);
            return res.IsSuccessStatusCode ? await res.Content.ReadAsStringAsync() : "Cloudflare";
        }
    }
}
