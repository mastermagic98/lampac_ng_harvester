using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors
{
    public class DTubeExtractor : IExtractor
    {
        private readonly HttpClient _client;
        private const string TmdbApiKey = "4ef0d7355d9ffb5151e987764708ce96"; 
        private const string ApiUrl = "https://api.d.tube/search";

        public DTubeExtractor(HttpClient client) 
        { 
            _client = client; 
            if (!_client.DefaultRequestHeaders.Contains("User-Agent"))
                _client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0");
        }

        /* STREAMING_CHUNK:Отримання даних з API... */
        private async Task<JArray> SearchApiAsync(string query)
        {
            try
            {
                var payload = new { text = query, limit = 50 };
                string jsonPayload = JsonConvert.SerializeObject(payload);
                var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                using var request = new HttpRequestMessage(HttpMethod.Post, ApiUrl);
                request.Headers.Add("Origin", "https://d.tube");
                request.Headers.Add("Referer", "https://d.tube/");
                request.Headers.Add("Accept", "application/json");
                request.Content = content;

                var response = await _client.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    string jsonStr = await response.Content.ReadAsStringAsync();
                    var json = JObject.Parse(jsonStr);
                    return json["videos"] as JArray;
                }
                else
                {
                    AppLogger.Log($"[DTube] ❌ Помилка API: HTTP {(int)response.StatusCode}");
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[DTube] ❌ Помилка POST запиту: {ex.Message}");
            }
            return null;
        }

        /* STREAMING_CHUNK:Запуск процесу екстракції... */
        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            if (tmdbId <= 0 || string.IsNullOrEmpty(title)) return false;

            string searchTitle = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : Regex.Replace(title, @"[^\w\sа-яієїґА-ЯІЄЇҐ]", "").Trim();

            try 
            {
                if (!isTv) return await ExtractMovieAsync(year, tmdbId, searchTitle);
                else return await ExtractTvAsync(year, tmdbId, searchTitle);
            } 
            catch (Exception ex) 
            {
                AppLogger.Log($"[DTube Помилка] {ex.Message}");
                return false;
            }
        }

        /* STREAMING_CHUNK:Обробка фільмів... */
        private async Task<bool> ExtractMovieAsync(int year, long tmdbId, string searchTitle)
        {
            string searchQuery = $"{searchTitle} ({year}) {tmdbId}";
            AppLogger.Log($"[DTube] 🔍 Пошук фільму: {searchQuery}");
            
            var videos = await SearchApiAsync(searchQuery);

            if (videos != null && videos.Count > 0)
            {
                var targetVideo = videos.FirstOrDefault(v => v["title"]?.ToString().Contains(tmdbId.ToString()) == true) ?? videos[0];
                string videoId = targetVideo["id"]?.ToString();
                string thumbUrl = targetVideo["thumbnail_url"]?.ToString() ?? "";
                
                if (!string.IsNullOrEmpty(thumbUrl)) {
                    AppLogger.Log($"[DTube] 🖼️ Знайдено JPG: {thumbUrl}");
                }

                if (!string.IsNullOrEmpty(videoId))
                {
                    string m3u8Url = $"https://nas2.d.tube/videos/{videoId}/master.m3u8";
                    
                    HarvesterDB.AddStream(tmdbId, searchTitle, year, m3u8Url, "DTube", false);
                    AppLogger.Log($"[DTube] ✅ Сформовано потік: {m3u8Url}");
                    return true;
                }
            }
            else
            {
                AppLogger.Log($"[DTube] ⚠️ Відео не знайдено для: {searchQuery}");
            }
            return false;
        }

        /* STREAMING_CHUNK:Обробка серіалів... */
        private async Task<bool> ExtractTvAsync(int year, long tmdbId, string searchTitle)
        {
            AppLogger.Log($"[DTube] 🔍 Аналіз серіалу '{searchTitle}' (ID: {tmdbId})");
            
            JArray seasons = null;
            try {
                var tmdbRes = await _client.GetStringAsync($"https://api.themoviedb.org/3/tv/{tmdbId}?api_key={TmdbApiKey}&language=uk-UA");
                var tmdbJson = JObject.Parse(tmdbRes);
                seasons = tmdbJson["seasons"] as JArray;
            } catch (Exception ex) {
                AppLogger.Log($"[DTube] ❌ Помилка TMDB: {ex.Message}");
                return false;
            }
            
            if (seasons == null || seasons.Count == 0) return false;

            var resolvedEpisodes = new ConcurrentBag<(int season, int episode, string m3u8Url)>();
            var episodesToProcess = new List<(int season, int episode)>();

            string generalSearchQuery = $"{searchTitle} {tmdbId}";
            AppLogger.Log($"[DTube] 🔍 Загальний пошук серій: {generalSearchQuery}");
            
            var videos = await SearchApiAsync(generalSearchQuery);
            if (videos != null)
            {
                foreach (var video in videos)
                {
                    string title = video["title"]?.ToString() ?? "";
                    string videoId = video["id"]?.ToString();
                    string thumbUrl = video["thumbnail_url"]?.ToString() ?? "";
                    
                    if (!string.IsNullOrEmpty(videoId) && title.Contains(tmdbId.ToString()))
                    {
                        var seMatch = Regex.Match(title, @"s(\d{2})e(\d{2})", RegexOptions.IgnoreCase);
                        if (seMatch.Success)
                        {
                            int sNum = int.Parse(seMatch.Groups[1].Value);
                            int eNum = int.Parse(seMatch.Groups[2].Value);
                            
                            AppLogger.Log($"[DTube] 🖼️ Знайдено JPG (S{sNum:D2}E{eNum:D2}): {thumbUrl}");
                            
                            string m3u8Url = $"https://nas2.d.tube/videos/{videoId}/master.m3u8";
                            resolvedEpisodes.Add((sNum, eNum, m3u8Url));
                        }
                    }
                }
            }

            foreach(var s in seasons) 
            {
                int sNum = s["season_number"].Value<int>();
                if (sNum == 0) continue; 
                
                int epCount = s["episode_count"].Value<int>();
                for(int e = 1; e <= epCount; e++) 
                {
                    if (!resolvedEpisodes.Any(re => re.season == sNum && re.episode == e))
                    {
                        episodesToProcess.Add((sNum, e));
                    }
                }
            }

            if (episodesToProcess.Count > 0 && episodesToProcess.Count < 25) 
            {
                 AppLogger.Log($"[DTube] 🔄 Точковий пошук для {episodesToProcess.Count} відсутніх серій...");
                 var semaphore = new SemaphoreSlim(3);
                 
                 var tasks = episodesToProcess.Select(async ep => 
                 {
                     await semaphore.WaitAsync();
                     try 
                     {
                         string specificQuery = $"{searchTitle} s{ep.season:D2}e{ep.episode:D2} {tmdbId}";
                         var specVideos = await SearchApiAsync(specificQuery);
                         
                         if (specVideos != null)
                         {
                             var target = specVideos.FirstOrDefault(v => 
                             {
                                 string t = v["title"]?.ToString().ToLower() ?? "";
                                 return t.Contains(tmdbId.ToString()) && t.Contains($"s{ep.season:D2}e{ep.episode:D2}");
                             });
                             
                             if (target != null)
                             {
                                 string vId = target["id"]?.ToString();
                                 string thumbUrl = target["thumbnail_url"]?.ToString() ?? "";
                                 
                                 if (!string.IsNullOrEmpty(vId))
                                 {
                                     AppLogger.Log($"[DTube] 🖼️ Знайдено JPG (S{ep.season:D2}E{ep.episode:D2}): {thumbUrl}");
                                     string m3u8 = $"https://nas2.d.tube/videos/{vId}/master.m3u8";
                                     resolvedEpisodes.Add((ep.season, ep.episode, m3u8));
                                 }
                             }
                         }
                     }
                     catch { }
                     finally { semaphore.Release(); }
                 });

                 await Task.WhenAll(tasks);
            }

            if (resolvedEpisodes.IsEmpty) 
            {
                AppLogger.Log($"[DTube] ❌ Серій для '{searchTitle}' не знайдено.");
                return false;
            }

            var voices = new JArray();
            var voiceObj = new JObject { ["title"] = "За замовчуванням" };
            var foldersArr = new JArray();

            var groupedSeasons = resolvedEpisodes.GroupBy(x => x.season).OrderBy(g => g.Key);

            foreach (var seasonGroup in groupedSeasons) 
            {
                var epsArr = new JArray();
                var orderedEps = seasonGroup.OrderBy(x => x.episode).GroupBy(x => x.episode).Select(g => g.First()); 

                foreach(var ep in orderedEps) 
                {
                    epsArr.Add(new JObject {
                        ["title"] = $"Серія {ep.episode}",
                        ["file"] = ep.m3u8Url
                    });
                }

                foldersArr.Add(new JObject {
                    ["title"] = $"{seasonGroup.Key} сезон",
                    ["folder"] = epsArr
                });
            }

            voiceObj["folder"] = foldersArr;
            voices.Add(voiceObj);

            HarvesterDB.AddStream(tmdbId, searchTitle, year, voices.ToString(Newtonsoft.Json.Formatting.None), "DTube", true);
            AppLogger.Log($"[DTube] ✅ Серіал успішно збережено в базу ({resolvedEpisodes.Count} серій)!");
            return true;
        }
    }
}
