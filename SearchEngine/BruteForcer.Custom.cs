using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Custom;

namespace KMM.Harvester.SearchEngine
{
    // Свої балансери з адмінки (Core/CustomBalancers.cs): той самий порядок, що й у вбудованих балансерів світу —
    // спершу IMDb, потім варіанти назви; сайт за сайтом, з дзеркалами, паузами й тимчасовим блокуванням.
    public static partial class BruteForcer
    {
        private static async Task<bool> SearchCustomAsync(HttpClient client, string category, Dictionary<string, Dictionary<string, bool>> activeSites,
            string title, string origTitle, int year, long tmdbId, bool isTv, string imdbId, string cleanTitle, List<string> titleQueries, string targetBalancer)
        {
            bool anyFound = false;
            foreach (var b in CustomBalancers.All.Where(x => x.Category == category)) {
                string providerName = b.Name;
                if (!string.IsNullOrEmpty(targetBalancer) && !providerName.Equals(targetBalancer, StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsSiteActive(providerName, activeSites)) continue;
                if (activeSites.TryGetValue(providerName, out var cfg) && cfg.TryGetValue("enable_balancer", out bool en) && !en) continue;

                var entry = HarvesterDB.GetEntry(tmdbId, isTv);
                if (entry != null && entry.Balancers.ContainsKey(providerName)) {
                    if (entry.Balancers[providerName] != "NOT_FOUND" || (DateTime.Now - entry.UpdatedAt).TotalDays < 7) {
                        if (entry.Balancers[providerName] != "NOT_FOUND") anyFound = true;
                        continue;
                    }
                }

                var extractor = new CustomExtractor(client, b);
                bool providerFound = false;
                bool attempted = false;

                foreach (var siteKey in GetActiveSiteKeys(activeSites, providerName)) {
                    if (providerFound) break;
                    string domain = await HarvesterDomains.ResolveAsync(siteKey, IsDomainDead, force: !string.IsNullOrEmpty(targetBalancer));
                    if (string.IsNullOrEmpty(domain)) continue;
                    if (!string.IsNullOrEmpty(targetBalancer)) _deadSites.TryRemove(domain, out _);
                    else if (IsDomainDead(domain)) continue;
                    if (IsCoolingDown(domain)) continue;
                    attempted = true;

                    var queries = new List<string>();
                    if (b.SearchByImdb && !string.IsNullOrWhiteSpace(imdbId) && imdbId.StartsWith("tt")) queries.Add(imdbId);
                    if (b.SearchByTitle) queries.AddRange(titleQueries);

                    try {
                        foreach (var q in queries) {
                            if (await extractor.ExtractAsync(domain, q, year, tmdbId, title, origTitle, isTv, imdbId, cleanTitle)) { providerFound = true; break; }
                        }
                    } catch (Exception ex) {
                        AppLogger.Log($"[BruteForcer] ❌ {providerName} Помилка: {ex.Message}");
                        MarkDomainDead(domain);
                    }
                }

                if (!providerFound && !attempted) {
                    // Усі сайти балансера зараз на паузі/недоступні — перевіримо пізніше.
                } else if (!providerFound) {
                    HarvesterDB.MarkNotFound(tmdbId, title, year, providerName, isTv);
                } else {
                    anyFound = true;
                    AppLogger.Log($"[BruteForcer] ✅ [{providerName}] Успішно отримано контент");
                }
            }
            return anyFound;
        }
    }
}
