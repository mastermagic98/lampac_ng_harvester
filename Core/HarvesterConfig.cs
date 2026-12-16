using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;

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
                    { "Hdvbua", new Dictionary<string, bool> { {"uaserials.fm", true}, {"uaserials.my", true}, {"eneyida.tv", true}, {"ua.movie", true}, {"uakino.com.ua", true} } },
                    { "Tortuga", new Dictionary<string, bool> { {"kinovezha.tv", true}, {"uaserials.com", true}, {"svitkino.online", true} } },
                    // uaserials.fm додано першим перед ukrflix.com для швидшого пошуку
                    // klonua/uakino.eu/lavakino.net/uakino-hd: підтверджено пошук за IMDb ID (аудит 16.12.2026); решта нових вимкнені, бо шукають лише за назвою
                    { "ASHDI", new Dictionary<string, bool> { {"uaserials.fm", true}, {"ukrflix.com", true}, {"kinotron.tv", true}, {"svitkino.online", false}, {"klonua.com", true}, {"uakino.eu", true}, {"lavakino.net", true}, {"uakino-hd.com", true}, {"uaserials.vip", false}, {"uaserials.fun", false}, {"ekino.club", false} } },
                    { "UAflix", new Dictionary<string, bool> { {"uafix.net", true} } },
                    { "Uafilm", new Dictionary<string, bool> { {"uafilm.me", true} } },
                    { "Franko", new Dictionary<string, bool> { {"franko.uacdn.online", true} } },
                    { "CisSedici", new Dictionary<string, bool> { {"cis-sedici.factorios.live", false} } },
                    { "MoviesTape", new Dictionary<string, bool> { {"moviestape.lat", false} } },
                    { "DTube", new Dictionary<string, bool> { {"d.tube", false} } },
                    { "Teleportal", new Dictionary<string, bool> { {"teleportal.ua", false} } },
                    { "1plus1", new Dictionary<string, bool> { {"1plus1.video", false} } },
                    { "VidLink", new Dictionary<string, bool> { {"vidlink.pro", false} } },
                    { "Liveam", new Dictionary<string, bool> { {"liveam.tv", true} } },
                    { "Kodik", new Dictionary<string, bool> { {"kodik.info", false} } },
                    { "Anixart", new Dictionary<string, bool> { {"anixart.tv", false} } }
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

                            if (loaded.ContainsKey("Tortuga") && loaded["Tortuga"].ContainsKey("tortuga.tw")) {
                                loaded["Tortuga"].Remove("tortuga.tw");
                                if (!loaded["Tortuga"].ContainsKey("uaserials.com")) loaded["Tortuga"]["uaserials.com"] = true;
                            }
                            if (loaded.ContainsKey("ASHDI") && loaded["ASHDI"].ContainsKey("https://ukrflix.com/")) {
                                loaded["ASHDI"].Remove("https://ukrflix.com/");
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
