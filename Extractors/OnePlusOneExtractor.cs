using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors
{
    public class OnePlusOneExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public OnePlusOneExtractor(HttpClient client)
        {
            _client = client;
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            if (string.IsNullOrEmpty(query)) return false;

            try
            {
                string baseUrl = string.IsNullOrWhiteSpace(domain) ? "https://1plus1.video" : domain.TrimEnd('/');
                string searchUrl = $"{baseUrl}/search/?query={Uri.EscapeDataString(query)}";
                AppLogger.Log($"[1plus1] Запит: {searchUrl}");

                string searchHtml = await _client.GetStringAsync(searchUrl);

                var posterMatches = Regex.Matches(searchHtml, @"<a[^>]+href=""([^""]+)""[^>]*class=""poster [^""]*""[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                string projectUrl = null;
                string cleanSearchQuery = Regex.Replace(query.ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

                foreach (Match m in posterMatches)
                {
                    string href = m.Groups[1].Value;
                    if (href.StartsWith("/")) href = baseUrl + href;

                    var titleMatch = Regex.Match(m.Groups[2].Value, @"<div class=""poster-title[^""]*"">\s*(.*?)\s*</div>", RegexOptions.IgnoreCase);
                    if (!titleMatch.Success) continue;

                    string foundTitle = titleMatch.Groups[1].Value.Trim();
                    string cleanFoundTitle = Regex.Replace(foundTitle.ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");

                    if (cleanFoundTitle.Contains(cleanSearchQuery) || cleanSearchQuery.Contains(cleanFoundTitle))
                    {
                        projectUrl = href;
                        AppLogger.Log($"[1plus1] ✅ Знайдено: {projectUrl}");
                        break;
                    }
                }

                if (string.IsNullOrEmpty(projectUrl)) return false;

                if (!isTv)
                {
                    string embedId = await GetEmbedIdAsync(projectUrl);
                    if (!string.IsNullOrEmpty(embedId))
                    {
                        // ВИПРАВЛЕНО: Використовуємо AddStream, який сам створює запис, якщо його немає!
                        HarvesterDB.AddStream(tmdbId, title, year, $"[1PLUS1_EMBED]{embedId}", "1plus1", isTv);
                        AppLogger.Log($"[1plus1] ✅ Фільм збережено з ID: {embedId}");
                        return true;
                    } 
                    else 
                    {
                        AppLogger.Log($"[1plus1] ❌ Не вдалося знайти ID плеєра на сторінці фільму.");
                    }
                    return false;
                }
                else
                {
                    AppLogger.Log($"[1plus1] Аналізуємо сезони...");
                    string seasonUrl = projectUrl + "/1-sezon";
                    string seriesHtml = "";
                    try { seriesHtml = await _client.GetStringAsync(seasonUrl); }
                    catch { seriesHtml = await _client.GetStringAsync(projectUrl); seasonUrl = projectUrl; }

                    var seasonBlock = Regex.Match(seriesHtml, @"<div class=""playlist-tab-top-seasons"">(.*?)</div>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
                    JArray seasonsArray = new JArray();

                    if (!seasonBlock.Success)
                    {
                        JArray epsArray = await ExtractEpisodesFromPageAsync(seasonUrl);
                        if (epsArray.Count > 0) {
                            seasonsArray.Add(new JObject { ["title"] = "1 сезон", ["folder"] = new JArray { new JObject { ["title"] = "За замовчуванням", ["folder"] = epsArray } } });
                        }
                    }
                    else
                    {
                        var seasonMatches = Regex.Matches(seasonBlock.Groups[1].Value, @"<a[^>]*data-id=""\d+""[^>]*href=""([^""]+)""[^>]*>(.*?)</a>", RegexOptions.IgnoreCase);
                        int seasonCounter = 1;
                        
                        var matchesList = seasonMatches.Cast<Match>().Reverse().ToList();
                        
                        foreach (Match sm in matchesList)
                        {
                            string sUrl = sm.Groups[1].Value;
                            if (sUrl.StartsWith("/")) sUrl = baseUrl + sUrl;
                            
                            string sNameRaw = sm.Groups[2].Value.Trim();
                            string sNumStr = Regex.Match(sNameRaw, @"\d+").Value;
                            int sNum = int.TryParse(sNumStr, out int sn) ? sn : seasonCounter;
                            seasonCounter = Math.Max(seasonCounter, sNum) + 1;

                            JArray epsArray = await ExtractEpisodesFromPageAsync(sUrl);
                            if (epsArray.Count > 0) {
                                seasonsArray.Add(new JObject { ["title"] = $"{sNum} сезон", ["folder"] = new JArray { new JObject { ["title"] = "За замовчуванням", ["folder"] = epsArray } } });
                            }
                        }
                    }

                    if (seasonsArray.Count > 0) {
                        HarvesterDB.AddStream(tmdbId, title, year, seasonsArray.ToString(Newtonsoft.Json.Formatting.None), "1plus1", isTv);
                        
                        var entry = HarvesterDB.GetEntry(tmdbId, isTv);
                        if (entry != null) {
                            entry.ParsedMaxSeason = Math.Max(entry.ParsedMaxSeason, seasonsArray.Count);
                            int maxEp = 0;
                            foreach (JObject s in seasonsArray) {
                                var defaultFolder = s["folder"] as JArray;
                                if (defaultFolder != null && defaultFolder.Count > 0) {
                                    var eps = defaultFolder[0]["folder"] as JArray;
                                    if (eps != null && eps.Count > maxEp) maxEp = eps.Count;
                                }
                            }
                            entry.ParsedMaxEpisode = Math.Max(entry.ParsedMaxEpisode, maxEp);
                            HarvesterDB.SaveToFile();
                        }
                        AppLogger.Log($"[1plus1] ✅ Серіал додано до бази.");
                        return true;
                    }
                    return false;
                }
            }
            catch (Exception ex) { AppLogger.Log($"[1plus1] Помилка: {ex.Message}"); throw; }
        }

        private async Task<string> GetEmbedIdAsync(string pageUrl)
        {
            try {
                string html = await _client.GetStringAsync(pageUrl);
                
                var b64Match = Regex.Match(html, @"new OVVA\(""[^""]*"",""([^""]+)""\)");
                if (b64Match.Success) {
                    try {
                        string jsonStr = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64Match.Groups[1].Value));
                        var json = JObject.Parse(jsonStr);
                        if (json["id"] != null) return json["id"].ToString();
                    } catch { }
                }

                var frameMatch = Regex.Match(html, @"/video/embed/([a-zA-Z0-9_-]+)");
                if (frameMatch.Success) return frameMatch.Groups[1].Value;

                var matches = Regex.Matches(html, @"data-id=""([a-zA-Z0-9_-]{8})""[^>]*data-duration=""(\d+)""");
                foreach (Match m in matches) {
                    if (int.TryParse(m.Groups[2].Value, out int dur) && dur > 600) {
                        return m.Groups[1].Value;
                    }
                }
                
                var anyMatch = Regex.Match(html, @"data-id=""([a-zA-Z0-9_-]{8})""[^>]*data-duration=");
                if (anyMatch.Success) return anyMatch.Groups[1].Value;

            } catch { } 
            return null;
        }

        private async Task<JArray> ExtractEpisodesFromPageAsync(string sUrl)
        {
            var epList = new List<(int num, string embedId)>();
            HashSet<string> seenIds = new HashSet<string>();

            try {
                string html = await _client.GetStringAsync(sUrl);
                var aMatches = Regex.Matches(html, @"<a[^>]*data-id=""([^""]+)""[^>]*title=""([^""]+)""[^>]*>", RegexOptions.IgnoreCase);
                
                foreach (Match m in aMatches) {
                    string dataId = m.Groups[1].Value;
                    string titleAttr = m.Groups[2].Value;

                    var numMatch = Regex.Match(titleAttr, @"(\d+)\s*(серія|випуск)", RegexOptions.IgnoreCase);
                    if (numMatch.Success) {
                        int epNum = int.Parse(numMatch.Groups[1].Value);
                        if (!seenIds.Contains(dataId)) { seenIds.Add(dataId); epList.Add((epNum, dataId)); }
                    } else {
                        var hrefMatch = Regex.Match(m.Value, @"href=""([^""]+)""", RegexOptions.IgnoreCase);
                        if (hrefMatch.Success) {
                            var hrefNumMatch = Regex.Match(hrefMatch.Groups[1].Value, @"(\d+)-(seriya|vipusk|vypusk)", RegexOptions.IgnoreCase);
                            if (hrefNumMatch.Success) {
                                int epNum = int.Parse(hrefNumMatch.Groups[1].Value);
                                if (!seenIds.Contains(dataId)) { seenIds.Add(dataId); epList.Add((epNum, dataId)); }
                            }
                        }
                    }
                }
            } catch { }

            JArray epsArray = new JArray();
            foreach (var ep in epList.OrderBy(e => e.num)) {
                epsArray.Add(new JObject { ["title"] = $"{ep.num} серія", ["file"] = $"[1PLUS1_EMBED]{ep.embedId}" });
            }
            AppLogger.Log($"[1plus1] Знайдено серій: {epsArray.Count}");
            return epsArray;
        }
    }
}
