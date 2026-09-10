using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors
{
    public class LiveamExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public LiveamExtractor(HttpClient client)
        {
            _client = client;
        }

        private async Task<string> FetchHtmlAsync(string url, string stepName, bool isAjax = false) 
        {
            try {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36");
                if (isAjax) {
                    request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                }
                
                var response = await _client.SendAsync(request);
                
                if (!response.IsSuccessStatusCode) {
                    AppLogger.Log($"[Liveam] ❌ Помилка {response.StatusCode} на етапі '{stepName}' (URL: {url})");
                    return "";
                }
                return await response.Content.ReadAsStringAsync();
            } catch (Exception ex) {
                AppLogger.Log($"[Liveam] ❌ Exception '{stepName}': {ex.Message}");
                return "";
            }
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            if (string.IsNullOrWhiteSpace(query)) return false;

            try {
                string queryParam = Uri.EscapeDataString(query).Replace("%20", "+");
                string searchUrl = $"{domain.TrimEnd('/')}/uk/search.html?search={queryParam}";
                AppLogger.Log($"[Liveam] 🔍 Пошук: {query}");
                
                string searchHtml = await FetchHtmlAsync(searchUrl, "Пошук");
                if (string.IsNullOrEmpty(searchHtml)) return false;

                // Витягуємо dataid (cid), посилання, назву та рік прямо з карток пошуку
                var cardsMatches = Regex.Matches(searchHtml, @"<article[^>]*dataid=""(\d+)""[^>]*>.*?<a href=""([^""]+)""[^>]*class=""card-link""[^>]*>([^<]+)</a>.*?bottom-show-descr[^>]*>\s*(\d{4})", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                
                var matchedSeasons = new List<(string Cid, string Path, int Year, string Title, int SeasonNum)>();

                foreach (Match m in cardsMatches) {
                    string resCid = m.Groups[1].Value;
                    string resUrl = m.Groups[2].Value;
                    string resTitle = m.Groups[3].Value.Trim();
                    string resYearStr = m.Groups[4].Value.Trim();
                    int.TryParse(resYearStr, out int resYear);

                    // Відкидаємо " – 2 сезон", щоб порівняти чисту назву
                    string baseTitle = Regex.Replace(resTitle, @"\s*[-–]\s*\d+\s*сезон.*", "", RegexOptions.IgnoreCase).Trim();
                    
                    if (baseTitle.Equals(query, StringComparison.OrdinalIgnoreCase)) {
                        int sNum = 1;
                        var sMatch = Regex.Match(resTitle, @"(\d+)\s*сезон", RegexOptions.IgnoreCase);
                        if (sMatch.Success) sNum = int.Parse(sMatch.Groups[1].Value);

                        matchedSeasons.Add((resCid, resUrl, resYear, resTitle, sNum));
                    }
                }

                if (matchedSeasons.Count == 0) {
                    AppLogger.Log($"[Liveam] ❌ Збіг не знайдено для '{query}'.");
                    return false;
                }

                if (!isTv) {
                    // ФІЛЬМИ
                    var firstMatch = matchedSeasons.First();
                    string pageUrl = firstMatch.Path.StartsWith("http") ? firstMatch.Path : domain.TrimEnd('/') + (!firstMatch.Path.StartsWith("/") ? "/" : "") + firstMatch.Path;
                    string pageHtml = await FetchHtmlAsync(pageUrl, "Сторінка фільму");
                    
                    if (Regex.IsMatch(pageHtml, @"megogo\.net|sweet\.tv|netflix\.com|tv\.kyivstar\.ua", RegexOptions.IgnoreCase)) {
                        AppLogger.Log($"[Liveam] ❌ Реліз доступний лише на платних платформах.");
                        return false;
                    }

                    var ytMatch = Regex.Match(pageHtml, @"<iframe[^>]+src=""https://www\.youtube\.com/embed/([^""?&]+)");
                    if (ytMatch.Success) {
                        HarvesterDB.AddStream(tmdbId, title, year, $"[YOUTUBE]https://www.youtube.com/watch?v={ytMatch.Groups[1].Value}", "Liveam", false);
                        AppLogger.Log($"[Liveam] ✅ Фільм знайдено на YouTube!");
                        return true;
                    }
                } else {
                    // СЕРІАЛИ (Кожен сезон = окрема сторінка)
                    var foldersArr = new JArray();

                    foreach (var season in matchedSeasons.OrderBy(x => x.SeasonNum)) {
                        string pageUrl = season.Path.StartsWith("http") ? season.Path : domain.TrimEnd('/') + (!season.Path.StartsWith("/") ? "/" : "") + season.Path;
                        
                        // ВАЖЛИВО: currentid ставимо ПЕРШИМ, щоб уникнути перетворення "&currentid" на "&curren" (¤)
                        string epListUrl = $"{domain.TrimEnd('/')}/fancy_eplist?currentid={season.Cid}&cid={season.Cid}&num=1&lang=uk";
                        string epListHtml = await FetchHtmlAsync(epListUrl, $"Список серій S{season.SeasonNum}", true);
                        
                        if (string.IsNullOrEmpty(epListHtml)) {
                            // Fallback: якщо API не відповідає, можливо це сторінка лише з одним відео (без списку)
                            string fallbackHtml = await FetchHtmlAsync(pageUrl, $"Fallback S{season.SeasonNum}");
                            var ytMatch = Regex.Match(fallbackHtml, @"<iframe[^>]+src=""https://www\.youtube\.com/embed/([^""?&]+)");
                            if (ytMatch.Success && !Regex.IsMatch(fallbackHtml, @"megogo\.net|sweet\.tv|netflix\.com|tv\.kyivstar\.ua", RegexOptions.IgnoreCase)) {
                                var eArr = new JArray { new JObject { ["title"] = "Серія 1", ["file"] = $"[YOUTUBE]https://www.youtube.com/watch?v={ytMatch.Groups[1].Value}" } };
                                foldersArr.Add(new JObject { ["title"] = $"{season.SeasonNum} сезон", ["folder"] = eArr });
                            }
                            continue;
                        }

                        // Шукаємо всі серії у списку
                        var epsMatches = Regex.Matches(epListHtml, @"number=""(\d+)""[^>]*navtitle=""([^""]+)""");
                        var epsArr = new JArray();

                        var semaphore = new SemaphoreSlim(3); // Обмеження потоків, щоб не заблокували
                        var tasks = new List<Task>();
                        var concurrentEps = new ConcurrentBag<(int num, string title, string ytId)>();

                        foreach (Match em in epsMatches) {
                            int eNum = int.Parse(em.Groups[1].Value);
                            string eTitle = em.Groups[2].Value.Replace("  ", " ").Trim();

                            // Запит на сторінку конкретної серії
                            string epUrl = $"{pageUrl}{(pageUrl.Contains("?") ? "&" : "?")}num={eNum}";
                            
                            tasks.Add(Task.Run(async () => {
                                await semaphore.WaitAsync();
                                try {
                                    var html = await FetchHtmlAsync(epUrl, $"S{season.SeasonNum}E{eNum}");
                                    // Перевірка на платні платформи
                                    if (!Regex.IsMatch(html, @"megogo\.net|sweet\.tv|netflix\.com|tv\.kyivstar\.ua", RegexOptions.IgnoreCase)) {
                                        var ytMatch = Regex.Match(html, @"youtube\.com/embed/([^""?&]+)");
                                        if (ytMatch.Success) {
                                            concurrentEps.Add((eNum, eTitle, ytMatch.Groups[1].Value));
                                        }
                                    }
                                } finally {
                                    semaphore.Release();
                                }
                            }));
                        }

                        await Task.WhenAll(tasks);

                        foreach (var ep in concurrentEps.OrderBy(x => x.num)) {
                            epsArr.Add(new JObject {
                                ["title"] = ep.title,
                                ["file"] = $"[YOUTUBE]https://www.youtube.com/watch?v={ep.ytId}"
                            });
                        }

                        if (epsArr.Count > 0) {
                            foldersArr.Add(new JObject { ["title"] = $"{season.SeasonNum} сезон", ["folder"] = epsArr });
                        }
                    }

                    if (foldersArr.Count > 0) {
                        var voices = new JArray();
                        voices.Add(new JObject { ["title"] = "За замовчуванням", ["folder"] = foldersArr });
                        HarvesterDB.AddStream(tmdbId, title, year, voices.ToString(Newtonsoft.Json.Formatting.None), "Liveam", true);
                        AppLogger.Log($"[Liveam] ✅ Серіал успішно знайдено та збережено!");
                        return true;
                    } else {
                        AppLogger.Log($"[Liveam] ❌ Серіал знайдено, але жодного YouTube відео не витягнуто.");
                    }
                }
            } catch (Exception ex) {
                AppLogger.Log($"[Liveam Помилка] {ex.Message}");
            }
            return false;
        }
    }
}
