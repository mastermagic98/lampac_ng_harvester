using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using KMM.Harvester.Extractors.Ashdi;
using KMM.Harvester.Extractors.Common;
using KMM.Harvester.Extractors.Hdvbua;
using KMM.Harvester.Extractors.Tortuga;

namespace KMM.Harvester.Core
{
    public static class HarvesterConfig {
        public static string path = "database/Harvester/config.json";
        public static object _dbLock = new object();
        public static Dictionary<string, Dictionary<string, bool>> Sites = new Dictionary<string, Dictionary<string, bool>>();

        public static void Load() {
            lock(_dbLock) {
                if (!Directory.Exists("database/Harvester")) Directory.CreateDirectory("database/Harvester");

                var defaultSites = new Dictionary<string, Dictionary<string, bool>> {
                    // Сайти цих балансерів беруться з файлів Extractors/{Балансер}/Sites/*.cs (DefaultDomains).
                    { "Hdvbua", SiteRegistry<HdvbuaSite>.DefaultDomains() },
                    { "Tortuga", SiteRegistry<TortugaSite>.DefaultDomains() },
                    { "ASHDI", SiteRegistry<AshdiSite>.DefaultDomains() },
                    { "UAflix", new Dictionary<string, bool> { {"uafix.net", true} } },
                    { "MoviesTape", new Dictionary<string, bool> { {"moviestape.lat", false} } },
                    { "DTube", new Dictionary<string, bool> { {"d.tube", false} } },
                    { "Teleportal", new Dictionary<string, bool> { {"teleportal.ua", false} } },
                    { "1plus1", new Dictionary<string, bool> { {"1plus1.video", false} } },
                    { "VidLink", new Dictionary<string, bool> { {"vidlink.pro", false} } },
                    { "Liveam", new Dictionary<string, bool> { {"liveam.tv", true} } },
                    // Розділ «Аніме»: українське аніме (плеєр Ashdi) і азійські дорами українською.
                    { "AnimeON", new Dictionary<string, bool> { {"animeon.club", true} } },
                    { "Mikai", new Dictionary<string, bool> { {"api.mikai.me", true} } },
                    { "BamBoo", new Dictionary<string, bool> { {"bambooua.com", true} } },
                    { "UFDub", new Dictionary<string, bool> { {"ufdub.com", true} } }
                };

                if (File.Exists(path)) {
                    try {
                        var loaded = JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, bool>>>(File.ReadAllText(path));
                        if (loaded != null) {
                            // Очищення сміття зі старих версій
                            loaded.Remove("vidsrcme");
                            loaded.Remove("primesrc");
                            loaded.Remove("Vsembed");
                            loaded.Remove("NetflixMirror");
                            loaded.Remove("Uafilm"); // старий ключ без екстрактора (лише NOT_FOUND)
                            loaded.Remove("Franko");  // плеєр за капчею Turnstile, з сервера не відтворюється
                            loaded.Remove("Kodik");   // заготовки без екстрактора
                            loaded.Remove("Anixart");
                            loaded.Remove("UAFilm"); // uafilm.me — сайт Hdvbua (Extractors/Hdvbua/Sites/Uafilm.cs), а не окремий балансер

                            if (loaded.ContainsKey("Tortuga") && loaded["Tortuga"].ContainsKey("tortuga.tw")) {
                                loaded["Tortuga"].Remove("tortuga.tw");
                                if (!loaded["Tortuga"].ContainsKey("uaserials.com")) loaded["Tortuga"]["uaserials.com"] = true;
                            }
                            // svitkino.online віддає тільки ASHDI: переносимо його з Tortuga в ASHDI (один раз, при першому завантаженні).
                            if (loaded.ContainsKey("Tortuga") && loaded["Tortuga"].Remove("svitkino.online")) {
                                if (!loaded.ContainsKey("ASHDI")) loaded["ASHDI"] = new Dictionary<string, bool>();
                                loaded["ASHDI"]["svitkino.online"] = true;
                            }
                            // ukrflix.com прибрано: Cloudflare managed challenge, з сервера не проходиться.
                            if (loaded.ContainsKey("ASHDI")) {
                                loaded["ASHDI"].Remove("https://ukrflix.com/");
                                loaded["ASHDI"].Remove("ukrflix.com");
                            }

                            if (loaded.ContainsKey("Teleportal") && loaded["Teleportal"].ContainsKey("https://teleportal.ua/")) {
                                loaded["Teleportal"].Remove("https://teleportal.ua/");
                            }
                            if (loaded.ContainsKey("1plus1") && loaded["1plus1"].ContainsKey("https://1plus1.video/")) {
                                loaded["1plus1"].Remove("https://1plus1.video/");
                            }
                            if (loaded.ContainsKey("VidLink") && loaded["VidLink"].ContainsKey("https://vidlink.pro/")) {
                                loaded["VidLink"].Remove("https://vidlink.pro/");
                            }

                            foreach (var balancer in defaultSites) {
                                if (!loaded.ContainsKey(balancer.Key)) loaded[balancer.Key] = balancer.Value;
                                else {
                                    foreach (var site in balancer.Value) {
                                        if (!loaded[balancer.Key].ContainsKey(site.Key)) loaded[balancer.Key][site.Key] = site.Value;
                                    }
                                }
                            }
                            CustomBalancers.EnsureInConfig(loaded);
                            Sites = loaded;
                        } else { Sites = defaultSites; Save(); }
                    } catch { Sites = defaultSites; Save(); }
                } else { Sites = defaultSites; Save(); }
            }
        }

        public static void Save() { lock(_dbLock) { File.WriteAllText(path, JsonConvert.SerializeObject(Sites, Formatting.Indented)); } }

        public static string[] GetAllSearchDomains() {
            Load(); var allDomains = new HashSet<string>();
            foreach(var balancer in Sites) { foreach(var site in balancer.Value) { if (site.Value) allDomains.Add(site.Key.StartsWith("http") ? site.Key : $"https://{site.Key}"); } }
            return allDomains.ToArray();
        }
    }
}
