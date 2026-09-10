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
    public class TeleportalExtractor : IExtractor
    {
        private readonly HttpClient _client;

        public TeleportalExtractor(HttpClient client)
        {
            _client = client;
        }

        private int ExtractEpNumber(string title) {
            if (string.IsNullOrEmpty(title)) return 0;
            var markers = new[] { "випуск", "серия", "серія", "епізод" };
            foreach (var marker in markers) {
                int idx = title.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx > 0) {
                    var prefix = title.Substring(0, idx);
                    var matches = Regex.Matches(prefix, @"\d+");
                    if (matches.Count > 0) return int.Parse(matches[matches.Count - 1].Value);
                }
            }
            var allMatches = Regex.Matches(title, @"\d+");
            if (allMatches.Count > 0) return int.Parse(allMatches[allMatches.Count - 1].Value);
            return 0;
        }

        private JArray FindAllEpisodes(JToken root) {
            var eps = new JArray();
            var seenHashes = new HashSet<string>();

            void Search(JToken token) {
                if (token is JObject obj) {
                    string hash = obj["hash"]?.ToString() ?? obj["videoHash"]?.ToString();
                    string t = obj["title"]?.ToString() ?? obj["seriesTitle"]?.ToString();
                    
                    if (!string.IsNullOrEmpty(hash) && !string.IsNullOrEmpty(t)) {
                        if (obj["duration"] != null || obj["dateOfBroadcast"] != null || obj["videoSlug"] != null) {
                            if (!seenHashes.Contains(hash)) {
                                seenHashes.Add(hash);
                                eps.Add(obj);
                            }
                        }
                    }
                    foreach (var prop in obj.Properties()) Search(prop.Value);
                } else if (token is JArray arr) {
                    foreach (var item in arr) Search(item);
                }
            }
            Search(root);
            return eps;
        }

        public async Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            if (string.IsNullOrEmpty(query)) return false;

            var queries = new List<string>();
            if (!string.IsNullOrEmpty(title)) queries.Add(title);
            if (!string.IsNullOrEmpty(origTitle)) queries.Add(origTitle);
            queries.Add(query);

            var expandedQueries = new List<string>();
            foreach (var q in queries) {
                if (string.IsNullOrWhiteSpace(q)) continue;
                string qClean = q.Trim();
                expandedQueries.Add(qClean);
                
                if (qClean.Contains("Майстер", StringComparison.OrdinalIgnoreCase)) {
                    expandedQueries.Add(Regex.Replace(qClean, "Майстер", "Мастер", RegexOptions.IgnoreCase));
                }

                string camelSplit = Regex.Replace(qClean, "([a-zа-яієїґ])([A-ZА-ЯІЄЇҐ])", "$1 $2");
                if (camelSplit != qClean) expandedQueries.Add(camelSplit);

                var words = camelSplit.Split(new[] { ' ', '-' }, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0 && words[0].Length > 3) expandedQueries.Add(words[0]); 
            }

            string projectUrl = null;

            foreach (var q in expandedQueries.Distinct())
            {
                try
                {
                    string searchUrl = $"https://tp-back.starlight.digital/ua/live-search?q={Uri.EscapeDataString(q)}";
                    var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
                    req.Headers.Add("Referer", "https://teleportal.ua/");
                    req.Headers.Add("Accept", "application/json");

                    var response = await _client.SendAsync(req);
                    string searchJson = await response.Content.ReadAsStringAsync();
                    
                    if (string.IsNullOrEmpty(searchJson) || searchJson == "[]") continue;

                    var searchArr = JArray.Parse(searchJson);
                    foreach (var item in searchArr)
                    {
                        string itemTitle = item["title"]?.ToString() ?? "";
                        string cleanItemTitle = Regex.Replace(itemTitle.ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");
                        string cleanQ = Regex.Replace(q.ToLower(), @"[^\w\sа-яієїґa-z0-9]", "").Replace(" ", "");
                        
                        if (cleanItemTitle.Contains(cleanQ) || cleanQ.Contains(cleanItemTitle) || itemTitle.Contains(q, StringComparison.OrdinalIgnoreCase))
                        {
                            string t = item["typeSlug"]?.ToString();
                            string c = item["channelSlug"]?.ToString();
                            string p = item["projectSlug"]?.ToString();
                            
                            if (!string.IsNullOrEmpty(t) && !string.IsNullOrEmpty(c) && !string.IsNullOrEmpty(p))
                            {
                                projectUrl = $"https://tp-back.starlight.digital/ua/{t}/{c}/{p}";
                                break;
                            }
                        }
                    }
                    if (!string.IsNullOrEmpty(projectUrl)) break;
                }
                catch { }
            }

            if (string.IsNullOrEmpty(projectUrl)) return false;

            try 
            {
                var req = new HttpRequestMessage(HttpMethod.Get, projectUrl);
                req.Headers.Add("Referer", "https://teleportal.ua/");
                var res = await _client.SendAsync(req);
                string projectJson = await res.Content.ReadAsStringAsync();
                
                var root = JObject.Parse(projectJson);
                bool foundAny = false;

                if (!isTv)
                {
                    string hash = root["hash"]?.ToString();
                    if (string.IsNullOrEmpty(hash)) {
                        var eps = FindAllEpisodes(root);
                        if (eps.Count > 0) hash = eps[0]["hash"]?.ToString() ?? eps[0]["videoHash"]?.ToString();
                    }

                    if (!string.IsNullOrEmpty(hash)) {
                        HarvesterDB.AddStream(tmdbId, title, year, $"[TELEPORTAL_HASH]{hash}", "Teleportal", isTv);
                        return true;
                    }
                }
                else
                {
                    var seasonsList = root["seasons"] as JArray ?? root["data"]?["seasons"] as JArray;
                    if (seasonsList != null)
                    {
                        var seasonsArray = new JArray();

                        foreach (var seasonItem in seasonsList.Reverse())
                        {
                            string sTitle = seasonItem["title"]?.ToString() ?? "Сезон";
                            string sSlug = seasonItem["seasonSlug"]?.ToString();
                            JArray episodes = null;

                            // ВАЖЛИВО: Щоб контролер Лампи бачив це як сезон, додаємо слово "сезон"
                            if (!Regex.IsMatch(sTitle, @"сезон|season", RegexOptions.IgnoreCase)) {
                                sTitle = $"{sTitle} сезон";
                            }

                            if (!string.IsNullOrEmpty(sSlug))
                            {
                                try 
                                {
                                    string seasonUrl = $"{projectUrl}/{sSlug}";
                                    var reqS = new HttpRequestMessage(HttpMethod.Get, seasonUrl);
                                    reqS.Headers.Add("Referer", "https://teleportal.ua/");
                                    var resS = await _client.SendAsync(reqS);
                                    string seasonJson = await resS.Content.ReadAsStringAsync();
                                    
                                    var seasonRoot = JObject.Parse(seasonJson);
                                    episodes = FindAllEpisodes(seasonRoot);
                                } 
                                catch { }
                            }

                            if (episodes != null && episodes.Count > 0)
                            {
                                var epsArray = new JArray();

                                var sortedEps = episodes.OrderBy(e => {
                                    string epName = e["seriesTitle"]?.ToString() ?? e["title"]?.ToString() ?? "";
                                    return ExtractEpNumber(epName);
                                }).ToList();

                                int epCounter = 1;
                                foreach (var ep in sortedEps)
                                {
                                    string hash = ep["hash"]?.ToString() ?? ep["videoHash"]?.ToString();
                                    if (string.IsNullOrEmpty(hash)) continue;
                                    
                                    string epName = ep["title"]?.ToString() ?? ep["seriesTitle"]?.ToString() ?? $"Епізод {epCounter}";
                                    epsArray.Add(new JObject { ["title"] = epName, ["file"] = $"[TELEPORTAL_HASH]{hash}" });
                                    epCounter++;
                                }
                                
                                if (epsArray.Count > 0) {
                                    seasonsArray.Add(new JObject { 
                                        ["title"] = sTitle, 
                                        ["folder"] = new JArray { new JObject { ["title"] = "За замовчуванням", ["folder"] = epsArray } } 
                                    });
                                    foundAny = true;
                                }
                            }
                        }

                        if (foundAny) {
                            HarvesterDB.AddStream(tmdbId, title, year, seasonsArray.ToString(Newtonsoft.Json.Formatting.None), "Teleportal", isTv);
                            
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
                            AppLogger.Log($"[Teleportal] ✅ Серіал/Шоу ({seasonsArray.Count} сезонів) додано до бази.");
                            return true;
                        }
                    }
                }
                return false;
            }
            catch (Exception ex) { AppLogger.Log($"[Teleportal] Помилка: {ex.Message}"); return false; }
        }
    }
}
