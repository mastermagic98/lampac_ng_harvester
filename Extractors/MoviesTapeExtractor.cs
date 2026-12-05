using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors
{
    public class MoviesTapeExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public MoviesTapeExtractor(HttpClient client)
        {
            _client = client;
        }

        private async Task<string> FetchHtmlAsync(string url, string referer = "https://moviestape.lat/")
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                request.Headers.Add("Referer", referer);
                request.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");

                var response = await _client.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadAsStringAsync();
                }
                else
                {
                    AppLogger.Log($"[MoviesTape] ❌ Помилка HTTP {(int)response.StatusCode} для URL: {url}");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[MoviesTape] ❌ Помилка з'єднання: {ex.Message}");
            }
            return "";
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            // Пріоритет пошуку: IMDb ID -> Оригінальна назва -> Українська назва
            string searchStr = !string.IsNullOrEmpty(imdbId) ? imdbId : (!string.IsNullOrEmpty(origTitle) ? origTitle : title);
            
            if (string.IsNullOrEmpty(searchStr)) return false;

            AppLogger.Log($"[MoviesTape] 🔍 Пошук: {searchStr}");

            try
            {
                // 1. Шукаємо фільм/серіал на сайті
                string searchUrl = $"{domain.TrimEnd('/')}/index.php?do=search&subaction=search&search_start=0&full_search=0&result_from=1&story={Uri.EscapeDataString(searchStr)}";
                string searchHtml = await FetchHtmlAsync(searchUrl, domain.TrimEnd('/') + "/");

                if (string.IsNullOrEmpty(searchHtml)) return false;

                // 2. Шукаємо посилання на сторінку релізу (зазвичай лежить у div class="search_top")
                var releaseLinkMatch = Regex.Match(searchHtml, @"<div class=""search_top"">\s*<h3>\s*<a href=""(https?://moviestape\.lat/[^""]+)""", RegexOptions.IgnoreCase);

                if (!releaseLinkMatch.Success)
                {
                    AppLogger.Log($"[MoviesTape] ⚠️ Реліз не знайдено на сторінці пошуку.");
                    return false;
                }

                string releaseUrl = releaseLinkMatch.Groups[1].Value;
                AppLogger.Log($"[MoviesTape] 🔗 Перехід на сторінку релізу: {releaseUrl}");

                string releaseHtml = await FetchHtmlAsync(releaseUrl);
                if (string.IsNullOrEmpty(releaseHtml)) return false;

                // 3. Шукаємо iframe плеєра (creavio.online або sniplyo.online тощо)
                var iframeMatch = Regex.Match(releaseHtml, @"<iframe[^>]+id=""pl""[^>]+src=""(https?://[^""]+/stream\.php\?[^""]+)""", RegexOptions.IgnoreCase);

                if (!iframeMatch.Success)
                {
                    AppLogger.Log($"[MoviesTape] ⚠️ Iframe плеєра не знайдено на сторінці.");
                    return false;
                }

                string iframeUrl = iframeMatch.Groups[1].Value;
                AppLogger.Log($"[MoviesTape] 🔗 Завантаження iframe: {iframeUrl}");

                // 4. Завантажуємо вміст iframe
                string iframeHtml = await FetchHtmlAsync(iframeUrl, releaseUrl);
                if (string.IsNullOrEmpty(iframeHtml)) return false;

                if (!isTv)
                {
                    return ProcessMovie(iframeHtml, tmdbId, title, year);
                }
                else
                {
                    return await ProcessTvAsync(iframeHtml, iframeUrl, tmdbId, title, year);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[MoviesTape] ❌ Критична помилка парсингу: {ex.Message}");
                return false;
            }
        }

        private bool ProcessMovie(string iframeHtml, long tmdbId, string title, int year)
        {
            // У плеєрі зазвичай: file:"https://sniplyo.online/video/.../films/Enola.Holmes.mp4"
            var fileMatch = Regex.Match(iframeHtml, @"file\s*:\s*[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase);

            if (fileMatch.Success)
            {
                string videoUrl = fileMatch.Groups[1].Value;
                HarvesterDB.AddStream(tmdbId, title, year, videoUrl, "MoviesTape", false);
                AppLogger.Log($"[MoviesTape] ✅ Знайдено фільм: {videoUrl}");
                return true;
            }

            AppLogger.Log($"[MoviesTape] ⚠️ Пряме посилання на відео не знайдено в скрипті плеєра.");
            return false;
        }

        private async Task<bool> ProcessTvAsync(string iframeHtml, string iframeUrl, long tmdbId, string title, int year)
        {
            // У плеєрі для серіалів: pl:"https://creavio.online/pl_new.php?pl=From"
            var plMatch = Regex.Match(iframeHtml, @"pl\s*:\s*[""'](https?://[^""']+/pl_new\.php\?[^""']+)[""']", RegexOptions.IgnoreCase);

            if (!plMatch.Success)
            {
                AppLogger.Log($"[MoviesTape] ⚠️ Посилання на плейлист (pl) не знайдено в плеєрі.");
                return false;
            }

            string playlistUrl = plMatch.Groups[1].Value;
            AppLogger.Log($"[MoviesTape] 🔗 Завантаження плейлиста серіалу: {playlistUrl}");

            string playlistJsonStr = await FetchHtmlAsync(playlistUrl, iframeUrl);
            if (string.IsNullOrEmpty(playlistJsonStr)) return false;

            try
            {
                JArray rawPlaylist = JArray.Parse(playlistJsonStr);

                if (rawPlaylist.Count == 0)
                {
                     AppLogger.Log($"[MoviesTape] ⚠️ Плейлист порожній.");
                     return false;
                }

                // Перепаковуємо під наш формат бази (одна озвучка "За замовчуванням", всередині - масив сезонів)
                var voices = new JArray();
                var voiceObj = new JObject 
                { 
                    ["title"] = "За замовчуванням",
                    ["folder"] = rawPlaylist 
                };
                voices.Add(voiceObj);

                HarvesterDB.AddStream(tmdbId, title, year, voices.ToString(Newtonsoft.Json.Formatting.None), "MoviesTape", true);
                
                int totalEps = 0;
                foreach(var season in rawPlaylist) {
                    if (season["folder"] is JArray eps) totalEps += eps.Count;
                }

                AppLogger.Log($"[MoviesTape] ✅ Серіал успішно збережено ({rawPlaylist.Count} сезонів, ~{totalEps} серій).");
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[MoviesTape] ❌ Помилка розбору JSON плейлиста: {ex.Message}");
                return false;
            }
        }
    }
}
