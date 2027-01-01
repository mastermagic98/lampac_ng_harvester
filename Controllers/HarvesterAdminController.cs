using System;
using System.IO;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Ashdi;
using KMM.Harvester.Extractors.Common;
using KMM.Harvester.Extractors.Hdvbua;
using KMM.Harvester.Extractors.Tortuga;
using Microsoft.AspNetCore.Http;

namespace KMM.Harvester.Controllers
{
    public class TestTitle {
        public string Title { get; set; }
        public string Orig { get; set; }
        public int Year { get; set; }
        public long Tmdb { get; set; }
        public bool IsTv { get; set; }
        public string Imdb { get; set; }
        public string Category { get; set; } = "world";

        [JsonProperty("targetSite")]
        public string TargetSite { get; set; } = "";
    }

    public static class TestTitlesManager {
        public static List<TestTitle> Titles = new List<TestTitle>();
        private static readonly string FilePath = Path.Combine("mods", "KMM.Harvester", "test_titles.json");
        public static SemaphoreSlim TestLock = new SemaphoreSlim(1, 1);

        public static void Load() {
            try {
                if (System.IO.File.Exists(FilePath)) {
                    Titles = JsonConvert.DeserializeObject<List<TestTitle>>(System.IO.File.ReadAllText(FilePath));
                }
            } catch { }

            if (Titles == null || Titles.Count == 0) {
                Titles = new List<TestTitle> {
                    new TestTitle { Title = "Венздей", Orig = "Wednesday", Year = 2022, Tmdb = 119051, IsTv = true, Imdb = "tt13443470", Category = "world", TargetSite = "uaserials.fm" },
                    new TestTitle { Title = "Гра в кальмара", Orig = "Squid Game", Year = 2021, Tmdb = 93405, IsTv = true, Imdb = "tt10919420", Category = "world", TargetSite = "uaserials.my" },
                    new TestTitle { Title = "Декстер: Воскресіння", Orig = "Dexter: Resurrection", Year = 2025, Tmdb = 259909, IsTv = true, Imdb = "tt33043892", Category = "world", TargetSite = "eneyida.tv" }
                };
                Save();
            }
        }

        public static void Save() {
            try {
                System.IO.File.WriteAllText(FilePath, JsonConvert.SerializeObject(Titles, Formatting.Indented));
            } catch { }
        }

        public static string GetBalancerCategory(string balancer) {
            string custom = CustomBalancers.GetCategory(balancer);
            if (custom != null) return custom;
            var ua = new[] { "Teleportal", "1plus1", "VidLink", "Liveam", "DTube" };
            if (ua.Contains(balancer)) return "ua";
            if (KMM.Harvester.SearchEngine.BruteForcer.AnimeBalancers.Contains(balancer)) return "anime";
            return "world";
        }

        public static async Task<bool> IsBalancerWorkingAsync(string balancer, string url) {
            if (balancer == "UAkinoTV") return true;

            AppLogger.Log($"[Test] ⏳ Старт перевірки для: {balancer} ({url})");
            await TestLock.WaitAsync();
            try {
                Load();
                bool found = false;

                // Лише один сайт увімкнено — але тільки для цього тесту (AsyncLocal), а не в глобальному конфігу,
                // щоб пошуки користувачів і фонові задачі під час тесту працювали як звичайно.
                var testSites = HarvesterConfig.Sites.ToDictionary(k => k.Key, v => v.Value.ToDictionary(k2 => k2.Key, v2 => false));
                if (testSites.ContainsKey(balancer) && testSites[balancer].ContainsKey(url)) {
                    testSites[balancer][url] = true;
                    testSites[balancer]["enable_balancer"] = true;
                }
                KMM.Harvester.SearchEngine.BruteForcer.SitesOverride.Value = testSites;

                string cat = GetBalancerCategory(balancer);
                string cleanUrl = url.Replace("https://", "").Replace("http://", "").TrimEnd('/');

                var targetTests = Titles.Where(t => t.Category == cat && !string.IsNullOrEmpty(t.TargetSite) && t.TargetSite.Equals(cleanUrl, StringComparison.OrdinalIgnoreCase)).ToList();

                if (targetTests.Count == 0) {
                    targetTests = Titles.Where(t => t.Category == cat && string.IsNullOrEmpty(t.TargetSite)).ToList();
                }

                if (targetTests.Count == 0) {
                    AppLogger.Log($"[Test] 🚫 Немає тестів для сайту {cleanUrl} ({balancer}). Тестування скасовано.");
                    return false;
                }

                foreach (var test in targetTests) {
                    long testTmdb = test.Tmdb > 0 ? test.Tmdb : (Math.Abs(test.Title?.GetHashCode() ?? 1) + 10000000);
                    string testKey = (test.IsTv ? "tv_" : "movie_") + testTmdb;
                    HarvesterDB.Delete(testKey);

                    AppLogger.Log($"[Test] ⚡ Запуск BruteForcer для: {test.Title} (ID: {testTmdb})");
                    await KMM.Harvester.SearchEngine.BruteForcer.SearchAsync(test.Title, test.Orig, test.Year, testTmdb, test.IsTv, test.Imdb, test.Category, balancer);

                    var entry = HarvesterDB.GetEntry(testTmdb, test.IsTv);
                    if (entry != null && entry.Balancers.ContainsKey(balancer) && entry.Balancers[balancer] != "NOT_FOUND") {
                        found = true;
                        HarvesterDB.Delete(testKey);
                        AppLogger.Log($"[Test] ✅ Балансер {balancer} ПРАЦЮЄ!");
                        break;
                    }
                    HarvesterDB.Delete(testKey);
                }

                if (!found) AppLogger.Log($"[Test] ❌ Балансер {balancer} НЕ повернув результатів під час тесту.");
                return found;
            } catch (Exception ex) {
                AppLogger.Log($"[Test] ❌ Помилка виконання тесту {url}: {ex.Message}");
                return false;
            } finally {
                KMM.Harvester.SearchEngine.BruteForcer.SitesOverride.Value = null;
                TestLock.Release();
            }
        }
    }

    [Route("harvester")]
    public partial class HarvesterAdminController : Controller
    {
        private static ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _bfCache = new ConcurrentDictionary<string, ConcurrentDictionary<string, byte>>();

        [HttpGet("api/balancers")]
        public IActionResult GetBalancerChips()
        {
            var balancers = new List<object>
            {
                new { Name = "Tortuga", Icon = "https://tortuga.tw/favicon.ico" },
                new { Name = "ASHDI", Icon = "https://ilovekino.online/favicon.ico" },
                new { Name = "HDVBUA", Icon = "https://hdvbua.pro/favicon.png" },
                new { Name = "UAflix", Icon = "https://uafix.net/favicon.ico" },
                new { Name = "Teleportal", Icon = "https://teleportal.ua/favicon.ico" },
                new { Name = "1plus1", Icon = "https://1plus1.video/static/img/favicon_48x48.ico" },
                new { Name = "VidLink", Icon = "https://icons.duckduckgo.com/ip3/vidlink.pro.ico" },
                new { Name = "Liveam", Icon = "https://liveam.tv/redicon.ico" },
                new { Name = "MoviesTape", Icon = "https://moviestape.lat/favicon.ico" },
                new { Name = "DTube", Icon = "https://d.tube/favicon.svg" }
            };
            return Json(balancers);
        }

        // Ставить на початок сайти з файлів сайтів (у їхньому порядку), зберігаючи увімкнено/вимкнено з конфігу,
        // а сайти, додані в конфіг вручну, лишає після них (не губимо їх в адмінці).
        private static void SyncSiteList(Dictionary<string, Dictionary<string, bool>> sites, string balancer, Dictionary<string, bool> defaults) {
            sites.TryGetValue(balancer, out var current);
            var list = new Dictionary<string, bool>();
            foreach (var d in defaults) list[d.Key] = current != null && current.TryGetValue(d.Key, out bool on) ? on : d.Value;
            if (current != null)
                foreach (var c in current)
                    if (!list.ContainsKey(c.Key)) list[c.Key] = c.Value;
            sites[balancer] = list;
        }

        private void EnsureDefaultBalancers(Dictionary<string, Dictionary<string, bool>> sites) {
            if (sites.ContainsKey("Uaserials")) sites.Remove("Uaserials");
            if (sites.ContainsKey("Vidsrcme")) sites.Remove("Vidsrcme");
            if (sites.ContainsKey("Vsembed")) sites.Remove("Vsembed");
            if (sites.ContainsKey("NetflixMirror")) sites.Remove("NetflixMirror");
            if (sites.ContainsKey("Uafilm")) sites.Remove("Uafilm"); // Автоматичне видалення Uafilm з конфігів
            // uafilm.me — сайт із плеєрами franko і hdvbua, а не окремий балансер: тепер він у списку сайтів Hdvbua.
            if (sites.ContainsKey("UAFilm")) sites.Remove("UAFilm");
            if (sites.ContainsKey("CisSedici")) sites.Remove("CisSedici"); // Заготовку CisSedici видалено

            var uakinoSites = new Dictionary<string, bool>();
            if (sites.ContainsKey("UAkinoTV")) {
                uakinoSites = sites["UAkinoTV"];
            } else {
                sites.Add("UAkinoTV", uakinoSites);
            }
            if (!uakinoSites.ContainsKey("enable_balancer")) uakinoSites["enable_balancer"] = false;
            if (!uakinoSites.ContainsKey("hide_others")) uakinoSites["hide_others"] = false;
            uakinoSites.Remove("allow_CisSedici");
            uakinoSites.Remove("allow_UAFilm");
            foreach (var b in new[] { "Tortuga", "ASHDI", "Hdvbua", "UAflix", "MoviesTape", "Teleportal", "1plus1", "VidLink", "Liveam", "DTube", "AnimeON", "Mikai", "BamBoo", "UFDub" }) {
                if (!uakinoSites.ContainsKey("allow_" + b)) uakinoSites["allow_" + b] = true;
            }

            // Списки сайтів беруться з файлів Extractors/{Балансер}/Sites/*.cs: новий файл сайту з'являється тут сам.
            SyncSiteList(sites, "Tortuga", SiteRegistry<TortugaSite>.DefaultDomains());
            // svitkino.online віддає тільки ASHDI: прибираємо його з Tortuga і в уже збережених налаштуваннях.
            if (sites.TryGetValue("Tortuga", out var tortugaSites)) tortugaSites.Remove("svitkino.online");
            SyncSiteList(sites, "ASHDI", SiteRegistry<AshdiSite>.DefaultDomains());
            SyncSiteList(sites, "Hdvbua", SiteRegistry<HdvbuaSite>.DefaultDomains());

            sites.Remove("Franko"); // плеєр за капчею Cloudflare Turnstile, з сервера не відтворюється
            uakinoSites.Remove("allow_Franko");
            if (!sites.ContainsKey("MoviesTape")) sites.Add("MoviesTape", new Dictionary<string, bool> { { "moviestape.lat", false } });
            if (!sites.ContainsKey("DTube")) sites.Add("DTube", new Dictionary<string, bool> { { "d.tube", false } });

            var teleportalSites = new Dictionary<string, bool>();
            if (sites.ContainsKey("Teleportal")) {
                bool tpActive = sites["Teleportal"].ContainsKey("teleportal.ua") ? sites["Teleportal"]["teleportal.ua"] : false;
                teleportalSites.Add("teleportal.ua", tpActive);
            } else {
                teleportalSites.Add("teleportal.ua", false);
            }
            sites["Teleportal"] = teleportalSites;

            var oneplusoneSites = new Dictionary<string, bool>();
            if (sites.ContainsKey("1plus1")) {
                bool opoActive = sites["1plus1"].ContainsKey("1plus1.video") ? sites["1plus1"]["1plus1.video"] : false;
                oneplusoneSites.Add("1plus1.video", opoActive);
            } else {
                oneplusoneSites.Add("1plus1.video", false);
            }
            sites["1plus1"] = oneplusoneSites;

            var vidlinkSites = new Dictionary<string, bool>();
            if (sites.ContainsKey("VidLink")) {
                bool vlActive = sites["VidLink"].ContainsKey("vidlink.pro") ? sites["VidLink"]["vidlink.pro"] : false;
                vidlinkSites.Add("vidlink.pro", vlActive);
            } else {
                vidlinkSites.Add("vidlink.pro", false);
            }
            sites["VidLink"] = vidlinkSites;

            var liveamSites = new Dictionary<string, bool>();
            if (sites.ContainsKey("Liveam")) {
                bool laActive = sites["Liveam"].ContainsKey("liveam.tv") ? sites["Liveam"]["liveam.tv"] : false;
                liveamSites.Add("liveam.tv", laActive);
            } else {
                liveamSites.Add("liveam.tv", false);
            }
            sites["Liveam"] = liveamSites;

            if (sites.ContainsKey("MoviesAPI")) sites.Remove("MoviesAPI");
            sites.Remove("Kodik");   // заготовки без екстрактора видалено
            sites.Remove("Anixart");

            CustomBalancers.EnsureInConfig(sites);

            foreach (var key in sites.Keys.ToList()) {
                if (!sites[key].ContainsKey("enable_balancer")) {
                    sites[key]["enable_balancer"] = true;
                }
            }

            HarvesterConfig.Save();
        }

        private string GetSystemPassword() {
            try {
                var types = AppDomain.CurrentDomain.GetAssemblies().SelectMany(a => { try { return a.GetTypes(); } catch { return new Type[0]; } });
                var coreInitType = types.FirstOrDefault(t => t.Name == "CoreInit");
                if (coreInitType != null) {
                    var field = coreInitType.GetField("rootPasswd", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.IgnoreCase);
                    if (field != null) return field.GetValue(null)?.ToString();
                }
                var appInitType = types.FirstOrDefault(t => t.Name == "AppInit");
                if (appInitType != null) {
                    var confField = appInitType.GetField("conf", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.IgnoreCase);
                    if (confField != null) {
                        var confObj = confField.GetValue(null);
                        if (confObj != null) {
                            var accsField = confObj.GetType().GetField("accs");
                            if (accsField != null) {
                                var accsObj = accsField.GetValue(confObj);
                                if (accsObj != null) {
                                    var passField = accsObj.GetType().GetField("passwd");
                                    if (passField != null) return passField.GetValue(accsObj)?.ToString();
                                }
                            }
                            var passwdField = confObj.GetType().GetField("passwd") ?? confObj.GetType().GetField("apipass");
                            if (passwdField != null) return passwdField.GetValue(confObj)?.ToString();
                        }
                    }
                }
            } catch { }
            return null;
        }

        private bool IsAuthorized() {
            try {
                string rootPass = GetSystemPassword();
                if (string.IsNullOrEmpty(rootPass)) return true;
                string ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                if (HttpContext.Request.Cookies.TryGetValue("accspasswd", out string passwd)) {
                    if (passwd == rootPass) { _bfCache.TryRemove(ip, out _); return true; }
                    var attempts = _bfCache.GetOrAdd(ip, _ => new ConcurrentDictionary<string, byte>());
                    attempts.TryAdd(passwd, 0);
                    if (attempts.Count > 10) { HttpContext.Response.StatusCode = 404; return false; }
                }
            } catch { return false; }
            return false;
        }

        private string RenderAuthSpa() {
            return """
            <!DOCTYPE html>
            <html lang="uk" data-theme="dark">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
              <meta name="theme-color" content="#0c0e12" id="metaTheme">
              <title>Harvester Admin</title>
              <link rel="icon" type="image/svg+xml" href="/icon_harvester/harvester.svg">
              <link rel="stylesheet" href="https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.5.1/css/all.min.css">
              <link href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700&display=swap" rel="stylesheet">
              <script>(function(){try{var t=localStorage.getItem('lampac-theme');var dark=t==='light'?false:t==='dark'?true:window.matchMedia('(prefers-color-scheme: dark)').matches;document.documentElement.setAttribute('data-theme',dark?'dark':'light');}catch(e){}})();</script>
              <style>
                *,*::before,*::after{box-sizing:border-box;margin:0;padding:0;}
                :root{--font-body:'Inter',system-ui,sans-serif;--text-xs:0.6875rem;--text-sm:0.8125rem;--text-base:0.875rem;--text-lg:1rem;--sp-1:0.25rem;--sp-2:0.5rem;--sp-3:0.75rem;--sp-4:1rem;--sp-5:1.25rem;--sp-6:1.5rem;--r-md:8px;--r-xl:16px;--dur:180ms;}
                [data-theme="dark"]{--bg:#0c0e12;--surface:#13161d;--surface-2:#1a1e28;--surface-3:#222733;--border:#2a3040;--text:#e2e6ef;--text-muted:#7c849a;--text-faint:#4d5568;--accent:#3ec9d1;--accent-soft:#2ea8b0;--accent-dim:rgba(62,201,209,0.12);--shadow-lg:0 12px 40px rgba(0,0,0,0.45);}
                [data-theme="light"]{--bg:#f4f5f8;--surface:#ffffff;--surface-2:#f0f1f5;--surface-3:#e8eaf0;--border:#d4d8e3;--text:#1a1e28;--text-muted:#6b7280;--text-faint:#9ca3af;--accent:#0d9499;--accent-soft:#0b7d82;--accent-dim:rgba(13,148,153,0.1);--shadow-lg:0 12px 32px rgba(0,0,0,0.12);}
                body{height:100%;font-family:var(--font-body);font-size:var(--text-base);color:var(--text);background:var(--bg);line-height:1.5;}
                .auth-app{display:flex;flex-direction:column;min-height:100dvh;}
                .topbar{display:flex;align-items:center;gap:var(--sp-4);padding:var(--sp-3) var(--sp-6);min-height:52px;background:var(--surface);border-bottom:1px solid var(--border);}
                .topbar-logo{font-weight:700;font-size:var(--text-lg);color:var(--text);display:flex;align-items:center;gap:12px;}
                .icon-mask{background-color:currentColor;display:inline-block;mask-size:contain;mask-repeat:no-repeat;mask-position:center;}
                .topbar-spacer{flex:1;}
                .btn-icon{width:34px;height:34px;border:1px solid var(--border);border-radius:var(--r-md);background:var(--surface-2);color:var(--text-muted);cursor:pointer;display:inline-flex;align-items:center;justify-content:center;transition:all var(--dur);}
                .btn-icon:hover{color:var(--text);background:var(--surface-3);}
                .auth-main{flex:1;display:flex;align-items:center;justify-content:center;padding:var(--sp-6) var(--sp-4);}
                .auth-card{width:100%;max-width:380px;padding:var(--sp-6);background:var(--surface);border:1px solid var(--border);border-radius:var(--r-xl);box-shadow:var(--shadow-lg);animation:authIn 280ms ease;}
                @keyframes authIn{from{opacity:0;transform:translateY(6px);}to{opacity:1;transform:translateY(0);}}
                .auth-card h1{font-size:var(--text-lg);font-weight:700;margin-bottom:var(--sp-1);}
                .auth-card .lead{font-size:var(--text-xs);color:var(--text-muted);margin-bottom:var(--sp-5);line-height:1.6;}
                .auth-form{display:flex;flex-direction:column;gap:var(--sp-4);}
                .auth-field label{font-size:var(--text-xs);font-weight:500;color:var(--text-muted);margin-bottom:var(--sp-2);display:block;}
                .auth-field input{width:100%;padding:8px 12px;border-radius:var(--r-md);border:1px solid var(--border);background:var(--surface-2);color:var(--text);font:inherit;font-size:var(--text-sm);}
                [data-theme="light"] .auth-field input{background:var(--surface);}
                .auth-field input:focus{outline:none;border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-dim);}
                .btn-primary{background:var(--accent);color:#fff;border:1px solid var(--accent);padding:10px 16px;border-radius:var(--r-md);cursor:pointer;font-weight:600;width:100%;transition:all var(--dur);}
                .btn-primary:hover{background:var(--accent-soft);border-color:var(--accent-soft);}
              </style>
            </head>
            <body>
              <div class="auth-app">
                <header class="topbar">
                  <div class="topbar-logo">
                    <i class="icon-mask" style="-webkit-mask-image:url('/icon_harvester/harvester.svg'); width:28px; height:28px;"></i>
                    Harvester Admin
                  </div>
                  <div class="topbar-spacer"></div>
                  <button type="button" class="btn-icon" id="themeBtn">
                    <i id="themeIcon" class="fa-solid fa-moon"></i>
                  </button>
                </header>
                <main class="auth-main">
                  <div class="auth-card">
                    <h1>Вхід</h1>
                    <p class="lead">Введіть пароль від Lampac для доступу до панелі Harvester.</p>
                    <form class="auth-form" id="loginForm">
                      <div class="auth-field"><label>Пароль</label><input type="password" id="password" required /></div>
                      <button type="submit" class="btn-primary">Увійти</button>
                    </form>
                  </div>
                </main>
              </div>
              <script>
                (function(){
                  function $(s){return document.querySelector(s);}
                  function setTheme(d){document.documentElement.setAttribute('data-theme',d?'dark':'light');try{localStorage.setItem('lampac-theme',d?'dark':'light');}catch(e){}syncThemeIcon();}
                  function syncThemeIcon(){var d=document.documentElement.getAttribute('data-theme')==='dark';var i=$('#themeIcon');if(i){i.className=d?'fa-solid fa-moon':'fa-solid fa-sun';}}
                  syncThemeIcon();$('#themeBtn').addEventListener('click',()=>setTheme(document.documentElement.getAttribute('data-theme')!=='dark'));
                  $('#loginForm').addEventListener('submit',e=>{e.preventDefault();document.cookie='accspasswd='+encodeURIComponent($('#password').value)+'; max-age=15552000; path=/; SameSite=Lax'+(window.isSecureContext?'; Secure':'');window.location.href='/harvester';});
                })();
              </script>
            </body>
            </html>
            """;
        }

        private string RenderSpa() {
            return """
            <!DOCTYPE html>
            <html lang="uk" data-theme="dark">
            <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
                <meta name="theme-color" content="#0c0e12" id="metaTheme">
                <title>Harvester Admin</title>
                <link rel="stylesheet" href="https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.5.1/css/all.min.css">
                <link rel="icon" type="image/svg+xml" href="/icon_harvester/harvester.svg">
                <link href="https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700&display=swap" rel="stylesheet">
                <script src="https://cdn.jsdelivr.net/npm/vue@2.6.14/dist/vue.js"></script>
                <script>
                    (function(){try{var t=localStorage.getItem('lampac-theme');var dark=t==='light'?false:t==='dark'?true:window.matchMedia('(prefers-color-scheme: dark)').matches;document.documentElement.setAttribute('data-theme',dark?'dark':'light');}catch(e){}})();
                </script>
                <style>
                    *,*::before,*::after{box-sizing:border-box;margin:0;padding:0;}
                    [v-cloak] { display: none !important; }
                    :root{--font-body:'Inter',system-ui,sans-serif;--font-mono:monospace;--text-xs:0.6875rem;--text-sm:0.8125rem;--text-base:0.875rem;--text-lg:1rem;--text-xl:1.25rem;--sp-1:0.25rem;--sp-2:0.5rem;--sp-3:0.75rem;--sp-4:1rem;--sp-5:1.25rem;--sp-6:1.5rem;--r-sm:6px;--r-md:8px;--r-lg:12px;--r-xl:16px;--dur:180ms;}
                    [data-theme="dark"]{--bg:#0c0e12;--surface:#13161d;--surface-2:#1a1e28;--surface-3:#222733;--border:#2a3040;--border-subtle:rgba(255,255,255,0.06);--text:#e2e6ef;--text-muted:#7c849a;--text-faint:#4d5568;--accent:#3ec9d1;--accent-soft:#2ea8b0;--accent-dim:rgba(62,201,209,0.12);--accent-hover:rgba(62,201,209,0.22);--ok:#10b981;--warn:#facc15;--err:#ef4444;--shadow-sm:0 1px 2px rgba(0,0,0,0.3);--shadow-lg:0 12px 40px rgba(0,0,0,0.45);}
                    [data-theme="light"]{--bg:#f4f5f8;--surface:#ffffff;--surface-2:#f0f1f5;--surface-3:#e8eaf0;--border:#d4d8e3;--border-subtle:rgba(0,0,0,0.06);--text:#1a1e28;--text-muted:#6b7280;--text-faint:#9ca3af;--accent:#0d9499;--accent-soft:#0b7d82;--accent-dim:rgba(13,148,153,0.1);--accent-hover:rgba(13,148,153,0.18);--ok:#059669;--warn:#eab308;--err:#dc2626;--shadow-sm:0 1px 2px rgba(0,0,0,0.06);--shadow-lg:0 12px 32px rgba(0,0,0,0.12);}
                    html,body{height:100%;overflow:hidden;font-family:var(--font-body);font-size:var(--text-base);color:var(--text);background:var(--bg);line-height:1.5;}
                    .app{display:flex;flex-direction:column;height:100dvh;}
                    .icon-mask{background-color:currentColor;display:inline-block;mask-size:contain;mask-repeat:no-repeat;mask-position:center;}
                    .app-chrome{display:flex;flex-direction:column;flex-shrink:0;z-index:35;background:var(--surface);border-bottom:1px solid var(--border);}
                    .topbar{display:flex;align-items:center;gap:var(--sp-4);padding:var(--sp-3) var(--sp-6);min-height:52px;flex-wrap:wrap;}
                    .topbar-logo{font-weight:700;font-size:var(--text-lg);display:flex;align-items:center;gap:12px;color:var(--text);}
                    .topbar-divider{width:1px;height:24px;background:var(--border);}
                    .tabs{display:flex;gap:2px;background:var(--surface-2);padding:3px;border-radius:var(--r-md);border:1px solid var(--border-subtle);}
                    .topbar-spacer{flex:1;}
                    .btn-icon{width:34px;height:34px;border:1px solid var(--border);border-radius:var(--r-md);background:var(--surface-2);color:var(--text-muted);cursor:pointer;display:inline-flex;align-items:center;justify-content:center;transition:all var(--dur);}
                    .btn-icon:hover{color:var(--text);background:var(--surface-3);}
                    .tab{font:inherit;font-size:var(--text-xs);font-weight:600;padding:5px 12px;border:none;border-radius:5px;background:transparent;color:var(--text-muted);cursor:pointer;display:flex;align-items:center;gap:6px;}
                    .tab:hover{color:var(--text);background:var(--surface-3);}
                    .tab.active{background:var(--surface);color:var(--accent);box-shadow:var(--shadow-sm);}

                    .btn{font:inherit;font-size:var(--text-xs);font-weight:600;padding:6px 14px;border-radius:var(--r-md);border:1px solid transparent;background:var(--accent-dim);color:var(--accent);cursor:pointer;display:inline-flex;align-items:center;justify-content:center;gap:var(--sp-2); transition:all var(--dur);}
                    .btn:hover:not(:disabled){transform:translateY(-1px);box-shadow:var(--shadow-sm);}
                    .btn:disabled{opacity:0.5;cursor:not-allowed;background:var(--surface-2) !important;color:var(--text-faint) !important;border-color:var(--border) !important;box-shadow:none !important;transform:none !important;}

                    .btn-primary{background:var(--accent);color:#fff;border-color:var(--accent);}
                    .btn-primary:hover:not(:disabled){background:var(--accent-soft);color:#fff;}

                    .btn-warn{border-color:#f97316;background:rgba(249,115,22,0.12);color:#f97316;}
                    .btn-warn:hover:not(:disabled){background:rgba(249,115,22,0.25) !important;}

                    .btn-success{border-color:#10b981;background:rgba(16,185,129,0.12);color:#10b981;}
                    .btn-success:hover:not(:disabled){background:rgba(16,185,129,0.25) !important;}

                    .btn-danger{border-color:var(--err);background:rgba(239,68,68,0.12);color:var(--err);}
                    .btn-danger:hover:not(:disabled){background:rgba(239,68,68,0.25) !important;}

                    .btn-blue{border-color:#3b82f6;background:rgba(59,130,246,0.15);color:#60a5fa;}
                    .btn-blue:hover:not(:disabled){background:rgba(59,130,246,0.25) !important;}

                    .filter-chips{display:flex;flex-wrap:wrap;gap:8px;align-items:center;}
                    .chip{font-size:11px;font-weight:600;padding:6px 12px;border-radius:16px;border:1px solid var(--border);background:var(--surface-2);color:var(--text-muted);cursor:pointer;display:inline-flex;align-items:center;gap:6px;}
                    .chip img{border-radius:2px;}
                    .chip:hover{background:var(--surface-3);color:var(--text);}
                    .chip.active{background:var(--accent-dim);border-color:var(--accent);color:var(--accent);}

                    .modal-overlay{position:fixed;inset:0;background:rgba(0,0,0,0.6);z-index:100;display:flex;align-items:center;justify-content:center;animation:fadeIn var(--dur) ease;}
                    .modal{background:var(--surface);width:100%;max-width:420px;border-radius:var(--r-xl);border:1px solid var(--border);box-shadow:var(--shadow-lg);}
                    .modal-header{padding:var(--sp-4);border-bottom:1px solid var(--border);display:flex;justify-content:space-between;align-items:center;}
                    .modal-header h3{margin:0;font-size:var(--text-lg);color:var(--text);font-weight:600;display:flex;align-items:center;}
                    .modal-body{padding:var(--sp-4);display:flex;flex-direction:column;gap:var(--sp-3);}
                    .modal-close{background:none;border:none;color:var(--text-muted);cursor:pointer;font-size:1.2rem;padding:4px;border-radius:4px;display:flex;align-items:center;justify-content:center;}
                    .modal-close:hover{background:var(--surface-3);color:var(--text);}
                    .modal-divider{border:0;border-top:1px solid var(--border);margin:4px 0;}

                    main{overflow-y:auto;padding:var(--sp-5);flex:1;display:flex;flex-direction:column;}
                    main::-webkit-scrollbar{width:6px;}
                    main::-webkit-scrollbar-track{background:transparent;}
                    main::-webkit-scrollbar-thumb{background:var(--border);border-radius:6px;}

                    .panel{display:none;max-width:1400px;margin:0 auto;width:100%;animation:fadeIn 200ms ease;}
                    .panel.active{display:block;}
                    @keyframes fadeIn{from{opacity:0;transform:translateY(4px);}to{opacity:1;transform:translateY(0);}}

                    .info-box{background:var(--surface-2);border:1px solid var(--border);border-radius:var(--r-md);padding:var(--sp-4);margin-top:var(--sp-4);}
                    .info-box p{margin-bottom:8px;font-size:var(--text-sm);display:flex;justify-content:space-between;border-bottom:1px dashed var(--border-subtle);padding-bottom:4px;}
                    .info-box p:last-of-type{border-bottom:none;margin-bottom:0;}
                    .text-ok{color:var(--ok);font-weight:600;}
                    .text-faint{color:var(--text-faint);}
                    .text-warn{color:var(--warn);font-weight:600;}
                    .text-err{color:var(--err);font-weight:600;}

                    .updated-list{max-height:120px;overflow-y:auto;background:var(--surface-3);border-radius:var(--r-sm);padding:8px 12px;font-size:12px;color:var(--text-muted);}
                    .stats-grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:var(--sp-4);margin-bottom:var(--sp-5);}
                    .stat-card{background:var(--surface);border:1px solid var(--border);border-radius:var(--r-lg);padding:var(--sp-3) var(--sp-4);display:flex;align-items:center;justify-content:space-between;}
                    .stat-info h3{font-size:1.5rem;color:var(--accent);margin:0;font-weight:700;}
                    .stat-info p{font-size:var(--text-xs);color:var(--text-muted);text-transform:uppercase;margin:0;font-weight:600;}
                    .stat-icon{color:var(--surface-3);opacity:0.5;}

                    .search-bar{position:relative;margin-bottom:var(--sp-4);display:flex;gap:12px;align-items:center;flex-wrap:wrap;}
                    .filter-input{font-size:var(--text-sm);padding:9px 12px 9px 36px;border-radius:var(--r-lg);border:1px solid var(--border);background:var(--surface);color:var(--text);width:100%;box-sizing:border-box;}
                    .filter-input:focus{outline:none;border-color:var(--accent);box-shadow:0 0 0 3px var(--accent-dim);}
                    select.filter-input{padding:9px 12px;}

                    .test-input { font-size:12px; padding:6px 8px; border-radius:4px; border:1px solid var(--border); background:var(--surface-2); color:var(--text); width:100%; box-sizing:border-box; }
                    .test-input:focus { outline:none; border-color:var(--accent); }
                    .domain-summary { font-size:11px; color:var(--accent); white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                    .domains-box { margin:6px 0 10px 26px; padding:10px; border:1px dashed var(--border); border-radius:8px; background:var(--surface-2); display:flex; flex-direction:column; gap:6px; }
                    .domains-row { display:flex; align-items:center; gap:8px; }
                    .domains-row .test-input { flex:1; min-width:0; }
                    .domains-label { width:90px; flex-shrink:0; font-size:11px; color:var(--text-muted); }
                    .domains-status { width:120px; flex-shrink:0; font-size:11px; color:var(--text-muted); white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
                    .domains-status.ok { color:var(--ok); }
                    .domains-status.error { color:var(--err); }
                    .domains-hint { font-size:11px; color:var(--text-faint); margin-top:2px; }
                    select.test-input { padding: 5px 8px; }

                    /* Toggle and Checkbox Overrides */
                    input[type="checkbox"] { accent-color: #3ec9d1; cursor: pointer; }
                    .toggle-switch { position: relative; display: inline-block; width: 36px; height: 20px; margin: 0; vertical-align: middle; }
                    .toggle-switch input { opacity: 0; width: 0; height: 0; position: absolute; }
                    .toggle-slider { position: absolute; cursor: pointer; top: 0; left: 0; right: 0; bottom: 0; background-color: var(--surface-3); transition: .2s; border-radius: 20px; border: 1px solid var(--border); box-sizing: border-box; }
                    .toggle-slider:before { position: absolute; content: ""; height: 14px; width: 14px; left: 2px; bottom: 2px; background-color: var(--text-muted); transition: .2s; border-radius: 50%; }
                    .toggle-switch input:checked + .toggle-slider { background-color: rgba(62, 201, 209, 0.15); border-color: #3ec9d1; }
                    .toggle-switch input:checked + .toggle-slider:before { transform: translateX(16px); background-color: #3ec9d1; }

                    table{width:100%;border-collapse:collapse;font-size:var(--text-sm);background:var(--surface);border-radius:var(--r-lg);overflow:hidden;border:1px solid var(--border);}
                    th,td{padding:var(--sp-3) var(--sp-4);border-bottom:1px solid var(--border-subtle);text-align:left;vertical-align:middle;}
                    th{font-size:var(--text-xs);color:var(--text-faint);background:var(--surface-2);text-transform:uppercase;}
                    tr:hover td{background:var(--surface-2);}

                    /* Відкалібровані бейджі для однакового розміру та вирівнювання */
                    .badge-provider{font-size:10px;padding:2px 4px;border-radius:4px;display:inline-block;width:65px;text-align:center;font-weight:bold;margin-right:6px;}
                    .badge-tmdb{color:#60a5fa;background:rgba(96,165,250,0.2);}
                    .badge-imdb{color:#facc15;background:rgba(250,204,21,0.2);}
                    .badge-kinobaza{color:#34d399;background:rgba(16,185,129,0.2);}

                    .id-link{font-family:var(--font-mono);font-size:12px;color:var(--text);text-decoration:none !important;cursor:pointer;transition:color var(--dur);}
                    .id-link:hover{color:var(--accent) !important;text-decoration:underline !important;}

                    .status-item{display:inline-flex;align-items:center;gap:6px;padding:4px 10px;border-radius:6px;font-size:11px;font-weight:600;}
                    .type-movie{background:rgba(239,68,68,0.15);color:#f87171;}
                    .type-tv{background:rgba(59,130,246,0.15);color:#60a5fa;}
                    .state-green{background:rgba(16,185,129,0.15);color:#34d399;}
                    .state-yellow{background:rgba(250,204,21,0.15);color:#facc15;}
                    .state-gray{background:rgba(156,163,175,0.15);color:#9ca3af;}
                    .state-blue{background:rgba(59,130,246,0.15);color:#60a5fa;}

                    /* Картка серіалу в колонці «Статус / Епізоди» */
                    .tv-card{display:flex;flex-direction:column;gap:4px;font-size:11px;line-height:1.35;color:var(--text-muted);min-width:170px;}
                    .tv-card .status-item{justify-content:flex-start;align-self:flex-start;}
                    .tv-line{display:flex;align-items:baseline;gap:5px;}
                    .tv-line > span{flex:1;min-width:0;}
                    .tv-line b{color:var(--text);font-weight:600;}
                    .tv-line i{width:12px;text-align:center;opacity:.8;}
                    .tv-ok{color:#34d399;}
                    .tv-dim{color:var(--text-faint);}
                    .state-red{background:rgba(239,68,68,0.15);color:#f87171;}
                    .tv-toggle{cursor:pointer;user-select:none;}
                    .tv-toggle:hover span{color:var(--accent);}
                    .tv-caret{font-size:9px;margin-left:3px;width:auto !important;}
                    .tv-seasons{display:flex;flex-wrap:wrap;gap:3px;max-width:190px;}
                    .tv-chip{font-size:10px;padding:1px 5px;border-radius:4px;background:var(--surface-2);border:1px solid var(--border);color:var(--text-muted);font-family:var(--font-mono);}

                    .action-btn-icon{width:22px;height:22px;background:transparent;border:none;color:var(--text-faint);cursor:pointer;display:inline-flex;align-items:center;justify-content:center;transition:color 0.2s;}
                    .action-btn-update:hover{color:#60a5fa;}
                    .action-btn-delete:hover{color:#f87171;}

                    .log-console{background:#0c0e12;color:#4ade80;padding:var(--sp-4);border-radius:var(--r-lg);font-family:var(--font-mono);font-size:var(--text-xs);height:calc(100vh - 200px);overflow-y:auto;border:1px solid var(--border);line-height:1.6;}
                    .log-err{color:#f87171;}
                    .log-warn{color:#facc15;}
                    .log-time{color:#4d5568;margin-right:8px;}

                    .settings-group{background:var(--surface);border:1px solid var(--border);border-radius:var(--r-lg);padding:var(--sp-5);margin-bottom:var(--sp-4);}
                    .settings-group h3{color:var(--accent);margin-bottom:var(--sp-3);font-size:var(--text-base);display:flex;align-items:center;gap:8px;}

                    .status-icon-btn{background:transparent; border:none; color:var(--text-muted); cursor:pointer; display:inline-flex; align-items:center; justify-content:center; padding:0; transition:color 0.2s;}
                    .status-icon-btn:hover{color:var(--text);}

                    .settings-subtabs { display:flex; gap:2px; background:var(--surface-2); padding:5px; border-radius:8px; margin-bottom:20px; width: fit-content; border:1px solid var(--border-subtle); }
                    .settings-subtabs button { font:inherit; font-size:14px; font-weight:600; padding:10px 20px; border:none; border-radius:6px; background:transparent; color:var(--text-muted); cursor:pointer; display:flex; align-items:center; gap:8px; transition:all 0.2s; }
                    .settings-subtabs button:hover { color:var(--text); }
                    .settings-subtabs button.active-world { background:var(--surface-3); color:var(--accent); box-shadow:var(--shadow-sm); }
                    .settings-subtabs button.active-ua { background:var(--surface-3); color:#eab308; box-shadow:var(--shadow-sm); }
                    .settings-subtabs button.active-anime { background:var(--surface-3); color:#ef4444; box-shadow:var(--shadow-sm); }
                    .settings-subtabs button.active-uakino { background:var(--surface-3); color:#a855f7; box-shadow:var(--shadow-sm); }
                    .settings-subtabs button.active-custom { background:var(--surface-3); color:#22c55e; box-shadow:var(--shadow-sm); }
                    .cb-grid { display:grid; grid-template-columns:repeat(auto-fill, minmax(260px, 1fr)); gap:12px; }
                    .cb-field label { display:block; font-size:12px; font-weight:600; color:var(--text-muted); margin-bottom:4px; }
                    .cb-field .hint { font-size:11px; color:var(--text-faint); margin-top:3px; line-height:1.4; }
                    .cb-trace { font-family:monospace; font-size:12px; background:var(--surface-2); border:1px solid var(--border); border-radius:6px; padding:8px; max-height:260px; overflow:auto; white-space:pre-wrap; word-break:break-all; }
                    .settings-frame-area { border: 1px dashed var(--border-subtle); padding: 20px; border-radius: 12px; background: var(--surface-2); margin-bottom: 20px; }
                </style>
            </head>
            <body>
                <div id="app" class="app" v-cloak>
                    <div class="app-chrome">
                        <header class="topbar">
                            <div class="topbar-logo">
                                <i class="icon-mask" style="-webkit-mask-image:url('/icon_harvester/harvester.svg'); width:48px; height:48px;"></i>
                                Harvester Admin
                            </div>
                            <div class="topbar-spacer"></div>
                            <button type="button" class="btn-icon" id="themeBtn" title="Змінити тему (Alt+T)">
                                <i id="themeIcon" class="fa-solid fa-moon"></i>
                            </button>
                            <div class="topbar-divider"></div>
                            <div class="tabs">
                                <button class="tab" :class="{active: activeTab === 'db'}" @click="changeTab('db')">
                                    <i class="fa-solid fa-database"></i> База Даних
                                </button>
                                <button class="tab" :class="{active: activeTab === 'calendar'}" @click="changeTab('calendar')">
                                    <i class="fa-solid fa-calendar-days"></i> Календар
                                </button>
                                <button class="tab" :class="{active: activeTab === 'kinobaza'}" @click="changeTab('kinobaza')">
                                    <i class="fa-solid fa-film"></i> Кінобаза (CSV)
                                </button>
                                <button class="tab" :class="{active: activeTab === 'settings'}" @click="changeTab('settings')">
                                    <i class="fa-solid fa-gear"></i> Налаштування
                                </button>
                                <button class="tab" :class="{active: activeTab === 'logs'}" @click="changeTab('logs')">
                                    <i class="fa-solid fa-file-lines"></i> Логи
                                </button>
                                <button class="tab" :class="{active: activeTab === 'scheduler'}" @click="changeTab('scheduler')">
                                    <i class="fa-solid fa-clock"></i> Планувальник
                                </button>
                                <button class="tab" :class="{active: activeTab === 'finder'}" @click="changeTab('finder')">
                                    <i class="fa-solid fa-magnifying-glass-location"></i> Пошук джерел
                                </button>
                            </div>
                        </header>
                    </div>

                    <main>
                        <div class="panel" :class="{active: activeTab === 'db'}">
                            <div class="stats-grid">
                                <div class="stat-card">
                                    <div class="stat-info"><h3>{{ dbData.length }}</h3><p>Всього в базі</p></div>
                                    <i class="fa-solid fa-server stat-icon" style="font-size:32px;"></i>
                                </div>
                                <div class="stat-card">
                                    <div class="stat-info"><h3>{{ dbData.filter(x => x.type === 'Movie').length }}</h3><p>Фільмів</p></div>
                                    <i class="fa-solid fa-film stat-icon" style="font-size:32px;"></i>
                                </div>
                                <div class="stat-card">
                                    <div class="stat-info">
                                        <h3 style="display:flex; align-items:baseline; gap:4px;">{{ dbData.filter(x => x.type === 'TV').length }} <span style="font-size:14px; color:var(--text-muted); font-weight:600;">/ {{ dbData.filter(x => x.type === 'TV' && tvSummary(x).state === 'running').length }} тривають</span></h3>
                                        <p>Серіалів</p>
                                    </div>
                                    <i class="fa-solid fa-tv stat-icon" style="font-size:32px;"></i>
                                </div>
                            </div>

                            <div class="search-bar">
                                <div style="position:relative; flex:1; min-width:200px; max-width:400px;">
                                    <i class="fa-solid fa-search search-icon" style="position:absolute; left:12px; top:50%; transform:translateY(-50%); color:var(--text-muted);"></i>
                                    <input type="text" v-model="searchQuery" class="filter-input" placeholder="Пошук по назві, TMDB або IMDB ID..." style="padding-left:36px;">
                                </div>
                                <select v-model="dbFilterYear" class="filter-input" style="width:120px;">
                                    <option value="">Всі роки</option>
                                    <option v-for="y in availableDbYears" :key="y" :value="y">{{y}}</option>
                                </select>
                                <select v-model="dbFilterKind" class="filter-input" style="width:190px;">
                                    <option value="">Фільми й серіали</option>
                                    <option value="movie">Фільми</option>
                                    <option value="tv">Серіали: усі</option>
                                    <option value="running">Серіали: тривають</option>
                                    <option value="ended">Серіали: завершені</option>
                                    <option value="canceled">Серіали: скасовані</option>
                                    <option value="unknown">Серіали: не перевірені в TMDb</option>
                                </select>
                                <select v-model="dbFilterBalancer" class="filter-input" style="width:160px;">
                                    <option value="">Всі джерела</option>
                                    <option v-for="b in balancerList" :key="b" :value="b">{{b}}</option>
                                </select>

                                <div style="display:flex; gap:15px; margin-left:auto; align-items:center;">
                                    <div style="font-size:13px; font-weight:600; color:var(--text-muted);">
                                        Знайдено: <span style="color:var(--accent);">{{ filteredDb.length }}</span> з {{ dbData.length }}
                                    </div>
                                    <div style="display:flex; gap:8px;">
                                        <button class="btn btn-blue" @click="openBalancerModal" title="Очищення та оновлення даних окремих балансерів" style="flex-shrink:0; display:flex; align-items:center;">
                                            <i class="fa-solid fa-layer-group" style="margin-right:6px;"></i> Балансери
                                        </button>
                                        <button class="btn btn-blue" @click="showUpdateModal = true" title="Масове оновлення" style="flex-shrink:0; display:flex; align-items:center;">
                                            <i class="fa-solid fa-rotate-right" style="margin-right:6px;"></i> Оновити...
                                        </button>
                                        <button class="btn btn-warn" @click="showDeleteModal = true" title="Очищення бази" style="flex-shrink:0; display:flex; align-items:center;">
                                            <i class="fa-solid fa-triangle-exclamation" style="margin-right:6px;"></i> Видалити...
                                        </button>
                                    </div>
                                </div>
                            </div>

                            <div style="border-radius:var(--r-lg); overflow:hidden; border:1px solid var(--border);">
                                <table>
                                    <thead><tr><th style="width:160px;">ID</th><th>Назва / Оригінал</th><th style="width:200px;">Статус / Епізоди</th><th style="width:190px;">Джерела</th><th style="width:140px;">Оновлено</th><th style="width:100px;">Дія</th></tr></thead>
                                    <tbody>
                                        <tr v-if="paginatedDb.length === 0">
                                            <td colspan="6" style="text-align:center; padding:20px; color:var(--text-muted);">База порожня або нічого не знайдено за фільтрами.</td>
                                        </tr>
                                        <tr v-for="item in paginatedDb" :key="item.type + '_' + item.tmdbId">
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:6px;">
                                                    <div style="display:flex; align-items:center;"><span class="badge-provider badge-tmdb">TMDB</span> <a :href="`https://www.themoviedb.org/${item.type === 'TV' ? 'tv' : 'movie'}/${item.tmdbId}?language=uk-UA`" target="_blank" class="id-link">{{ item.tmdbId }}</a></div>
                                                    <div v-if="item.imdbId" style="display:flex; align-items:center;"><span class="badge-provider badge-imdb">IMDb</span> <a :href="`https://www.imdb.com/title/${item.imdbId}/`" target="_blank" class="id-link">{{ item.imdbId }}</a></div>
                                                </div>
                                            </td>
                                            <td>
                                                <strong style="color:var(--text); font-size:var(--text-base);">{{ item.titleUa || 'Невідомо' }}</strong> <span style="color:var(--accent);">({{ item.year }})</span><br>
                                                <span style="color:var(--text-faint); font-size:var(--text-xs);">{{ item.originalTitle }}</span>
                                            </td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:6px; align-items:flex-start;">
                                                    <div class="status-item" :class="item.type === 'TV' ? 'type-tv' : 'type-movie'" style="min-width:110px; justify-content:center;">{{ item.type === 'TV' ? 'Серіал' : 'Фільм' }}</div>
                                                    <tv-status v-if="item.type === 'TV'" :item="item"></tv-status>
                                                </div>
                                            </td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:4px;">
                                                    <div v-for="(val, key) in item.balancers" :key="key" v-if="key !== 'UAkinoTV'" style="display:flex; align-items:center; gap:4px;">
                                                        <span class="status-item" :class="val === 'NOT_FOUND' ? 'type-movie' : 'state-green'" style="width: 120px; min-width: 120px; justify-content: flex-start; overflow: hidden; white-space: nowrap;">
                                                            <span v-html="getProviderIcon(key)"></span>{{ key }}
                                                        </span>
                                                        <button class="action-btn-icon action-btn-update" @click="updateBalancer((item.type==='TV'?'tv_':'movie_')+item.tmdbId, key)" title="Очистити кеш (залишити посилання)">
                                                            <i class="fa-solid fa-rotate-right"></i>
                                                        </button>
                                                        <button class="action-btn-icon action-btn-delete" @click="deleteBalancer((item.type==='TV'?'tv_':'movie_')+item.tmdbId, key)" title="Повністю видалити з бази">
                                                            <i class="fa-solid fa-trash-can"></i>
                                                        </button>
                                                    </div>
                                                </div>
                                            </td>
                                            <td style="color:var(--text-muted); font-size:var(--text-xs);">{{ new Date(item.updatedAt).toLocaleString('uk-UA') }}</td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:4px;">
                                                    <button class="btn btn-danger btn-sm" @click="deleteItem((item.type==='TV'?'tv_':'movie_')+item.tmdbId)">Видалити</button>
                                                </div>
                                            </td>
                                        </tr>
                                    </tbody>
                                </table>
                            </div>

                            <div style="display:flex; justify-content:space-between; align-items:center; margin-top:15px;">
                                <div>
                                    <span style="font-size:12px; color:var(--text-muted); margin-right:8px;">Показувати по:</span>
                                    <select v-model.number="dbPerPage" class="filter-input" style="width:70px; padding:4px;">
                                        <option value="20">20</option>
                                        <option value="50">50</option>
                                        <option value="100">100</option>
                                        <option value="500">500</option>
                                    </select>
                                </div>
                                <div style="display:flex; gap:10px; align-items:center;">
                                    <button class="btn btn-sm" @click="dbCurrentPage--" :disabled="dbCurrentPage <= 1"><i class="fa-solid fa-chevron-left"></i></button>
                                    <span style="font-size:13px; font-weight:600;">Сторінка {{ dbCurrentPage }} з {{ dbTotalPages }}</span>
                                    <button class="btn btn-sm" @click="dbCurrentPage++" :disabled="dbCurrentPage >= dbTotalPages"><i class="fa-solid fa-chevron-right"></i></button>
                                </div>
                            </div>
                        </div>

                        <div class="panel" :class="{active: activeTab === 'kinobaza'}">

                            <div class="stats-grid">
                                <div class="stat-card">
                                    <div class="stat-info">
                                        <h3 style="display:flex; align-items:baseline; gap:4px;">
                                            {{ queueData.length }} <span style="font-size:14px; color:var(--text-muted); font-weight:600;">/ {{ queueStats.found }} зн.</span>
                                        </h3>
                                        <p>Всього в базі</p>
                                    </div>
                                    <i class="fa-solid fa-server stat-icon" style="font-size:32px;"></i>
                                </div>
                                <div class="stat-card">
                                    <div class="stat-info">
                                        <h3 style="display:flex; align-items:baseline; gap:4px;">
                                            {{ queueStats.movies }} <span style="font-size:14px; color:var(--text-muted); font-weight:600;">/ {{ queueStats.moviesFound }} зн.</span>
                                        </h3>
                                        <p>Фільмів</p>
                                    </div>
                                    <i class="fa-solid fa-film stat-icon" style="font-size:32px;"></i>
                                </div>
                                <div class="stat-card">
                                    <div class="stat-info">
                                        <h3 style="display:flex; align-items:baseline; gap:4px;">
                                            {{ queueStats.tv }} <span style="font-size:14px; color:var(--text-muted); font-weight:600;">/ {{ queueStats.tvFound }} зн.</span>
                                        </h3>
                                        <p>Серіалів</p>
                                    </div>
                                    <i class="fa-solid fa-tv stat-icon" style="font-size:32px;"></i>
                                </div>
                            </div>

                            <div class="settings-group" style="padding-bottom:10px;">
                                <h3><i class="fa-solid fa-rotate" style="margin-right:8px;"></i> Синхронізація з kinobazaua.com</h3>
                                <p style="color:var(--text-muted); font-size:var(--text-sm); margin-bottom:12px;">Тайтли з українською доріжкою зі списків Кінобази (дубляж, Netflix з укр. аудіо, кінопрокат) зіставляються з TMDb і додаються в чергу нижче. Оновлення — раз на добу автоматично. Тайтли, які ще не вийшли, додаються в чергу після дати релізу. Налаштування: <code>database/Harvester/kinobaza_sync_config.json</code>.</p>
                                <div v-if="kbStats" style="display:flex; gap:18px; flex-wrap:wrap; font-size:13px; margin-bottom:12px;">
                                    <span>Тайтлів: <strong>{{ kbStats.total || 0 }}</strong></span>
                                    <span>З укр. аудіо: <strong>{{ kbStats.withUaAudio || 0 }}</strong></span>
                                    <span>Зіставлено з TMDb: <strong class="text-ok">{{ kbStats.matched || 0 }}</strong></span>
                                    <span>Не знайдено в TMDb: <strong :class="kbStats.unmatched > 0 ? 'text-err' : ''">{{ kbStats.unmatched || 0 }}</strong></span>
                                    <span>Чекають релізу: <strong>{{ kbStats.waitingRelease || 0 }}</strong></span>
                                    <span>Передано в чергу: <strong>{{ kbStats.enqueued || 0 }}</strong></span>
                                    <span>Останнє оновлення: <strong>{{ kbStats.lastRun ? new Date(kbStats.lastRun).toLocaleString('uk-UA') : 'ще не було' }}</strong></span>
                                </div>
                                <div v-if="kbStats && kbStats.isRunning" style="font-size:13px; color:var(--warn); margin-bottom:10px;">
                                    <i class="fa-solid fa-spinner fa-spin"></i>
                                    {{ kbStats.phase === 'lists' ? 'Читаю списки Кінобази' : (kbStats.phase === 'tmdb' ? 'Зіставляю з TMDb' : 'Додаю в чергу') }}: {{ kbStats.pagesDone || 0 }} / {{ kbStats.pagesTotal || 0 }}
                                </div>
                                <div v-if="kbStats && !kbStats.isRunning && kbStats.lastFinished" style="font-size:12px; color:var(--text-muted); margin-bottom:10px;">
                                    Останній запуск: нових {{ kbStats.lastNewTitles || 0 }}, зіставлено {{ kbStats.lastMatched || 0 }}, не знайдено {{ kbStats.lastUnmatched || 0 }}, додано в чергу {{ kbStats.lastEnqueued || 0 }}<span v-if="kbStats.lastError" class="text-err"> · {{ kbStats.lastError }}</span>
                                </div>
                                <div style="display:flex; gap:10px; flex-wrap:wrap;">
                                    <button class="btn btn-blue" @click="runKinobaza(false)" :disabled="kbStats && kbStats.isRunning" style="width:200px;"><i class="fa-solid fa-rotate" style="margin-right:4px;"></i> Оновити зараз</button>
                                    <button class="btn btn-success" @click="runKinobaza(true)" :disabled="kbStats && kbStats.isRunning" style="width:200px;" title="Пройти всі сторінки списків (≈160 запитів до сайту з паузою 4 с, ~15 хв, плюс зіставлення з TMDb)"><i class="fa-solid fa-download" style="margin-right:4px;"></i> Повний імпорт</button>
                                    <button class="btn btn-danger" @click="stopKinobaza" :disabled="!kbStats || !kbStats.isRunning" style="width:130px;"><i class="fa-solid fa-stop" style="margin-right:4px;"></i> Зупинити</button>
                                </div>
                                <details v-if="kbStats && kbStats.unmatchedList && kbStats.unmatchedList.length" style="margin-top:12px; font-size:12px;">
                                    <summary style="cursor:pointer; color:var(--text-muted);">Не знайдені в TMDb ({{ kbStats.unmatched || 0 }}) — повторна спроба через 7 днів</summary>
                                    <ul class="updated-list" style="max-height:160px; margin-top:6px;"><li v-for="u in kbStats.unmatchedList" :key="u.slug"><a :href="'https://kinobazaua.com/titles/' + u.slug" target="_blank" rel="noopener">{{ u.titleUa }}</a> / {{ u.titleEn }} ({{ u.year }}{{ u.isTv ? ', серіал' : '' }})</li></ul>
                                </details>
                            </div>

                            <div class="settings-group" style="padding-bottom:10px;">
                                <h3><i class="fa-solid fa-file-csv" style="margin-right:8px;"></i> Завантаження CSV (Kinobaza)</h3>
                                <p style="color:var(--text-muted); font-size:var(--text-sm); margin-bottom:15px;">Імпорт бази з CSV файлу. Файл має містити колонки: <code>name_uk</code>, <code>year</code>, <code>imdb_id</code>, <code>themoviedb_id</code>.</p>
                                <div style="display:flex; flex-direction:column; gap:10px;">
                                    <div style="display:flex; gap:10px; flex-wrap:wrap; align-items: center;">
                                        <input type="file" id="csvFileInput" accept=".csv" class="filter-input" style="width:250px; padding:6px 12px; background:var(--surface-3);" @change="handleFileUpload">
                                        <select v-model="csvType" class="filter-input" style="width:160px;" title="Тип контенту у файлі">
                                            <option value="auto">Автовизначення</option>
                                            <option value="movie">Тільки Фільми</option>
                                            <option value="tv">Тільки Серіали</option>
                                        </select>
                                        <select v-model="manualBalancer" class="filter-input" style="width:160px;">
                                            <option value="">Всі балансери</option>
                                            <option v-for="b in balancerList" :key="b" :value="b">{{b}}</option>
                                        </select>
                                    </div>
                                    <div style="display:flex; gap:10px; margin-top:5px; align-items:center;">
                                        <button class="btn btn-blue" @click="uploadCsvFile" :disabled="!csvFile || (schedStats && schedStats.isCrawlerRunning)" style="width:230px;">
                                            <i class="fa-solid fa-upload" style="margin-right:4px;"></i> Додати файл до бази
                                        </button>
                                        <button class="btn btn-success" @click="startCsvCrawler" :disabled="(queueData.length === 0) || (schedStats && schedStats.isCrawlerRunning)" style="width:200px;">
                                            <i class="fa-solid fa-play" style="margin-right:4px;"></i> Запустити сканування
                                        </button>
                                        <button class="btn btn-danger" @click="stopCrawler" :disabled="!schedStats || !schedStats.isCrawlerRunning" style="width:130px;">
                                            <i class="fa-solid fa-stop" style="margin-right:4px;"></i> Зупинити
                                        </button>
                                        <button class="btn btn-warn" @click="clearQueue" :disabled="(queueData.length === 0) || (schedStats && schedStats.isCrawlerRunning)" style="width:160px;">
                                            <i class="fa-solid fa-trash" style="margin-right:4px;"></i> Очистити базу
                                        </button>
                                    </div>

                                    <div v-if="schedStats && schedStats.isCrawlerRunning" style="margin-top:15px; background:var(--surface-3); border:1px solid var(--border); border-radius:var(--r-md); padding:15px;">
                                        <h4 style="margin:0 0 10px 0; font-size:14px; color:var(--warn); display:flex; align-items:center; gap:8px;">
                                            <i class="fa-solid fa-spinner fa-spin"></i> Сканування в процесі...
                                        </h4>
                                        <div style="display:flex; gap:20px; font-size:13px;">
                                            <p style="margin:0;"><span>Додано/Оновлено:</span> <strong class="text-ok">{{ schedStats.crawlerAddedCount }}</strong></p>
                                            <p style="margin:0;"><span>Помилок:</span> <strong :class="schedStats.crawlerErrors > 0 ? 'text-err' : 'text-ok'">{{ schedStats.crawlerErrors }}</strong></p>
                                        </div>

                                        <div v-if="schedStats.crawlerErrorDetails && schedStats.crawlerErrorDetails.length > 0" style="margin-top:10px;">
                                            <div style="font-size:12px; font-weight:600; margin-bottom:4px; color:var(--err);">Останні помилки:</div>
                                            <ul class="updated-list" style="color:var(--err); background:rgba(239,68,68,0.15); max-height:80px; margin:0;"><li v-for="err in schedStats.crawlerErrorDetails.slice(-5)">{{ err }}</li></ul>
                                        </div>

                                        <div v-if="schedStats.crawlerAddedItems && schedStats.crawlerAddedItems.length > 0" style="margin-top:10px;">
                                            <div style="font-size:12px; font-weight:600; margin-bottom:4px; color:var(--text-faint);">Останні знайдені:</div>
                                            <ul class="updated-list" style="max-height:80px; margin:0;"><li v-for="item in schedStats.crawlerAddedItems.slice(-5)">{{ item }}</li></ul>
                                        </div>
                                    </div>
                                </div>
                            </div>

                            <div class="search-bar">
                                <div style="position:relative; flex:1; min-width:200px; max-width:350px;">
                                    <i class="fa-solid fa-search search-icon" style="position:absolute; left:12px; top:50%; transform:translateY(-50%); color:var(--text-muted);"></i>
                                    <input type="text" v-model="queueSearchQuery" class="filter-input" placeholder="Пошук по назві або ID..." style="padding-left:36px;">
                                </div>
                                <select v-model="queueFilterType" class="filter-input" style="width:120px;">
                                    <option value="">Всі типи</option>
                                    <option value="movie">Фільми</option>
                                    <option value="tv">Серіали</option>
                                </select>
                                <select v-model="queueFilterYear" class="filter-input" style="width:120px;">
                                    <option value="">Всі роки</option>
                                    <option v-for="y in availableQueueYears" :key="y" :value="y">{{y}}</option>
                                </select>
                                <select v-model="queueFilterBalancer" class="filter-input" style="width:180px;">
                                    <option value="">Всі джерела</option>
                                    <option value="NOT_IN_DB">Немає в базі</option>
                                    <option value="NOT_FOUND">Не знайдено</option>
                                    <option v-for="b in balancerList" :key="b" :value="b">{{b}}</option>
                                </select>

                                <div style="display:flex; margin-left:auto; align-items:center;">
                                    <div style="font-size:13px; font-weight:600; color:var(--text-muted);">
                                        Знайдено: &nbsp;<span style="color:var(--accent);">{{ filteredQueue.length }}</span>&nbsp; з {{ queueData.length }}
                                    </div>
                                </div>
                            </div>

                            <div style="display:flex; gap:10px; margin-bottom: 15px; align-items:center;" v-if="selectedQueueItems.length > 0">
                                <span class="text-warn" style="font-weight:600; font-size:13px;">Виділено: {{ selectedQueueItems.length }}</span>
                                <button class="btn btn-success btn-sm" @click="startSelectedCsvCrawler" :disabled="schedStats && schedStats.isCrawlerRunning"><i class="fa-solid fa-play"></i> Обробка вибраних</button>
                                <button class="btn btn-danger btn-sm" @click="clearSelectedQueue"><i class="fa-solid fa-trash"></i> Видалити вибрані</button>
                            </div>

                            <div style="border-radius:var(--r-lg); overflow:hidden; border:1px solid var(--border);">
                                <table>
                                    <thead>
                                        <tr>
                                            <th style="width:40px; text-align:center;">
                                                <input type="checkbox" :checked="isAllQueueSelected" @change="toggleSelectAllQueue">
                                            </th>
                                            <th style="width:160px;">ID</th>
                                            <th>Назва / Оригінал</th>
                                            <th style="width:120px;">Тип / Епізоди</th>
                                            <th style="width:240px;">Джерела (в БД)</th>
                                            <th style="width:120px;">Оновлено</th>
                                            <th style="width:100px;">Дія</th>
                                        </tr>
                                    </thead>
                                    <tbody>
                                        <tr v-if="paginatedQueue.length === 0">
                                            <td colspan="7" style="text-align:center; padding:20px; color:var(--text-muted);">Черга порожня або нічого не знайдено за фільтрами.</td>
                                        </tr>
                                        <tr v-for="(item, index) in paginatedQueue" :key="item.tmdbId">
                                            <td style="text-align:center;">
                                                <input type="checkbox" :value="item.tmdbId" v-model="selectedQueueItems">
                                            </td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:6px;">
                                                    <div v-if="item.kinobazaId" style="display:flex; align-items:center;"><span class="badge-provider badge-kinobaza">Кінобаза</span> <strong style="color:var(--text); margin-left:6px; font-size:12px;">{{ item.kinobazaId }}</strong></div>
                                                    <div style="display:flex; align-items:center;"><span class="badge-provider badge-tmdb">TMDB</span> <a :href="`https://www.themoviedb.org/${getQueueType(item)}/${item.tmdbId}?language=uk-UA`" target="_blank" class="id-link" style="margin-left:6px;">{{ item.tmdbId }}</a></div>
                                                    <div v-if="item.imdbId" style="display:flex; align-items:center;"><span class="badge-provider badge-imdb">IMDb</span> <a :href="`https://www.imdb.com/title/${item.imdbId}/`" target="_blank" class="id-link" style="margin-left:6px;">{{ item.imdbId }}</a></div>
                                                </div>
                                            </td>
                                            <td>
                                                <strong style="color:var(--text); font-size:var(--text-base);">{{ item.titleUa }}</strong> <span style="color:var(--accent);">({{ item.year }})</span><br>
                                                <span style="color:var(--text-faint); font-size:var(--text-xs);">{{ item.titleEn }}</span>
                                            </td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:6px; align-items:flex-start;">
                                                    <div class="status-item" :class="getQueueType(item) === 'tv' ? 'type-tv' : 'type-movie'" style="min-width:110px; justify-content:center;">{{ getQueueType(item) === 'tv' ? 'Серіал' : 'Фільм' }}</div>
                                                    <tv-status v-if="getQueueType(item) === 'tv' && getQueueDbEntry(item)" :item="getQueueDbEntry(item)"></tv-status>
                                                </div>
                                            </td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:4px;">
                                                    <span v-if="!getQueueDbEntry(item)" class="status-item state-gray" style="justify-content:center; max-width: 100px;">Немає в базі</span>
                                                    <span v-else-if="Object.keys(getQueueDbEntry(item).balancers).filter(k => getQueueDbEntry(item).balancers[k] !== 'NOT_FOUND').length === 0" class="status-item state-yellow" style="justify-content:center; max-width: 100px;">Не знайдено</span>
                                                    <div v-else style="display:flex; flex-wrap:wrap; gap:6px; align-items:center;">
                                                        <img v-for="b in getFoundBalancers(item)" :key="b" :src="getProviderIconOnlyUrl(b)" :title="b" style="width:22px; height:22px; border-radius:4px; cursor:help; border:1px solid var(--border);">
                                                    </div>
                                                </div>
                                            </td>
                                            <td style="color:var(--text-muted); font-size:var(--text-xs);">
                                                <span v-if="item.lastScanAt">{{ new Date(item.lastScanAt).toLocaleString('uk-UA') }}</span>
                                                <span v-else>-</span>
                                            </td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:4px;">
                                                    <button class="btn btn-blue btn-sm" @click="rescanQueueItem(item)" :disabled="schedStats && schedStats.isCrawlerRunning" title="Повторно шукати на балансерах">
                                                        <i class="fa-solid fa-rotate"></i> Оновити
                                                    </button>
                                                </div>
                                            </td>
                                        </tr>
                                   </tbody>
                                </table>
                            </div>

                            <div style="display:flex; justify-content:space-between; align-items:center; margin-top:15px;">
                                <div>
                                    <span style="font-size:12px; color:var(--text-muted); margin-right:8px;">Показувати по:</span>
                                    <select v-model.number="queuePerPage" class="filter-input" style="width:70px; padding:4px;">
                                        <option value="20">20</option>
                                        <option value="50">50</option>
                                        <option value="100">100</option>
                                        <option value="500">500</option>
                                    </select>
                                </div>
                                <div style="display:flex; gap:10px; align-items:center;">
                                    <button class="btn btn-sm" @click="queueCurrentPage--" :disabled="queueCurrentPage <= 1"><i class="fa-solid fa-chevron-left"></i></button>
                                    <span style="font-size:13px; font-weight:600;">Сторінка {{ queueCurrentPage }} з {{ queueTotalPages }}</span>
                                    <button class="btn btn-sm" @click="queueCurrentPage++" :disabled="queueCurrentPage >= queueTotalPages"><i class="fa-solid fa-chevron-right"></i></button>
                                </div>
                            </div>
                        </div>

                        <div class="panel" :class="{active: activeTab === 'logs'}">
                            <div style="display:flex; flex-direction:column; gap:12px; margin-bottom:var(--sp-4);">
                                <div style="display:flex; gap:12px; align-items:center;">
                                    <button class="btn btn-sm" :class="isLogsPaused ? 'btn-success' : 'btn-danger'" @click="isLogsPaused = !isLogsPaused" style="flex-shrink:0;">
                                        <i class="fa-solid" :class="isLogsPaused ? 'fa-play' : 'fa-pause'" style="margin-right:4px;"></i>
                                        {{ isLogsPaused ? 'Відновити логи' : 'Зупинити логи' }}
                                    </button>
                                    <button class="btn btn-warn btn-sm" @click="clearLogs" style="flex-shrink:0;">Очистити лог</button>
                                </div>
                                <div class="filter-chips">
                                    <button class="chip" :class="{active: logFilter===''}" @click="logFilter=''">Усі події</button>
                                    <button class="chip" :class="{active: logFilter==='Tortuga'}" @click="logFilter='Tortuga'"><img src="https://tortuga.tw/favicon.ico" width="14" height="14"> Tortuga</button>
                                    <button class="chip" :class="{active: logFilter==='ASHDI'}" @click="logFilter='ASHDI'"><img src="https://ilovekino.online/favicon.ico" width="14" height="14" style="border-radius:2px;"> ASHDI</button>
                                    <button class="chip" :class="{active: logFilter==='Hdvbua'}" @click="logFilter='Hdvbua'"><img src="https://hdvbua.pro/favicon.png" width="14" height="14"> HDVBUA</button>
                                    <button class="chip" :class="{active: logFilter==='UAflix'}" @click="logFilter='UAflix'"><img src="https://uafix.net/favicon.ico" width="14" height="14"> UAflix</button>
                                    <button class="chip" :class="{active: logFilter==='MoviesTape'}" @click="logFilter='MoviesTape'"><img src="https://moviestape.lat/favicon.ico" width="14" height="14" style="border-radius:2px;"> MoviesTape</button>
                                    <button class="chip" :class="{active: logFilter==='DTube'}" @click="logFilter='DTube'"><img src="https://d.tube/favicon.svg" width="14" height="14" style="border-radius:2px;"> DTube</button>
                                    <button class="chip" :class="{active: logFilter==='Teleportal'}" @click="logFilter='Teleportal'"><img src="https://teleportal.ua/favicon.ico" width="14" height="14"> Teleportal</button>
                                    <button class="chip" :class="{active: logFilter==='1plus1'}" @click="logFilter='1plus1'"><img src="https://1plus1.video/static/img/favicon_48x48.ico" width="14" height="14"> 1plus1</button>
                                    <button class="chip" :class="{active: logFilter==='VidLink'}" @click="logFilter='VidLink'"><img src="https://icons.duckduckgo.com/ip3/vidlink.pro.ico" width="14" height="14"> VidLink</button>
                                    <button class="chip" :class="{active: logFilter==='Liveam'}" @click="logFilter='Liveam'"><img src="https://liveam.tv/redicon.ico" width="14" height="14"> Liveam</button>
                                    <button class="chip" :class="{active: logFilter==='Scheduler'}" @click="logFilter='Scheduler'"><i class="fa-solid fa-clock"></i> Планувальник</button>
                                    <button class="chip" :class="{active: logFilter==='Crawler'}" @click="logFilter='Crawler'"><i class="fa-solid fa-spider"></i> Кролер</button>
                                </div>
                            </div>
                            <div class="log-console" id="logConsole">
                                <div v-if="filteredLogs.length === 0" class="log-info">Логи порожні або не відповідають фільтру...</div>
                                <div v-for="(log, idx) in filteredLogs" :key="idx" :class="{'log-ok': log.includes('+') || log.includes('✅') || log.includes('🏁'), 'log-err': log.includes('❌') || log.includes('ПОМИЛКА') || log.includes('🛑') || log.includes('🔴'), 'log-warn': log.includes('🔍') || log.includes('⏱') || log.includes('⚠️') || log.includes('⏳')}"><span v-html="formatLog(log)"></span></div>
                            </div>
                        </div>

                        <div class="panel" :class="{active: activeTab === 'calendar'}">
                            <div class="settings-group">
                                <h3><i class="fa-solid fa-calendar-days" style="margin-right:8px;"></i> Календар серій</h3>
                                <p style="color:var(--text-muted); font-size:var(--text-sm); margin-bottom:15px;">Дата виходу оригіналу — з <a href="https://www.tvmaze.com" target="_blank" rel="noopener" style="color:var(--accent);">TVmaze</a> (CC BY-SA), а якщо серіалу там немає — з TMDb. Дат дубляжу там немає, тому «українською» — це коли harvester сам побачив серію на сайтах; точність — близько доби.</p>
                                <div style="display:flex; gap:10px; flex-wrap:wrap; align-items:center;">
                                    <div class="filter-chips">
                                        <span v-for="f in calFilters" :key="f.id" class="chip" :class="{active: calFilter === f.id}" @click="calFilter = f.id; calLimit = 100"><i :class="f.icon"></i> {{ f.label }} · {{ calCounts[f.id] }}</span>
                                    </div>
                                    <input type="text" v-model="calSearch" class="filter-input" placeholder="Назва серіалу" style="width:200px; padding-left:12px;">
                                    <button v-if="!calStatus.isRunning" class="btn btn-success" @click="runCalendar"><i class="fa-solid fa-rotate"></i> Оновити дати</button>
                                    <button v-else class="btn btn-danger" @click="stopCalendar"><i class="fa-solid fa-stop"></i> Стоп ({{ calStatus.done || 0 }}/{{ calStatus.total || 0 }})</button>
                                    <span class="tv-dim" style="font-size:12px;">Оновлено: {{ calStatus.lastRun ? new Date(calStatus.lastRun).toLocaleString('uk-UA') : 'ще ні' }}</span>
                                </div>
                                <p v-if="calStatus.error" class="text-warn" style="font-size:12px; margin-top:10px;">{{ calStatus.error }}</p>
                            </div>
                            <table v-if="calFiltered.length">
                                <thead><tr><th style="width:170px;">Оригінал</th><th>Серіал</th><th>Серія</th><th style="width:260px;">Українською</th></tr></thead>
                                <tbody>
                                    <tr v-for="r in calFiltered.slice(0, calLimit)" :key="r.tmdbId + '_' + r.s + '_' + r.e">
                                        <td>{{ calAir(r) }}</td>
                                        <td><a :href="r.tvMazeId > 0 ? 'https://www.tvmaze.com/shows/' + r.tvMazeId : 'https://www.themoviedb.org/tv/' + r.tmdbId" target="_blank" rel="noopener" style="color:var(--text); text-decoration:none; font-weight:600;">{{ r.title }}</a></td>
                                        <td><span class="tv-chip">S{{ r.s }}E{{ r.e }}</span> <span class="tv-dim">{{ r.name }}</span></td>
                                        <td>
                                            <span v-if="r.ua" class="status-item state-green"><i class="fa-solid fa-check"></i>{{ r.uaAt ? 'з ' + calDate(r.uaAt) : 'є' }}</span>
                                            <span v-else-if="r.sites === 'none'" class="status-item state-gray">серіалу немає на сайтах</span>
                                            <span v-else-if="r.sites === 'link'" class="status-item state-gray" title="Балансер віддає лише посилання на плеєр, без списку серій">список серій невідомий</span>
                                            <span v-else-if="r.aired" class="status-item state-yellow"><i class="fa-regular fa-clock"></i>ще немає</span>
                                            <span v-if="r.expected" class="tv-dim" style="font-size:12px;" title="За звичною затримкою дубляжу цього серіалу">орієнтовно {{ calDate(r.expected) }}</span>
                                        </td>
                                    </tr>
                                </tbody>
                            </table>
                            <p v-else style="color:var(--text-muted); font-size:var(--text-sm);">{{ calRows.length ? 'За цим фільтром серій немає.' : 'Календар порожній. Натисніть «Оновити дати» або зачекайте на щоденне оновлення.' }}</p>
                            <button v-if="calFiltered.length > calLimit" class="btn" style="margin-top:12px;" @click="calLimit += 100">Показати ще ({{ calFiltered.length - calLimit }})</button>
                        </div>

                        <div class="panel" :class="{active: activeTab === 'finder'}">
                            <div class="settings-group">
                                <h3><i class="fa-solid fa-magnifying-glass-location" style="margin-right:8px;"></i> Пошук сайтів з українським контентом</h3>
                                <p style="color:var(--text-muted); font-size:var(--text-sm); margin-bottom:15px;">Шукає сайти через вебпошук, для кожного визначає спосіб пошуку (IMDb, TMDB, назва, рік), балансер у плеєрі і чи плеєр віддає потік. У балансер сайт додається лише кнопкою «Додати».</p>
                                <div style="display:flex; gap:10px; flex-wrap:wrap; align-items:center;">
                                    <button class="btn btn-success" @click="runFinder" :disabled="finderStats && finderStats.isRunning" style="width:150px;"><i class="fa-solid fa-play" style="margin-right:4px;"></i> Шукати сайти</button>
                                    <button class="btn btn-danger" @click="stopFinder" :disabled="!finderStats || !finderStats.isRunning" style="width:130px;"><i class="fa-solid fa-stop" style="margin-right:4px;"></i> Стоп</button>
                                    <input type="text" v-model="finderDomain" class="filter-input" placeholder="або перевірити один сайт: site.tv" style="width:260px; padding-left:12px;" @keyup.enter="checkFinderDomain">
                                    <button class="btn" @click="checkFinderDomain" :disabled="finderChecking || !finderDomain"><i class="fa-solid" :class="finderChecking ? 'fa-spinner fa-spin' : 'fa-vial'"></i> Перевірити</button>
                                    <button class="btn" @click="finderShowSettings = !finderShowSettings"><i class="fa-solid fa-sliders"></i> Налаштування пошуку</button>
                                </div>
                                <div class="info-box" v-if="finderStats">
                                    <p><span>Стан:</span> <span :class="finderStats.isRunning ? 'text-warn' : 'text-ok'">{{ finderStats.isRunning ? (finderStats.stage + (finderStats.total ? ' ' + finderStats.done + '/' + finderStats.total : '') + (finderStats.current ? ': ' + finderStats.current : '')) : 'Очікує' }}</span></p>
                                    <p><span>Останній запуск:</span> <span style="color:var(--text)">{{ finderStats.lastRun ? new Date(finderStats.lastRun).toLocaleString('uk-UA') : 'Ще не запускався' }}</span></p>
                                    <p><span>Можна додати / потрібен екстрактор:</span> <span><span class="text-ok">{{ finderStats.canAdd }}</span> / <span class="text-warn">{{ finderStats.needsExtractor }}</span></span></p>
                                    <div v-if="finderStats.errors && finderStats.errors.length > 0">
                                        <ul class="updated-list" style="color:var(--err); background:rgba(239,68,68,0.15);"><li v-for="err in finderStats.errors">{{ err }}</li></ul>
                                    </div>
                                </div>
                            </div>

                            <div class="settings-group" v-if="finderShowSettings && finderSettings">
                                <h3><i class="fa-solid fa-sliders" style="margin-right:8px;"></i> Налаштування пошуку</h3>
                                <div style="display:flex; flex-direction:column; gap:10px; max-width:720px;">
                                    <label style="font-size:var(--text-sm);">Ключ Brave Search API (безкоштовний тариф на api-dashboard.search.brave.com). Без ключа використовується лише DuckDuckGo.</label>
                                    <input type="text" v-model="finderSettings.braveApiKey" class="filter-input" placeholder="BSA..." style="padding-left:12px;">
                                    <label style="font-size:var(--text-sm); display:flex; gap:8px; align-items:center;"><input type="checkbox" v-model="finderSettings.useDuckDuckGo"> DuckDuckGo (без ключа; з сервера іноді показує капчу)</label>
                                    <label style="font-size:var(--text-sm);">Запити, по одному в рядку. {title}, {orig}, {year} підставляються з тестових фільмів.</label>
                                    <textarea v-model="finderQueriesText" class="filter-input" rows="6" style="padding:8px 12px; font-family:inherit;"></textarea>
                                    <label style="font-size:var(--text-sm);">Не перевіряти домени (частина адреси, по одній у рядку):</label>
                                    <textarea v-model="finderExcludeText" class="filter-input" rows="3" style="padding:8px 12px; font-family:inherit;"></textarea>
                                    <div style="display:flex; gap:16px; flex-wrap:wrap; font-size:var(--text-sm); align-items:center;">
                                        <label>Сайтів за запуск <input type="number" v-model.number="finderSettings.maxCandidates" class="filter-input" style="width:80px; padding-left:8px;"></label>
                                        <label>Повторна перевірка через, днів <input type="number" v-model.number="finderSettings.recheckDays" class="filter-input" style="width:80px; padding-left:8px;"></label>
                                    </div>
                                    <div><button class="btn btn-primary" style="width:auto;" @click="saveFinderSettings"><i class="fa-solid fa-floppy-disk"></i> Зберегти</button></div>
                                </div>
                            </div>

                            <div style="display:flex; gap:8px; flex-wrap:wrap; margin-bottom:10px;">
                                <button class="chip" :class="{active: finderFilter==='actionable'}" @click="finderFilter='actionable'">Можна додати / потрібен екстрактор</button>
                                <button class="chip" :class="{active: finderFilter==='can_add'}" @click="finderFilter='can_add'">Можна додати</button>
                                <button class="chip" :class="{active: finderFilter==='needs_extractor'}" @click="finderFilter='needs_extractor'">Потрібен екстрактор</button>
                                <button class="chip" :class="{active: finderFilter==='all'}" @click="finderFilter='all'">Усі ({{ finderResults.length }})</button>
                                <button class="chip" :class="{active: finderFilter==='dismissed'}" @click="finderFilter='dismissed'">Приховані</button>
                            </div>
                            <div style="border-radius:var(--r-lg); overflow:hidden; border:1px solid var(--border);">
                                <table>
                                    <thead><tr><th>Сайт</th><th style="width:210px;">Спосіб пошуку</th><th style="width:260px;">Балансер / плеєр</th><th>Стан</th><th style="width:170px;">Дія</th></tr></thead>
                                    <tbody>
                                        <tr v-if="filteredFinder.length === 0"><td colspan="5" style="text-align:center; padding:20px; color:var(--text-muted);">Поки нічого. Натисніть «Шукати сайти» або перевірте сайт вручну.</td></tr>
                                        <tr v-for="c in filteredFinder" :key="c.domain">
                                            <td>
                                                <a :href="c.url || ('https://' + c.domain)" target="_blank" class="id-link"><strong>{{ c.domain }}</strong></a><br>
                                                <span style="color:var(--text-faint); font-size:var(--text-xs);">{{ c.engine || '?' }} · {{ c.isUkrainian ? 'укр' : 'не укр' }}<span v-if="c.protection !== 'none'"> · захист: {{ c.protection }}</span> · {{ c.origin }}</span>
                                                <div v-if="c.foundBy" style="color:var(--text-faint); font-size:var(--text-xs);" :title="c.foundBy">запит: {{ c.foundBy.length > 40 ? c.foundBy.substring(0, 40) + '…' : c.foundBy }}</div>
                                            </td>
                                            <td style="font-size:var(--text-xs);">
                                                <div><span :class="c.searchByImdb ? 'text-ok' : 'text-faint'">{{ c.searchByImdb ? '✔' : '✘' }} IMDb</span> · <span :class="c.searchByTmdb ? 'text-ok' : 'text-faint'">{{ c.searchByTmdb ? '✔' : '✘' }} TMDB</span></div>
                                                <div><span :class="c.searchByTitle ? 'text-ok' : 'text-faint'">{{ c.searchByTitle ? '✔' : '✘' }} назва</span> · <span :class="c.searchByOrigTitle ? 'text-ok' : 'text-faint'">{{ c.searchByOrigTitle ? '✔' : '✘' }} оригінал</span> · <span :class="c.yearOnPage ? 'text-ok' : 'text-faint'">{{ c.yearOnPage ? '✔' : '✘' }} рік</span></div>
                                                <a v-if="c.samplePage" :href="c.samplePage" target="_blank" class="id-link">сторінка-приклад</a>
                                            </td>
                                            <td style="font-size:var(--text-xs);">
                                                <div v-if="!c.players || c.players.length === 0" style="color:var(--text-faint);">—</div>
                                                <div v-for="p in c.players" :title="p.sampleUrl">
                                                    <strong :class="p.playable ? 'text-ok' : (p.configKey ? 'text-warn' : 'text-err')">{{ p.balancer }}</strong> <span style="color:var(--text-faint);">{{ p.host }}</span><br>
                                                    <span style="color:var(--text-muted);">{{ p.playNote }}</span>
                                                </div>
                                            </td>
                                            <td style="font-size:var(--text-xs);">
                                                <strong :class="finderStatusClass(c.status)">{{ finderStatusText(c.status) }}</strong><br>
                                                <span style="color:var(--text-muted);">{{ c.note }}</span><br>
                                                <span style="color:var(--text-faint);">{{ new Date(c.checkedAt).toLocaleString('uk-UA') }}</span>
                                                <details v-if="c.log && c.log.length"><summary style="cursor:pointer; color:var(--text-faint);">хід перевірки</summary><div v-for="l in c.log" style="color:var(--text-muted);">{{ l }}</div></details>
                                            </td>
                                            <td>
                                                <div style="display:flex; flex-direction:column; gap:6px;">
                                                    <button v-for="b in finderAddable(c)" class="btn btn-success" @click="addFinderSite(c, b)"><i class="fa-solid fa-plus"></i> Додати в {{ b }}</button>
                                                    <button v-if="c.status === 'needs_extractor' || c.status === 'no_player'" class="btn btn-blue" @click="createCustomFromFinder(c)" title="Відкрити форму свого балансера з даними цього сайту"><i class="fa-solid fa-puzzle-piece"></i> Створити балансер</button>
                                                    <button class="btn" @click="recheckFinder(c)" :disabled="finderChecking"><i class="fa-solid fa-rotate"></i> Перевірити знову</button>
                                                    <button class="btn" @click="dismissFinder(c, !c.dismissed)"><i class="fa-solid" :class="c.dismissed ? 'fa-eye' : 'fa-eye-slash'"></i> {{ c.dismissed ? 'Показати' : 'Приховати' }}</button>
                                                </div>
                                            </td>
                                        </tr>
                                    </tbody>
                                </table>
                            </div>
                        </div>

                        <div class="panel" :class="{active: activeTab === 'scheduler'}">

                            <div class="settings-group">
                                <h3><i class="fa-solid fa-list-check" style="margin-right:8px;"></i> Активні правила та задачі</h3>
                                <div class="info-box" style="margin-top:0;">
                                    <p><span><i class="fa-solid fa-clock"></i> Інтервал планувальника:</span> <span class="text-ok">Кожні 12 годин</span></p>
                                    <p><span><i class="fa-solid fa-tv"></i> Перевірка серіалів:</span> <span class="text-ok">Нові серії (якщо "Не завершено")</span></p>
                                    <p><span><i class="fa-solid fa-film"></i> Перевірка фільмів:</span> <span class="text-ok">Не знайдені (через 7 днів), оновлення (раз на 30 днів)</span></p>
                                    <p><span><i class="fa-solid fa-ban"></i> Блокування (RU/BY/CN):</span> <span class="text-err">Увімкнено (за країною та мовою)</span></p>
                                    <p><span><i class="fa-solid fa-shield-halved"></i> Захист UA контенту:</span> <span class="text-ok">Тільки локальні бази (без ру-балансерів)</span></p>
                                    <p><span><i class="fa-solid fa-database"></i> Резервне копіювання:</span> <span class="text-ok">Автоматично кожні 7 днів</span></p>
                                    <p><span><i class="fa-solid fa-broom"></i> Очищення логів:</span> <span class="text-ok">Автоматично кожні 7 днів</span></p>
                                </div>
                            </div>

                            <div class="settings-group">
                                <h3><i class="fa-solid fa-clock" style="margin-right:8px;"></i> Управління Планувальником</h3>
                                <p style="color:var(--text-muted); font-size:var(--text-sm); margin-bottom:15px;">Ручний старт перевірки бази на наявність нових серій та якості.</p>
                                <div style="display:flex; flex-direction:column; gap:10px;">
                                    <div style="display:flex; gap:10px;">
                                        <button class="btn btn-success" @click="runScheduler" :disabled="schedStats && schedStats.isSchedulerChecking" style="width:130px;">
                                            <i class="fa-solid fa-play" style="margin-right:4px;"></i> Старт
                                        </button>
                                        <button class="btn btn-danger" @click="stopScheduler" :disabled="!schedStats || !schedStats.isSchedulerChecking" style="width:130px;">
                                            <i class="fa-solid fa-stop" style="margin-right:4px;"></i> Стоп
                                        </button>
                                    </div>
                                </div>
                                <div class="info-box" v-if="schedStats">
                                    <p><span>Стан:</span> <span :class="schedStats.isSchedulerChecking ? 'text-warn' : 'text-ok'">{{ schedStats.isSchedulerChecking ? 'Оновлення в процесі...' : 'Очікує' }}</span></p>
                                    <p><span>Останній запуск:</span> <span style="color:var(--text)">{{ schedStats.lastSchedulerRun ? new Date(schedStats.lastSchedulerRun).toLocaleString('uk-UA') : 'Ще не запускався' }}</span></p>
                                    <p><span>Оновлено релізів:</span> <span class="text-ok">{{ schedStats.schedulerUpdatedCount }}</span></p>
                                    <p><span>Помилок:</span> <span :class="schedStats.schedulerErrors > 0 ? 'text-err' : 'text-ok'">{{ schedStats.schedulerErrors }}</span></p>
                                    <p v-if="schedStats.memTotalMb > 0"><span>Пам'ять сервера:</span> <span :class="schedStats.memFreeMb < 300 ? 'text-err' : (schedStats.memFreeMb < 500 ? 'text-warn' : 'text-ok')">вільно {{ schedStats.memFreeMb }} з {{ schedStats.memTotalMb }} МБ (модуль ~{{ schedStats.moduleMb }} МБ)</span></p>
                                    <p><span>Фонова задача зараз:</span> <span :class="schedStats.currentJob ? 'text-warn' : 'text-ok'">{{ schedStats.currentJob || 'немає' }}</span></p>
                                    <p v-if="schedStats.cooldowns && Object.keys(schedStats.cooldowns).length > 0"><span>Сайти на паузі (обмежили запити):</span> <span class="text-warn">{{ Object.entries(schedStats.cooldowns).map(([h, t]) => h + ' до ' + new Date(t).toLocaleTimeString('uk-UA', {hour:'2-digit', minute:'2-digit'})).join(', ') }}</span></p>

                                    <div v-if="schedStats.schedulerErrorDetails && schedStats.schedulerErrorDetails.length > 0">
                                        <div style="font-size:12px; font-weight:600; margin-top:5px; color:var(--err);">Описи помилок:</div>
                                        <ul class="updated-list" style="color:var(--err); background:rgba(239,68,68,0.15);"><li v-for="err in schedStats.schedulerErrorDetails">{{ err }}</li></ul>
                                    </div>

                                    <div v-if="schedStats.schedulerUpdatedItems && schedStats.schedulerUpdatedItems.length > 0">
                                        <div style="font-size:12px; font-weight:600; margin-top:10px; color:var(--text-faint);">Список оновлених:</div>
                                        <ul class="updated-list"><li v-for="item in schedStats.schedulerUpdatedItems">{{ item }}</li></ul>
                                    </div>
                                </div>
                            </div>
                            <div class="settings-group">
                                <h3><i class="fa-solid fa-spider" style="margin-right:8px;"></i> Загальний парсинг TMDb (Без фільтрації мови)</h3>
                                <div style="display:flex; flex-direction:column; gap:10px;">
                                    <div style="display:flex; gap:10px; flex-wrap:wrap;">
                                        <input type="number" v-model="manualYear" class="filter-input" placeholder="Рік" style="width:100px; padding-left:12px;">
                                        <select v-model="manualType" class="filter-input" style="width:120px;"><option value="movie">Фільми</option><option value="tv">Серіали</option></select>
                                    </div>
                                    <div style="display:flex; gap:10px; align-items:center;">
                                        <button class="btn btn-success" @click="startCrawler" :disabled="schedStats && schedStats.isCrawlerRunning" style="width:130px;">
                                            <i class="fa-solid fa-play" style="margin-right:4px;"></i> Старт TMDb
                                        </button>
                                        <button class="btn btn-danger" @click="stopCrawler" :disabled="!schedStats || !schedStats.isCrawlerRunning" style="width:130px;">
                                            <i class="fa-solid fa-stop" style="margin-right:4px;"></i> Стоп TMDb
                                        </button>
                                        <span v-if="schedStats && schedStats.isCrawlerRunning" class="text-warn" style="margin-left:10px;">
                                            <i class="fa-solid fa-spinner fa-spin"></i> Сканування в процесі...
                                        </span>
                                    </div>
                                </div>
                                <div class="info-box" v-if="schedStats">
                                    <p><span>Стан:</span> <span :class="schedStats.isCrawlerRunning ? 'text-warn' : 'text-ok'">{{ schedStats.isCrawlerRunning ? 'Сканування в процесі...' : 'Очікує' }}</span></p>
                                    <p><span>Додано/Оновлено:</span> <span class="text-ok">{{ schedStats.crawlerAddedCount }}</span></p>
                                    <p><span>Помилок:</span> <span :class="schedStats.crawlerErrors > 0 ? 'text-err' : 'text-ok'">{{ schedStats.crawlerErrors }}</span></p>

                                    <div v-if="schedStats.crawlerErrorDetails && schedStats.crawlerErrorDetails.length > 0">
                                        <div style="font-size:12px; font-weight:600; margin-top:5px; color:var(--err);">Описи помилок:</div>
                                        <ul class="updated-list" style="color:var(--err); background:rgba(239,68,68,0.15);"><li v-for="err in schedStats.crawlerErrorDetails">{{ err }}</li></ul>
                                    </div>

                                    <div v-if="schedStats.crawlerAddedItems && schedStats.crawlerAddedItems.length > 0">
                                        <div style="font-size:12px; font-weight:600; margin-top:10px; color:var(--text-faint);">Додані релізи:</div>
                                        <ul class="updated-list"><li v-for="item in schedStats.crawlerAddedItems">{{ item }}</li></ul>
                                    </div>
                                </div>
                            </div>
                            <div class="settings-group">
                                <h3><i class="fa-solid fa-database" style="margin-right:8px;"></i> Резервування бази даних</h3>
                                <div style="display:flex; gap:10px;">
                                    <button class="btn btn-blue" @click="runBackup" style="padding-left:16px; padding-right:16px;">
                                        <i class="fa-solid fa-download" style="margin-right:6px;"></i> Створити копію
                                    </button>
                                    <button class="btn btn-danger" @click="restoreBackup" style="padding-left:16px; padding-right:16px;">
                                        <i class="fa-solid fa-upload" style="margin-right:6px;"></i> Відновити з копії
                                    </button>
                                </div>
                                <div class="info-box" v-if="schedStats">
                                    <p><span>Остання копія:</span> <span style="color:var(--text)">{{ schedStats.lastBackupRun ? new Date(schedStats.lastBackupRun).toLocaleString('uk-UA') : 'Немає даних' }}</span></p>
                                </div>
                            </div>
                        </div>

                        <div class="panel" :class="{active: activeTab === 'settings'}" style="max-width:1050px;">
                            <div style="display:flex; justify-content:space-between; align-items:center; margin-bottom:16px; padding:0 8px;">
                                <h2 style="font-size:var(--text-lg); margin:0;">Джерела та перевірка</h2>
                                <div style="display:flex; gap:8px;">
                                    <button class="btn btn-blue" @click="checkAllSites">
                                        <i class="fa-solid fa-rotate-right" style="margin-right:4px;"></i> Перевірити всі
                                    </button>
                                    <button class="btn btn-success" @click="saveSettings">
                                        <i class="fa-solid fa-floppy-disk" style="margin-right:4px;"></i> Зберегти налаштування
                                    </button>
                                </div>
                            </div>

                            <div class="settings-subtabs">
                                <button :class="{'active-world': activeSettingTab === 'world'}" @click="activeSettingTab = 'world'">
                                    <i class="fa-solid fa-globe"></i> Світовий контент
                                </button>
                                <button :class="{'active-ua': activeSettingTab === 'ua'}" @click="activeSettingTab = 'ua'">
                                    <i class="fa-solid fa-certificate"></i> Виготовлено в Україні
                                </button>
                                <button :class="{'active-anime': activeSettingTab === 'anime'}" @click="activeSettingTab = 'anime'">
                                    <i class="fa-solid fa-torii-gate"></i> Аніме Спеціалізація
                                </button>
                                <button :class="{'active-uakino': activeSettingTab === 'uakino'}" @click="activeSettingTab = 'uakino'">
                                    <i class="fa-solid fa-wand-magic-sparkles"></i> UAkinoTV (Авто)
                                </button>
                                <button :class="{'active-custom': activeSettingTab === 'custom'}" @click="activeSettingTab = 'custom'">
                                    <i class="fa-solid fa-puzzle-piece"></i> Свої балансери
                                </button>
                            </div>

                            <div v-if="activeSettingTab === 'world'" class="settings-frame-area">
                                <div v-for="(sites, balancer) in settingsData" :key="balancer" v-if="getBalancerCategory(balancer) === 'world' && balancer !== 'UAkinoTV'" class="settings-group" style="background:var(--surface); border:1px solid var(--border);">
                                    <div style="display:flex; justify-content:space-between; align-items:center; border-bottom:1px solid var(--border); padding-bottom:8px; margin-bottom:12px;">
                                        <h3 style="margin:0;"><span v-html="getProviderIcon(balancer)"></span> {{ balancer }}</h3>
                                        <label style="display:flex; align-items:center; gap:8px; cursor:pointer; font-size:12px; font-weight:600; color:var(--text);">
                                            Використовувати балансер
                                            <span class="toggle-switch">
                                                <input type="checkbox" v-model="settingsData[balancer]['enable_balancer']">
                                                <span class="toggle-slider"></span>
                                            </span>
                                        </label>
                                    </div>
                                    <div style="display:grid; grid-template-columns:1fr; gap:var(--sp-2);" :style="{ opacity: settingsData[balancer]['enable_balancer'] ? '1' : '0.4', pointerEvents: settingsData[balancer]['enable_balancer'] ? 'auto' : 'none' }">
                                        <div v-for="(isActive, siteUrl) in sites" :key="siteUrl" v-if="siteUrl !== 'enable_balancer'">
                                          <div style="display:flex; align-items:center; gap:8px;">
                                            <label class="checkbox-label" style="display:flex; align-items:center; gap:8px; cursor:pointer; flex:1; min-width:0;">
                                                <input type="checkbox" v-model="settingsData[balancer][siteUrl]">
                                                <span>{{ siteUrl }}</span>
                                                <span v-if="domainSummary(siteUrl)" class="domain-summary">{{ domainSummary(siteUrl) }}</span>
                                            </label>
                                            <button class="status-icon-btn" @click.prevent="toggleDomains(siteUrl)" title="Адреса та дзеркала">
                                                <i class="fa-solid fa-link" :style="{ color: openDomains[siteUrl] ? 'var(--accent)' : 'var(--text-muted)', fontSize: '15px' }"></i>
                                            </button>
                                            <button class="status-icon-btn" @click.prevent="checkUrl(balancer, siteUrl)" title="Перевірити доступність">
                                                <i v-if="urlStatuses[balancer + '_' + siteUrl] === 'pending'" class="fa-solid fa-spinner fa-spin status-pending" style="color:var(--warn); font-size: 16px;"></i>
                                                <i v-else-if="urlStatuses[balancer + '_' + siteUrl] === 'ok'" class="fa-solid fa-circle-check" style="color:var(--ok); font-size: 16px;"></i>
                                                <i v-else-if="urlStatuses[balancer + '_' + siteUrl] === 'error'" class="fa-solid fa-circle-xmark" style="color:var(--err); font-size: 16px;"></i>
                                                <i v-else class="fa-regular fa-square" style="color:var(--text-muted); font-size: 16px;"></i>
                                            </button>
                                          </div>
                                          <site-domains v-if="openDomains[siteUrl] && domainsData[siteUrl]" :site="siteUrl" :addr="domainsData[siteUrl]"></site-domains>
                                        </div>
                                    </div>
                                </div>
                                <div class="settings-group" style="background:var(--surface); border:1px solid var(--border);">
                                    <h3 style="color:var(--accent);"><i class="fa-solid fa-flask"></i> Тестові релізи (Світ)</h3>
                                    <table style="width:100%; border:none; background:transparent;">
                                        <thead><tr><th style="padding:4px; background:transparent;">Назва</th><th style="padding:4px; background:transparent;">Оригінал</th><th style="padding:4px; background:transparent; width:70px;">Рік</th><th style="padding:4px; background:transparent; width:90px;">TMDB</th><th style="padding:4px; background:transparent; width:90px;">IMDb</th><th style="padding:4px; background:transparent; width:90px;">Тип</th><th style="padding:4px; background:transparent; width:100px;">Сайт (домен)</th><th style="padding:4px; background:transparent;"></th></tr></thead>
                                        <tbody>
                                            <tr v-for="(test, i) in testTitles" :key="'worldtest'+i" v-if="test.category === 'world'">
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.title" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.orig" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="number" v-model.number="test.year" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="number" v-model.number="test.tmdb" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.imdb" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><select :value="test.isTv ? 'true' : 'false'" @input="test.isTv = $event.target.value === 'true'" class="test-input"><option value="false">Фільм</option><option value="true">Серіал</option></select></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.targetSite" class="test-input" placeholder="Всі"></td>
                                                <td style="padding:2px; text-align:center; background:transparent;"><button class="btn btn-danger btn-sm" @click="testTitles.splice(i, 1)" style="padding:4px 8px;"><i class="fa-solid fa-xmark"></i></button></td>
                                            </tr>
                                        </tbody>
                                    </table>
                                    <div style="display:flex; gap:10px; margin-top:10px;">
                                        <button class="btn btn-blue btn-sm" @click="testTitles.push({title:'', orig:'', year:2024, tmdb:0, isTv:false, imdb:'', category:'world', targetSite:''})"><i class="fa-solid fa-plus"></i> Додати тест</button>
                                        <button class="btn btn-success" @click="saveTestTitles">
                                            <i class="fa-solid fa-floppy-disk" style="margin-right:4px;"></i> Зберегти тести
                                        </button>
                                    </div>
                                </div>
                            </div>

                            <div v-if="activeSettingTab === 'ua'" class="settings-frame-area">
                                <div v-for="(sites, balancer) in settingsData" :key="'ua-' + balancer" v-if="getBalancerCategory(balancer) === 'ua' && balancer !== 'UAkinoTV'" class="settings-group" style="background:var(--surface); border:1px solid var(--border);">
                                    <div style="display:flex; justify-content:space-between; align-items:center; border-bottom:1px solid var(--border); padding-bottom:8px; margin-bottom:12px;">
                                        <h3 style="margin:0;"><span v-html="getProviderIcon(balancer)"></span> {{ balancer }}</h3>
                                        <label style="display:flex; align-items:center; gap:8px; cursor:pointer; font-size:12px; font-weight:600; color:var(--text);">
                                            Використовувати балансер
                                            <span class="toggle-switch">
                                                <input type="checkbox" v-model="settingsData[balancer]['enable_balancer']">
                                                <span class="toggle-slider"></span>
                                            </span>
                                        </label>
                                    </div>
                                    <div style="display:grid; grid-template-columns:1fr; gap:var(--sp-2);" :style="{ opacity: settingsData[balancer]['enable_balancer'] ? '1' : '0.4', pointerEvents: settingsData[balancer]['enable_balancer'] ? 'auto' : 'none' }">
                                        <div v-for="(isActive, siteUrl) in sites" :key="siteUrl" v-if="siteUrl !== 'enable_balancer'">
                                          <div style="display:flex; align-items:center; gap:8px;">
                                            <label class="checkbox-label" style="display:flex; align-items:center; gap:8px; cursor:pointer; flex:1; min-width:0;">
                                                <input type="checkbox" v-model="settingsData[balancer][siteUrl]">
                                                <span>{{ siteUrl }}</span>
                                                <span v-if="domainSummary(siteUrl)" class="domain-summary">{{ domainSummary(siteUrl) }}</span>
                                            </label>
                                            <button class="status-icon-btn" @click.prevent="toggleDomains(siteUrl)" title="Адреса та дзеркала">
                                                <i class="fa-solid fa-link" :style="{ color: openDomains[siteUrl] ? 'var(--accent)' : 'var(--text-muted)', fontSize: '15px' }"></i>
                                            </button>
                                            <button class="status-icon-btn" @click.prevent="checkUrl(balancer, siteUrl)" title="Перевірити доступність">
                                                <i v-if="urlStatuses[balancer + '_' + siteUrl] === 'pending'" class="fa-solid fa-spinner fa-spin status-pending" style="color:var(--warn); font-size: 16px;"></i>
                                                <i v-else-if="urlStatuses[balancer + '_' + siteUrl] === 'ok'" class="fa-solid fa-circle-check" style="color:var(--ok); font-size: 16px;"></i>
                                                <i v-else-if="urlStatuses[balancer + '_' + siteUrl] === 'error'" class="fa-solid fa-circle-xmark" style="color:var(--err); font-size: 16px;"></i>
                                                <i v-else class="fa-regular fa-square" style="color:var(--text-muted); font-size: 16px;"></i>
                                            </button>
                                          </div>
                                          <site-domains v-if="openDomains[siteUrl] && domainsData[siteUrl]" :site="siteUrl" :addr="domainsData[siteUrl]"></site-domains>
                                        </div>
                                    </div>
                                </div>
                                <div class="settings-group" style="background:var(--surface); border:1px solid var(--border);">
                                    <h3 style="color:#eab308;"><i class="fa-solid fa-flask"></i> Тестові релізи (Україна)</h3>
                                    <table style="width:100%; border:none; background:transparent;">
                                        <thead>
                                            <tr>
                                                <th style="padding:4px; background:transparent;">Назва</th>
                                                <th style="padding:4px; background:transparent; width:70px;">Рік</th>
                                                <th style="padding:4px; background:transparent; width:90px;">TMDB</th>
                                                <th style="padding:4px; background:transparent; width:90px;">IMDb</th>
                                                <th style="padding:4px; background:transparent; width:90px;">Тип</th>
                                                <th style="padding:4px; background:transparent; width:100px;">Сайт (домен)</th>
                                                <th style="padding:4px; background:transparent;"></th>
                                            </tr>
                                        </thead>
                                        <tbody>
                                            <tr v-for="(test, i) in testTitles" :key="'uatest'+i" v-if="test.category === 'ua'">
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.title" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="number" v-model.number="test.year" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="number" v-model.number="test.tmdb" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.imdb" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><select :value="test.isTv ? 'true' : 'false'" @input="test.isTv = $event.target.value === 'true'" class="test-input"><option value="false">Фільм</option><option value="true">Серіал</option></select></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.targetSite" class="test-input" placeholder="Всі"></td>
                                                <td style="padding:2px; text-align:center; background:transparent;"><button class="btn btn-danger btn-sm" @click="testTitles.splice(i, 1)" style="padding:4px 8px;"><i class="fa-solid fa-xmark"></i></button></td>
                                            </tr>
                                        </tbody>
                                    </table>
                                    <div style="display:flex; gap:10px; margin-top:10px;">
                                        <button class="btn btn-blue btn-sm" @click="testTitles.push({title:'', orig:'', year:2024, tmdb:0, isTv:false, imdb:'', category:'ua', targetSite:''})"><i class="fa-solid fa-plus"></i> Додати тест</button>
                                        <button class="btn btn-success" @click="saveTestTitles">
                                            <i class="fa-solid fa-floppy-disk" style="margin-right:4px;"></i> Зберегти тести
                                        </button>
                                    </div>
                                </div>
                            </div>

                            <div v-if="activeSettingTab === 'anime'" class="settings-frame-area">
                                <div v-for="(sites, balancer) in settingsData" :key="'anime-' + balancer" v-if="getBalancerCategory(balancer) === 'anime' && balancer !== 'UAkinoTV'" class="settings-group" style="background:var(--surface); border:1px solid var(--border);">
                                    <div style="display:flex; justify-content:space-between; align-items:center; border-bottom:1px solid var(--border); padding-bottom:8px; margin-bottom:12px;">
                                        <h3 style="margin:0;"><span v-html="getProviderIcon(balancer)"></span> {{ balancer }}</h3>
                                        <label style="display:flex; align-items:center; gap:8px; cursor:pointer; font-size:12px; font-weight:600; color:var(--text);">
                                            Використовувати балансер
                                            <span class="toggle-switch">
                                                <input type="checkbox" v-model="settingsData[balancer]['enable_balancer']">
                                                <span class="toggle-slider"></span>
                                            </span>
                                        </label>
                                    </div>
                                    <div style="display:grid; grid-template-columns:1fr; gap:var(--sp-2);" :style="{ opacity: settingsData[balancer]['enable_balancer'] ? '1' : '0.4', pointerEvents: settingsData[balancer]['enable_balancer'] ? 'auto' : 'none' }">
                                        <div v-for="(isActive, siteUrl) in sites" :key="siteUrl" v-if="siteUrl !== 'enable_balancer'">
                                          <div style="display:flex; align-items:center; gap:8px;">
                                            <label class="checkbox-label" style="display:flex; align-items:center; gap:8px; cursor:pointer; flex:1; min-width:0;">
                                                <input type="checkbox" v-model="settingsData[balancer][siteUrl]">
                                                <span>{{ siteUrl }}</span>
                                                <span v-if="domainSummary(siteUrl)" class="domain-summary">{{ domainSummary(siteUrl) }}</span>
                                            </label>
                                            <button class="status-icon-btn" @click.prevent="toggleDomains(siteUrl)" title="Адреса та дзеркала">
                                                <i class="fa-solid fa-link" :style="{ color: openDomains[siteUrl] ? 'var(--accent)' : 'var(--text-muted)', fontSize: '15px' }"></i>
                                            </button>
                                            <button class="status-icon-btn" @click.prevent="checkUrl(balancer, siteUrl)" title="Перевірити доступність">
                                                <i v-if="urlStatuses[balancer + '_' + siteUrl] === 'pending'" class="fa-solid fa-spinner fa-spin status-pending" style="color:var(--warn); font-size: 16px;"></i>
                                                <i v-else-if="urlStatuses[balancer + '_' + siteUrl] === 'ok'" class="fa-solid fa-circle-check" style="color:var(--ok); font-size: 16px;"></i>
                                                <i v-else-if="urlStatuses[balancer + '_' + siteUrl] === 'error'" class="fa-solid fa-circle-xmark" style="color:var(--err); font-size: 16px;"></i>
                                                <i v-else class="fa-regular fa-square" style="color:var(--text-muted); font-size: 16px;"></i>
                                            </button>
                                          </div>
                                          <site-domains v-if="openDomains[siteUrl] && domainsData[siteUrl]" :site="siteUrl" :addr="domainsData[siteUrl]"></site-domains>
                                        </div>
                                    </div>
                                </div>
                                <div class="settings-group" style="background:var(--surface); border:1px solid var(--border);">
                                    <h3 style="color:#ef4444;"><i class="fa-solid fa-flask"></i> Тестові релізи (Аніме)</h3>
                                    <table style="width:100%; border:none; background:transparent;">
                                        <thead><tr><th style="padding:4px; background:transparent;">Назва</th><th style="padding:4px; background:transparent;">Оригінал</th><th style="padding:4px; background:transparent; width:70px;">Рік</th><th style="padding:4px; background:transparent; width:90px;">TMDB</th><th style="padding:4px; background:transparent; width:90px;">IMDb</th><th style="padding:4px; background:transparent; width:90px;">Тип</th><th style="padding:4px; background:transparent; width:100px;">Сайт (домен)</th><th style="padding:4px; background:transparent;"></th></tr></thead>
                                        <tbody>
                                            <tr v-for="(test, i) in testTitles" :key="'animetest'+i" v-if="test.category === 'anime'">
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.title" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.orig" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="number" v-model.number="test.year" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="number" v-model.number="test.tmdb" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.imdb" class="test-input"></td>
                                                <td style="padding:2px; background:transparent;"><select :value="test.isTv ? 'true' : 'false'" @input="test.isTv = $event.target.value === 'true'" class="test-input"><option value="false">Фільм</option><option value="true">Серіал</option></select></td>
                                                <td style="padding:2px; background:transparent;"><input type="text" v-model="test.targetSite" class="test-input" placeholder="Всі"></td>
                                                <td style="padding:2px; text-align:center; background:transparent;"><button class="btn btn-danger btn-sm" @click="testTitles.splice(i, 1)" style="padding:4px 8px;"><i class="fa-solid fa-xmark"></i></button></td>
                                            </tr>
                                        </tbody>
                                    </table>
                                    <div style="display:flex; gap:10px; margin-top:10px;">
                                        <button class="btn btn-blue btn-sm" @click="testTitles.push({title:'', orig:'', year:2024, tmdb:0, isTv:true, imdb:'', category:'anime', targetSite:''})"><i class="fa-solid fa-plus"></i> Додати тест</button>
                                        <button class="btn btn-success" @click="saveTestTitles">
                                            <i class="fa-solid fa-floppy-disk" style="margin-right:4px;"></i> Зберегти тести
                                        </button>
                                    </div>
                                </div>
                            </div>


                            <div v-if="activeSettingTab === 'custom'" class="settings-frame-area">
                                <div class="settings-group" style="background:var(--surface); border:1px solid #22c55e;">
                                    <div style="display:flex; justify-content:space-between; align-items:center; border-bottom:1px solid var(--border); padding-bottom:8px; margin-bottom:12px;">
                                        <h3 style="margin:0; color:#22c55e;"><i class="fa-solid fa-puzzle-piece" style="margin-right:8px;"></i> Свої балансери</h3>
                                        <button class="btn btn-success" @click="newCustom()" v-if="!customForm"><i class="fa-solid fa-plus"></i> Додати балансер</button>
                                    </div>
                                    <p style="font-size:13px; color:var(--text-muted); line-height:1.5; margin-top:0;">
                                        Балансер без змін у коді: сайт, на якому фільм шукається пошуком, а на сторінці фільму є плеєр PlayerJS (<code>file:</code> в iframe, як у ashdi, hdvbua, zetvideo) або пряме посилання .m3u8/.mp4.
                                        Після збереження балансер одразу з'являється в Lampa (<code>kmm_назва</code>) і в розділі, який ви оберете (Світ / Україна / Аніме), де його сайти вмикаються, перевіряються й отримують дзеркала, як у вбудованих.
                                        Плеєри з шифруванням (Tortuga), джерела з API і плеєри за Cloudflare так не додати — для них потрібен окремий екстрактор у коді.
                                    </p>
                                    <div v-if="!customForm">
                                        <div v-if="customBalancers.length === 0" style="color:var(--text-faint); font-size:13px;">Поки що немає жодного.</div>
                                        <table v-else style="width:100%;">
                                            <thead><tr><th>Назва</th><th>Розділ</th><th>Сайти</th><th>Пошук</th><th>Плеєр</th><th></th></tr></thead>
                                            <tbody>
                                                <tr v-for="b in customBalancers" :key="b.name">
                                                    <td><span v-html="getProviderIcon(b.name)"></span> <strong>{{ b.displayName }}</strong><br><span style="color:var(--text-faint); font-size:11px;">kmm_{{ b.name.toLowerCase() }}</span></td>
                                                    <td>{{ ({world:'Світ', ua:'Україна', anime:'Аніме'})[b.category] }}</td>
                                                    <td style="font-size:12px;">{{ b.sites.join(', ') }}</td>
                                                    <td style="font-size:12px;">{{ ({dle_post:'DLE (POST)', dle_get:'DLE (GET)', url:'шаблон'})[b.searchMode] }}<span v-if="b.searchByImdb"> · IMDb</span><span v-if="b.searchByTitle"> · назва</span></td>
                                                    <td style="font-size:12px;">{{ b.playerMode === 'page' ? 'на сторінці' : (b.playerHost || 'будь-який iframe') }}</td>
                                                    <td style="white-space:nowrap;">
                                                        <button class="btn btn-blue btn-sm" @click="editCustom(b)"><i class="fa-solid fa-pen"></i></button>
                                                        <button class="btn btn-danger btn-sm" @click="deleteCustom(b)"><i class="fa-solid fa-trash"></i></button>
                                                    </td>
                                                </tr>
                                            </tbody>
                                        </table>
                                    </div>

                                    <div v-if="customForm">
                                        <h4 style="margin:4px 0 12px;">{{ customOriginal ? 'Зміна балансера ' + customOriginal : 'Новий балансер' }}</h4>
                                        <div class="cb-grid">
                                            <div class="cb-field"><label>Назва (латиницею)</label><input class="test-input" v-model="customForm.name" placeholder="MoonAnime"><div class="hint">Ключ у конфігу і базі. У Lampa: kmm_{{ (customForm.name || 'назва').toLowerCase() }}</div></div>
                                            <div class="cb-field"><label>Назва для показу</label><input class="test-input" v-model="customForm.displayName" placeholder="Moon Anime"></div>
                                            <div class="cb-field"><label>Розділ</label><select class="test-input" v-model="customForm.category"><option value="world">Світовий контент</option><option value="ua">Виготовлено в Україні</option><option value="anime">Аніме</option></select><div class="hint">Для яких фільмів шукати й у якій вкладці показувати сайти.</div></div>
                                            <div class="cb-field"><label>Іконка (адреса)</label><input class="test-input" v-model="customForm.icon" placeholder="порожньо — favicon першого сайту"></div>
                                        </div>
                                        <div class="cb-field" style="margin-top:12px;"><label>Сайти (по одному в рядку)</label><textarea class="test-input" rows="3" v-model="customSitesText" placeholder="newsite.tv"></textarea></div>

                                        <h4 style="margin:16px 0 8px;">Пошук на сайті</h4>
                                        <div class="cb-grid">
                                            <div class="cb-field"><label>Спосіб пошуку</label><select class="test-input" v-model="customForm.searchMode"><option value="dle_post">DLE: index.php?do=search (POST)</option><option value="dle_get">DLE: index.php?do=search (GET)</option><option value="url">Свій шаблон адреси</option></select></div>
                                            <div class="cb-field" v-if="customForm.searchMode === 'url'"><label>Шаблон адреси пошуку</label><input class="test-input" v-model="customForm.searchUrl" placeholder="{domain}/search?q={query}"><div class="hint">{domain}, {query}, {year}, {imdb}, {tmdb}</div></div>
                                            <div class="cb-field"><label>Чим шукати</label>
                                                <label class="checkbox-label" style="display:flex; gap:6px; align-items:center; font-weight:400;"><input type="checkbox" v-model="customForm.searchByImdb"> за IMDb (tt…)</label>
                                                <label class="checkbox-label" style="display:flex; gap:6px; align-items:center; font-weight:400;"><input type="checkbox" v-model="customForm.searchByTitle"> за назвою (оригінальна, українська, з роком)</label>
                                            </div>
                                            <div class="cb-field"><label>Сторінка — той фільм, якщо</label><select class="test-input" v-model="customForm.matchRule"><option value="imdb_or_title">збігся IMDb або назва (за IMDb — лише IMDb)</option><option value="title_and_year">збіглися назва і рік</option><option value="any">будь-який збіг: TMDB, IMDb або назва</option></select></div>
                                        </div>
                                        <div class="cb-field" style="margin-top:12px;"><label>Regex посилання в результатах пошуку (необов'язково)</label><input class="test-input" v-model="customForm.resultLinkRegex" placeholder="порожньо — картки DLE; інакше група 1 — адреса, група 2 — назва"></div>

                                        <h4 style="margin:16px 0 8px;">Плеєр</h4>
                                        <div class="cb-grid">
                                            <div class="cb-field"><label>Де відео</label><select class="test-input" v-model="customForm.playerMode"><option value="iframe_playerjs">в iframe плеєра (PlayerJS file:)</option><option value="page">на самій сторінці фільму</option></select></div>
                                            <div class="cb-field" v-if="customForm.playerMode !== 'page'"><label>Адреса плеєра містить</label><input class="test-input" v-model="customForm.playerHost" placeholder="напр. moonanime.art"><div class="hint">Порожньо — будь-який iframe, крім трейлерів.</div></div>
                                            <div class="cb-field"><label>Referer для відтворення</label><input class="test-input" v-model="customForm.referer" placeholder="порожньо — адреса плеєра"></div>
                                        </div>

                                        <div v-if="customErrors.length" style="margin-top:12px; color:var(--err); font-size:13px;"><div v-for="e in customErrors">• {{ e }}</div></div>

                                        <div style="display:flex; gap:10px; margin-top:16px;">
                                            <button class="btn btn-success" @click="saveCustom"><i class="fa-solid fa-floppy-disk"></i> Зберегти</button>
                                            <button class="btn" @click="customForm = null; customTestResult = null;"><i class="fa-solid fa-xmark"></i> Скасувати</button>
                                        </div>

                                        <h4 style="margin:20px 0 8px;">Перевірити на одному фільмі (у базу не пишеться)</h4>
                                        <div class="cb-grid">
                                            <div class="cb-field"><label>Сайт</label><select class="test-input" v-model="customTest.domain"><option v-for="s in customSitesList" :value="s">{{ s }}</option></select></div>
                                            <div class="cb-field"><label>Назва</label><input class="test-input" v-model="customTest.title" placeholder="Венздей"></div>
                                            <div class="cb-field"><label>Оригінальна назва</label><input class="test-input" v-model="customTest.orig" placeholder="Wednesday"></div>
                                            <div class="cb-field"><label>Рік</label><input class="test-input" type="number" v-model.number="customTest.year"></div>
                                            <div class="cb-field"><label>IMDb</label><input class="test-input" v-model="customTest.imdb" placeholder="tt13443470"></div>
                                            <div class="cb-field"><label>TMDB</label><input class="test-input" v-model="customTest.tmdb" placeholder="119051"></div>
                                            <div class="cb-field"><label>Тип</label><select class="test-input" v-model="customTest.isTv"><option :value="false">Фільм</option><option :value="true">Серіал</option></select></div>
                                        </div>
                                        <button class="btn btn-blue" style="margin-top:10px;" @click="testCustom" :disabled="customTesting"><i class="fa-solid" :class="customTesting ? 'fa-spinner fa-spin' : 'fa-flask'"></i> Перевірити</button>
                                        <div v-if="customTestResult" style="margin-top:10px;">
                                            <div v-if="customTestResult.errors" style="color:var(--err); font-size:13px;"><div v-for="e in customTestResult.errors">• {{ e }}</div></div>
                                            <div v-else>
                                                <strong :class="customTestResult.found ? 'text-ok' : 'text-err'">{{ customTestResult.found ? '✅ Знайдено' : '❌ Не знайдено' }}</strong>
                                                <div v-if="customTestResult.page" style="font-size:12px;">Сторінка: <a :href="customTestResult.page" target="_blank" class="id-link">{{ customTestResult.page }}</a></div>
                                                <div v-if="customTestResult.iframe" style="font-size:12px;">Плеєр: {{ customTestResult.iframe }}</div>
                                                <div class="cb-trace" style="margin-top:6px;"><div v-for="l in customTestResult.trace">{{ l }}</div><div v-if="customTestResult.data" style="margin-top:6px; color:var(--text-muted);">Дані: {{ customTestResult.data }}</div></div>
                                            </div>
                                        </div>
                                    </div>
                                </div>
                            </div>

                            <div v-if="activeSettingTab === 'uakino'" class="settings-frame-area">
                                <div class="settings-group" style="background:var(--surface); border:1px solid #a855f7;">
                                    <div style="display:flex; justify-content:space-between; align-items:center; border-bottom:1px solid var(--border); padding-bottom:8px; margin-bottom:12px;">
                                        <h3 style="margin:0; color:#a855f7;"><i class="fa-solid fa-wand-magic-sparkles" style="margin-right:8px;"></i> UAkinoTV (Агрегатор)</h3>
                                        <label style="display:flex; align-items:center; gap:8px; cursor:pointer; font-size:12px; font-weight:600; color:var(--text);">
                                            Увімкнути агрегатор
                                            <span class="toggle-switch">
                                                <input type="checkbox" v-model="settingsData['UAkinoTV']['enable_balancer']">
                                                <span class="toggle-slider"></span>
                                            </span>
                                        </label>
                                    </div>
                                    <p style="font-size: 13px; color: var(--text-muted); margin-bottom: 15px; line-height: 1.5;">
                                        Цей балансер автоматично збирає всі доступні джерела контенту та видає їх під одним спільним меню з іконкою «Оновити». Це дозволяє користувачеві в один клік змінити проблемне джерело.
                                    </p>
                                    <div :style="{ opacity: settingsData['UAkinoTV']['enable_balancer'] ? '1' : '0.4', pointerEvents: settingsData['UAkinoTV']['enable_balancer'] ? 'auto' : 'none' }">

                                        <label style="display:flex; align-items:center; gap:8px; cursor:pointer; font-size:13px; font-weight:600; color:#ef4444; margin-bottom: 20px; background: rgba(239,68,68,0.1); padding: 10px; border-radius: 8px;">
                                            <span class="toggle-switch">
                                                <input type="checkbox" v-model="settingsData['UAkinoTV']['hide_others']">
                                                <span class="toggle-slider"></span>
                                            </span>
                                            Вимкнути інші балансери в Лампі (Залишити ТІЛЬКИ вкладку UAkinoTV)
                                        </label>

                                        <div style="font-size: 12px; font-weight: 600; color: var(--text-muted); margin-bottom: 10px;">ДОЗВОЛЕНІ ДЖЕРЕЛА ДЛЯ АГРЕГАЦІЇ:</div>
                                        <div style="display:grid; grid-template-columns:repeat(auto-fill, minmax(180px, 1fr)); gap:10px;">
                                            <label v-for="b in balancerList" :key="b" class="checkbox-label" style="display:flex; align-items:center; gap:8px; cursor:pointer; background: var(--surface-2); padding: 8px 12px; border-radius: 6px; border: 1px solid var(--border);">
                                                <input type="checkbox" v-model="settingsData['UAkinoTV']['allow_' + b]">
                                                <span v-html="getProviderIcon(b)"></span> {{ b }}
                                            </label>
                                        </div>
                                    </div>
                                </div>
                            </div>

                        </div>
                    </main>

                    <div v-if="showDeleteModal" class="modal-overlay" @click.self="closeModal">
                        <div class="modal">
                            <div class="modal-header">
                                <h3><i class="fa-solid fa-trash-can" style="margin-right:8px;"></i>Очищення бази</h3>
                                <button class="modal-close" @click="closeModal">
                                    <i class="fa-solid fa-xmark"></i>
                                </button>
                            </div>
                            <div class="modal-body">
                                <button class="btn btn-danger" @click="clearDb" style="width:100%; padding:10px; justify-content:flex-start;">
                                    <i class="fa-solid fa-bomb" style="margin-right:6px;"></i> Видалити повністю ВСЕ
                                </button>
                                <hr class="modal-divider">
                                <button class="btn btn-warn" @click="clearAllBalancers" style="width:100%; padding:10px; justify-content:flex-start;">
                                    <i class="fa-solid fa-broom" style="margin-right:6px;"></i> Очистити кеш УСІХ балансерів
                                </button>
                                <div style="display:flex; flex-direction:column; gap:8px; margin-top:5px; background:var(--surface-2); padding:12px; border-radius:var(--r-md); border:1px solid var(--border);">
                                    <div style="font-size: 12px; font-weight: 600; color: var(--text-muted);">Вибіркове видалення:</div>
                                    <select v-model="targetBalancer" class="test-input" style="width:100%; box-sizing: border-box; max-width: none;">
                                        <option v-for="b in balancerList" :key="b" :value="b">{{b}}</option>
                                    </select>
                                    <div style="display:flex; gap:8px; margin-top:4px; width: 100%; box-sizing: border-box;">
                                        <button class="btn btn-warn" style="flex:1;" @click="clearSpecificBalancer">Очистити кеш</button>
                                        <button class="btn btn-danger" style="flex:1;" @click="deleteSpecificBalancerFull">Видалити все</button>
                                    </div>
                                    <p style="font-size:11px; color:var(--text-muted); text-align:center; margin-top:5px; line-height: 1.4;">
                                        <b>Очистити кеш</b>: видаляє плейлисти, але зберігає посилання.<br>
                                        <b>Видалити все</b>: змусить екстрактор шукати заново по сайтах.
                                    </p>
                                </div>
                            </div>
                        </div>
                    </div>

                    <div v-if="showUpdateModal" class="modal-overlay" @click.self="closeUpdateModal">
                        <div class="modal">
                            <div class="modal-header">
                                <h3><i class="fa-solid fa-rotate-right" style="margin-right:8px;"></i>Оновлення бази</h3>
                                <button class="modal-close" @click="closeUpdateModal">
                                    <i class="fa-solid fa-xmark"></i>
                                </button>
                            </div>
                            <div class="modal-body">
                                <button class="btn btn-blue" @click="updateAllDb" style="width:100%; padding:10px; justify-content:flex-start;">
                                    <i class="fa-solid fa-rotate" style="margin-right:6px;"></i> Перевірити всі балансери
                                </button>
                                <hr class="modal-divider">
                                <div style="display:flex; flex-direction:column; gap:8px; margin-top:5px; background:var(--surface-2); padding:12px; border-radius:var(--r-md); border:1px solid var(--border);">
                                    <div style="font-size: 12px; font-weight: 600; color: var(--text-muted);">Вибіркове оновлення (фоновий пошук):</div>
                                    <select v-model="targetUpdateBalancer" class="test-input" style="width:100%; box-sizing: border-box; max-width: none;">
                                        <option v-for="b in balancerList" :key="b" :value="b">{{b}}</option>
                                    </select>
                                    <button class="btn btn-blue" style="width: 100%; margin-top:4px;" @click="updateSpecificBalancer">Оновити вибраний</button>
                                </div>
                                <hr class="modal-divider">
                                <div style="display:flex; flex-direction:column; gap:8px; margin-top:5px; background:var(--surface-2); padding:12px; border-radius:var(--r-md); border:1px solid var(--border);">
                                    <div style="font-size: 12px; font-weight: 600; color: var(--text-muted);">Корисні інструменти:</div>
                                    <button class="btn btn-warn" style="width: 100%;" @click="recalcEpisodes">
                                        <i class="fa-solid fa-calculator" style="margin-right:6px;"></i> Перерахувати всі завантажені серії
                                    </button>
                                    <button class="btn btn-blue" style="width: 100%;" @click="refreshTvInfo('missing')" title="Статус, сезони й серії з TMDb для серіалів, які ще не перевіряли. Сайти не опитуються.">
                                        <i class="fa-solid fa-tv" style="margin-right:6px;"></i> Дані серіалів з TMDb (лише неперевірені)
                                    </button>
                                    <button class="btn btn-blue" style="width: 100%;" @click="refreshTvInfo('all')" title="Статус, сезони й серії з TMDb для всіх серіалів. Сайти не опитуються.">
                                        <i class="fa-solid fa-tv" style="margin-right:6px;"></i> Дані серіалів з TMDb (усі)
                                    </button>
                                </div>
                            </div>
                        </div>
                    </div>


                    <div v-if="showBalancerModal" class="modal-overlay" @click.self="showBalancerModal = false">
                        <div class="modal" style="max-width:860px;">
                            <div class="modal-header">
                                <h3><i class="fa-solid fa-layer-group" style="margin-right:8px;"></i>Дані за балансерами</h3>
                                <button class="modal-close" @click="showBalancerModal = false">
                                    <i class="fa-solid fa-xmark"></i>
                                </button>
                            </div>
                            <div class="modal-body" style="max-height:75vh; overflow:auto;">
                                <div v-if="balancerJob" style="display:flex; align-items:center; gap:8px; background:var(--surface-2); border:1px solid var(--border); border-radius:var(--r-md); padding:8px 12px; font-size:12px;">
                                    <i class="fa-solid fa-spinner fa-spin" style="color:var(--warn);"></i>
                                    <span style="flex:1;">Зараз виконується: <b>{{ balancerJob }}</b></span>
                                    <button class="btn btn-danger btn-sm" @click="stopBalancerJob"><i class="fa-solid fa-stop"></i> Зупинити</button>
                                </div>
                                <p style="font-size:11px; color:var(--text-muted); margin:0; line-height:1.5;">
                                    <b>Оновити знайдені</b> — повторний пошук там, де балансер уже щось знайшов (нові посилання, нові серії); якщо сайт зараз не відповідає, старі дані лишаються.
                                    <b>Шукати ненайдені</b> — ще раз шукає записи з позначкою «не знайдено».
                                    <b>Очистити «не знайдено»</b> — знімає позначки, і картка шукатиме заново, коли її відкриють.
                                    <b>Видалити все</b> — прибирає всі дані балансера (плейлисти, позначки, посилання).
                                    Оновлення йде у фоні по одному запису, хід видно в «Логах».
                                </p>
                                <table style="font-size:12px;">
                                    <thead><tr><th>Балансер</th><th style="width:80px; text-align:right;">Знайдено</th><th style="width:90px; text-align:right;">Не знайдено</th><th style="width:330px;">Дії</th></tr></thead>
                                    <tbody>
                                        <tr v-for="b in balancerStats" :key="'bs-' + b.name">
                                            <td>
                                                <span v-html="getProviderIcon(b.name)"></span> <b>{{ b.name }}</b>
                                                <span style="color:var(--text-faint); font-size:11px;"> · {{ b.category === 'anime' ? 'аніме' : (b.category === 'ua' ? 'UA' : 'світ') }}</span>
                                                <span v-if="!b.enabled" style="color:var(--text-faint); font-size:11px;"> · вимкнено</span>
                                            </td>
                                            <td style="text-align:right; color:var(--ok); font-weight:600;">{{ b.found }}</td>
                                            <td style="text-align:right; color:var(--text-muted);">{{ b.notFound }}</td>
                                            <td>
                                                <div style="display:flex; flex-wrap:wrap; gap:4px;">
                                                    <button class="btn btn-blue btn-sm" :disabled="!b.found || !b.enabled || !!balancerJob" @click="balancerUpdate(b, 'found')" title="Повторний пошук для знайдених записів"><i class="fa-solid fa-rotate"></i> Оновити знайдені</button>
                                                    <button class="btn btn-blue btn-sm" :disabled="!b.notFound || !b.enabled || !!balancerJob" @click="balancerUpdate(b, 'not_found')" title="Ще раз шукати записи з позначкою «не знайдено»"><i class="fa-solid fa-magnifying-glass"></i> Шукати ненайдені</button>
                                                    <button class="btn btn-warn btn-sm" :disabled="!b.notFound" @click="balancerClear(b, 'not_found')" title="Зняти позначки «не знайдено»"><i class="fa-solid fa-broom"></i> Очистити «не знайдено»</button>
                                                    <button class="btn btn-danger btn-sm" :disabled="!b.found && !b.notFound" @click="balancerClear(b, 'all')" title="Видалити всі дані балансера"><i class="fa-solid fa-trash"></i> Видалити все</button>
                                                </div>
                                            </td>
                                        </tr>
                                    </tbody>
                                </table>
                            </div>
                        </div>
                    </div>
                </div>
                <script>
                    // Зведення про серіал для колонки «Статус / Епізоди» і фільтрів.
                    // JSON бази в camelCase, нулі й порожні значення сервер не надсилає.
                    function tvSummary(item) {
                        let raw = item.tmdbStatus || '';
                        let st = item.status || '';
                        let state, label, cls, icon;
                        if (raw === 'Returning Series' || (!raw && /не завершено|returning/i.test(st))) { state = 'running'; label = 'Триває'; cls = 'state-green'; icon = 'fa-solid fa-circle-play'; }
                        else if (raw === 'In Production') { state = 'running'; label = 'Знімається'; cls = 'state-yellow'; icon = 'fa-solid fa-clapperboard'; }
                        else if (raw === 'Planned') { state = 'running'; label = 'Анонсовано'; cls = 'state-yellow'; icon = 'fa-regular fa-clock'; }
                        else if (raw === 'Pilot') { state = 'running'; label = 'Пілот'; cls = 'state-yellow'; icon = 'fa-regular fa-clock'; }
                        else if (raw === 'Ended' || (!raw && /^завершено|ended/i.test(st))) { state = 'ended'; label = 'Завершено'; cls = 'state-blue'; icon = 'fa-solid fa-flag-checkered'; }
                        else if (raw === 'Canceled' || (!raw && /скасован|canceled/i.test(st))) { state = 'canceled'; label = 'Скасовано'; cls = 'state-red'; icon = 'fa-solid fa-ban'; }
                        else if (/видалено/i.test(st)) { state = 'unknown'; label = 'Немає в TMDb'; cls = 'state-gray'; icon = 'fa-solid fa-triangle-exclamation'; }
                        else { state = 'unknown'; label = 'Не перевірено'; cls = 'state-gray'; icon = 'fa-regular fa-circle-question'; }

                        let map = item.seasonEpisodes || {};
                        let seasonList = Object.keys(map).map(k => ({ num: +k, count: map[k] })).filter(x => x.num > 0).sort((a, b) => a.num - b.num);
                        let seasons = item.tmdbTotalSeasons || seasonList.length || 0;
                        let episodes = item.tmdbTotalEpisodes || 0;
                        let lastS = item.lastAiredSeason || 0, lastE = item.lastAiredEpisode || 0;
                        let nextS = item.nextSeason || 0, nextE = item.nextEpisode || 0;
                        let nextDate = item.nextEpisodeDate ? new Date(item.nextEpisodeDate) : null;
                        if (nextDate && nextDate < new Date(Date.now() - 86400000)) nextDate = null;
                        let nextSeason = item.nextSeasonNumber || 0;
                        let nextSeasonDate = item.nextSeasonDate ? new Date(item.nextSeasonDate) : null;
                        // Якщо наступна серія відкриває новий сезон, а дату сезону TMDb не дав, беремо дату серії.
                        if (nextSeason && !nextSeasonDate && nextS === nextSeason && nextE === 1 && nextDate) nextSeasonDate = nextDate;
                        if (!nextSeason && nextS > lastS && nextE === 1 && nextDate) { nextSeason = nextS; nextSeasonDate = nextDate; }
                        return { state, label, cls, icon, seasons, episodes, seasonList, lastS, lastE, lastDate: item.lastAiredDate ? new Date(item.lastAiredDate) : null,
                                 nextS, nextE, nextDate, nextSeason, nextSeasonDate };
                    }
                    function tvPlural(n, one, few, many) {
                        let m10 = n % 10, m100 = n % 100;
                        if (m10 === 1 && m100 !== 11) return one;
                        if (m10 >= 2 && m10 <= 4 && (m100 < 12 || m100 > 14)) return few;
                        return many;
                    }
                    Vue.component('tv-status', {
                        props: ['item'],
                        data() { return { open: false }; },
                        computed: {
                            t() { return tvSummary(this.item); },
                            hasDetails() { return !!(this.t.seasons || this.t.lastS || this.t.nextSeason); }
                        },
                        methods: {
                            plural: tvPlural,
                            date(d) { return d ? d.toLocaleDateString('uk-UA', { day: '2-digit', month: '2-digit', year: 'numeric' }) : ''; }
                        },
                        template: `
                            <div class="tv-card">
                                <span class="status-item tv-toggle" :class="t.cls" style="min-width:110px;" @click="hasDetails && (open = !open)" :title="hasDetails ? (open ? 'Сховати подробиці' : 'Показати сезони, серії й дати') : ''">
                                    <i :class="t.icon"></i>{{ t.label }}
                                    <i v-if="hasDetails" class="fa-solid tv-caret" :class="open ? 'fa-chevron-up' : 'fa-chevron-down'" style="margin-left:auto;"></i>
                                </span>
                                <template v-if="open">
                                    <div class="tv-line" v-if="t.seasons">
                                        <i class="fa-solid fa-layer-group"></i>
                                        <span><b>{{ t.seasons }}</b> {{ plural(t.seasons, 'сезон', 'сезони', 'сезонів') }}<template v-if="t.episodes"> · <b>{{ t.episodes }}</b> {{ plural(t.episodes, 'серія', 'серії', 'серій') }}</template></span>
                                    </div>
                                    <div class="tv-seasons" v-if="t.seasonList.length">
                                        <span v-for="s in t.seasonList" :key="s.num" class="tv-chip" :title="'Сезон ' + s.num + ': ' + s.count + ' ' + plural(s.count, 'серія', 'серії', 'серій')">S{{ s.num }}·{{ s.count }}</span>
                                    </div>
                                    <div class="tv-line" v-if="t.lastS">
                                        <i class="fa-solid fa-clock-rotate-left"></i>
                                        <span>Остання: <b>S{{ t.lastS }}E{{ t.lastE }}</b> <span class="tv-dim" v-if="t.lastDate">{{ date(t.lastDate) }}</span></span>
                                    </div>
                                    <div class="tv-line" v-if="t.nextS && t.nextE && t.nextDate && t.nextS !== t.nextSeason">
                                        <i class="fa-regular fa-calendar"></i>
                                        <span>Наступна серія: <b>S{{ t.nextS }}E{{ t.nextE }}</b> <span class="tv-dim">{{ date(t.nextDate) }}</span></span>
                                    </div>
                                    <div class="tv-line tv-ok" v-if="t.state === 'running' && t.nextSeason">
                                        <i class="fa-regular fa-calendar-plus"></i>
                                        <span>Сезон {{ t.nextSeason }}: <b v-if="t.nextSeasonDate">{{ date(t.nextSeasonDate) }}</b><template v-else>дата ще невідома</template></span>
                                    </div>
                                </template>
                            </div>`
                    });
                    Vue.component('site-domains', {
                        props: ['site', 'addr'],
                        data() { return { newMirror: '', statuses: {} }; },
                        methods: {
                            addMirror() {
                                let v = (this.newMirror || '').trim();
                                if (!v) return;
                                if (!this.addr.mirrors) this.$set(this.addr, 'mirrors', []);
                                this.addr.mirrors.push(v);
                                this.newMirror = '';
                            },
                            removeMirror(i) { this.addr.mirrors.splice(i, 1); },
                            makeMain(i) {
                                let m = this.addr.mirrors[i];
                                this.addr.mirrors.splice(i, 1, this.addr.main);
                                this.addr.main = m;
                            },
                            resetMain() { this.addr.main = 'https://' + this.site.replace(/^https?:\/\//i, '').replace(/\/+$/, ''); },
                            async check(url) {
                                if (!url) return;
                                this.$set(this.statuses, url, { state: 'pending' });
                                let fd = new FormData(); fd.append('url', url);
                                try {
                                    let res = await fetch('/harvester/api/domains/check', { method: 'POST', body: fd });
                                    let d = await res.json();
                                    let text = d.success ? ((d.status ? 'HTTP ' + d.status + ', ' : '') + d.ms + ' мс') : (d.error || 'не відповідає');
                                    this.$set(this.statuses, url, { state: d.success ? 'ok' : 'error', text: text });
                                } catch (e) {
                                    this.$set(this.statuses, url, { state: 'error', text: 'помилка запиту' });
                                }
                            },
                            st(url) { return this.statuses[url] || {}; }
                        },
                        template: `
                            <div class="domains-box">
                                <div class="domains-row">
                                    <span class="domains-label">Основна</span>
                                    <input type="text" v-model="addr.main" class="test-input" placeholder="https://домен">
                                    <button class="status-icon-btn" @click.prevent="check(addr.main)" title="Перевірити, чи відповідає"><i class="fa-solid fa-signal"></i></button>
                                    <button class="status-icon-btn" @click.prevent="resetMain" title="Повернути типову адресу"><i class="fa-solid fa-rotate-left"></i></button>
                                    <span class="domains-status" :class="st(addr.main).state">{{ st(addr.main).state === 'pending' ? '…' : (st(addr.main).text || '') }}</span>
                                </div>
                                <div class="domains-row" v-for="(m, i) in addr.mirrors" :key="i">
                                    <span class="domains-label">Дзеркало {{ i + 1 }}</span>
                                    <input type="text" v-model="addr.mirrors[i]" class="test-input" placeholder="https://дзеркало">
                                    <button class="status-icon-btn" @click.prevent="check(m)" title="Перевірити, чи відповідає"><i class="fa-solid fa-signal"></i></button>
                                    <button class="status-icon-btn" @click.prevent="makeMain(i)" title="Зробити основною"><i class="fa-solid fa-arrow-up"></i></button>
                                    <button class="status-icon-btn" @click.prevent="removeMirror(i)" title="Видалити дзеркало"><i class="fa-solid fa-xmark" style="color:var(--err)"></i></button>
                                    <span class="domains-status" :class="st(m).state">{{ st(m).state === 'pending' ? '…' : (st(m).text || '') }}</span>
                                </div>
                                <div class="domains-row">
                                    <span class="domains-label"></span>
                                    <input type="text" v-model="newMirror" class="test-input" placeholder="Нове дзеркало, напр. uaserials.pro" @keyup.enter="addMirror">
                                    <button class="btn btn-blue btn-sm" @click.prevent="addMirror" style="white-space:nowrap;"><i class="fa-solid fa-plus"></i> Дзеркало</button>
                                </div>
                                <div class="domains-hint">Пошук іде на основну адресу; якщо вона не відповідає, по черзі пробуються дзеркала. Зміни застосовуються після «Зберегти налаштування».</div>
                            </div>`
                    });
                    new Vue({
                        el: '#app',
                        data: {
                            activeTab: 'db',
                            calRows: [],
                            calStatus: {},
                            calFilter: 'wait',
                            calSearch: '',
                            calLimit: 100,
                            calFilters: [
                                { id: 'wait', label: 'Чекають на дубляж', icon: 'fa-regular fa-clock' },
                                { id: 'soon', label: 'Скоро виходять', icon: 'fa-regular fa-calendar' },
                                { id: 'ua', label: 'Вже українською', icon: 'fa-solid fa-check' }
                            ],
                            finderStats: null,
                            finderResults: [],
                            finderSettings: null,
                            finderQueriesText: '',
                            finderExcludeText: '',
                            finderShowSettings: false,
                            finderDomain: '',
                            finderChecking: false,
                            finderFilter: 'actionable',
                            activeSettingTab: 'world',
                            logFilter: '',
                            isLogsPaused: false,
                            dbData: [],
                            settingsData: {},
                            testTitles: [],
                            logs: [],
                            schedStats: null,
                            kbStats: null,
                            autoRefreshTimer: null,
                            manualYear: new Date().getFullYear(),
                            manualType: 'movie',
                            manualBalancer: '',
                            csvFile: null,
                            csvType: 'auto',
                            queueData: [],

                            // Filters and Pagination
                            searchQuery: '',
                            dbFilterYear: '',
                            dbFilterBalancer: '',
                            dbFilterKind: '',
                            dbPerPage: 50,
                            dbCurrentPage: 1,

                            queueSearchQuery: '',
                            queueFilterType: '',
                            queueFilterYear: '',
                            queueFilterBalancer: '',
                            queuePerPage: 50,
                            queueCurrentPage: 1,

                            selectedQueueItems: [],

                            showDeleteModal: false,
                            showUpdateModal: false,
                            showBalancerModal: false,
                            balancerStats: [],
                            balancerJob: null,
                            balancerTimer: null,
                            targetBalancer: 'Tortuga',
                            targetUpdateBalancer: 'Tortuga',
                            urlStatuses: {},
                            domainsData: {},
                            openDomains: {},
                            balancerList: ['Tortuga', 'ASHDI', 'Hdvbua', 'UAflix', 'MoviesTape', 'Teleportal', '1plus1', 'VidLink', 'Liveam', 'DTube'],
                            customBalancers: [],
                            customForm: null,
                            customOriginal: '',
                            customSitesText: '',
                            customErrors: [],
                            customTest: { domain: '', title: '', orig: '', year: new Date().getFullYear(), imdb: '', tmdb: '', isTv: false },
                            customTestResult: null,
                            customTesting: false
                        },
                        computed: {
                            calFound() { let q = this.calSearch.trim().toLowerCase(); return q ? this.calRows.filter(r => (r.title || '').toLowerCase().includes(q)) : this.calRows; },
                            calCounts() { let c = {}; for (let f of this.calFilters) c[f.id] = this.calFound.filter(r => this.calMatch(r, f.id)).length; return c; },
                            calFiltered() {
                                let dir = this.calFilter === 'soon' ? 1 : -1;
                                return this.calFound.filter(r => this.calMatch(r, this.calFilter)).sort((a, b) => dir * (a.sort - b.sort) || a.e - b.e);
                            },
                            customSitesList() {
                                return (this.customSitesText || '').split(/[\n,]+/).map(x => x.trim()).filter(x => x);
                            },
                            filteredFinder() {
                                const order = { can_add: 0, needs_extractor: 1, no_player: 2, known: 3, not_ukrainian: 4, unreachable: 5, error: 6 };
                                let list = this.finderResults.filter(c => {
                                    if (this.finderFilter === 'dismissed') return c.dismissed;
                                    if (c.dismissed) return false;
                                    if (this.finderFilter === 'actionable') return c.status === 'can_add' || c.status === 'needs_extractor';
                                    if (this.finderFilter === 'all') return true;
                                    return c.status === this.finderFilter;
                                });
                                return list.sort((a, b) => (order[a.status] ?? 9) - (order[b.status] ?? 9) || a.domain.localeCompare(b.domain));
                            },
                            dbLookup() {
                                let map = {};
                                for (let i = 0; i < this.dbData.length; i++) {
                                    let d = this.dbData[i];
                                    map[d.type.toLowerCase() + '_' + d.tmdbId] = d;
                                }
                                return map;
                            },
                            availableDbYears() {
                                let years = this.dbData.map(item => item.year).filter(y => y > 0);
                                return [...new Set(years)].sort((a, b) => b - a);
                            },
                            availableQueueYears() {
                                let years = this.queueData.map(item => item.year).filter(y => y > 0);
                                return [...new Set(years)].sort((a, b) => b - a);
                            },
                            filteredDb() {
                                let q = this.searchQuery.toLowerCase();
                                let y = this.dbFilterYear;
                                let b = this.dbFilterBalancer;
                                return this.dbData.filter(item => {
                                    let matchSearch = !q || (item.titleUa && item.titleUa.toLowerCase().includes(q)) ||
                                                      (item.originalTitle && item.originalTitle.toLowerCase().includes(q)) ||
                                                      (item.tmdbId && item.tmdbId.toString().includes(q)) ||
                                                      (item.imdbId && item.imdbId.toString().includes(q));
                                    if (!matchSearch) return false;
                                    let matchYear = !y || item.year == y;
                                    if (!matchYear) return false;
                                    let matchBalancer = !b || (item.balancers && item.balancers[b] && item.balancers[b] !== 'NOT_FOUND');
                                    if (!matchBalancer) return false;
                                    return this.matchKind(item);
                                });
                            },
                            paginatedDb() {
                                let start = (this.dbCurrentPage - 1) * this.dbPerPage;
                                return this.filteredDb.slice(start, start + this.dbPerPage);
                            },
                            dbTotalPages() {
                                return Math.ceil(this.filteredDb.length / this.dbPerPage) || 1;
                            },
                            filteredLogs() { if (!this.logFilter) return this.logs; return this.logs.filter(l => l.toLowerCase().includes(this.logFilter.toLowerCase())); },
                            queueStats() {
                                let stats = { found: 0, movies: 0, moviesFound: 0, tv: 0, tvFound: 0 };
                                for(let i=0; i<this.queueData.length; i++) {
                                    let item = this.queueData[i];
                                    let type = this.getQueueType(item);
                                    let dbEntry = this.dbLookup[type + '_' + item.tmdbId];
                                    let isFound = dbEntry && Object.keys(dbEntry.balancers).some(k => dbEntry.balancers[k] !== 'NOT_FOUND');

                                    if (type === 'movie') {
                                        stats.movies++;
                                        if (isFound) stats.moviesFound++;
                                    } else {
                                        stats.tv++;
                                        if (isFound) stats.tvFound++;
                                    }
                                    if (isFound) stats.found++;
                                }
                                return stats;
                            },
                            filteredQueue() {
                                let q = this.queueSearchQuery.toLowerCase();
                                let fType = this.queueFilterType;
                                let fYear = this.queueFilterYear;
                               let fBal = this.queueFilterBalancer;

                                return this.queueData.filter(item => {
                                    let matchSearch = !q || (item.titleUa && item.titleUa.toLowerCase().includes(q)) ||
                                                      (item.titleEn && item.titleEn.toLowerCase().includes(q)) ||
                                                      (item.tmdbId && item.tmdbId.toString().includes(q)) ||
                                                      (item.imdbId && item.imdbId.toString().includes(q)) ||
                                                      (item.kinobazaId && item.kinobazaId.toString().includes(q));
                                    if (!matchSearch) return false;

                                    let type = this.getQueueType(item);
                                    if (fType && type !== fType) return false;

                                    if (fYear && item.year != fYear) return false;

                                    if (fBal) {
                                        let dbEntry = this.dbLookup[type + '_' + item.tmdbId];
                                        if (fBal === 'NOT_IN_DB') {
                                            if (dbEntry && Object.keys(dbEntry.balancers).some(k => dbEntry.balancers[k] !== 'NOT_FOUND')) return false;
                                        } else if (fBal === 'NOT_FOUND') {
                                            if (!dbEntry || Object.keys(dbEntry.balancers).filter(k => dbEntry.balancers[k] !== 'NOT_FOUND').length > 0) return false;
                                        } else {
                                            if (!dbEntry || !dbEntry.balancers[fBal] || dbEntry.balancers[fBal] === 'NOT_FOUND') return false;
                                        }
                                    }

                                    return true;
                                });
                            },
                            paginatedQueue() {
                                let start = (this.queueCurrentPage - 1) * this.queuePerPage;
                                return this.filteredQueue.slice(start, start + this.queuePerPage);
                            },
                            queueTotalPages() {
                                return Math.ceil(this.filteredQueue.length / this.queuePerPage) || 1;
                            },
                            isAllQueueSelected() {
                                if (this.paginatedQueue.length === 0) return false;
                                return this.paginatedQueue.every(i => this.selectedQueueItems.includes(i.tmdbId));
                            },
                            queueFoundCount() { return this.queueStats.found; },
                            queueMoviesTotal() { return this.queueStats.movies; },
                            queueMoviesFound() { return this.queueStats.moviesFound; },
                            queueTvTotal() { return this.queueStats.tv; },
                            queueTvFound() { return this.queueStats.tvFound; }
                        },
                        watch: {
                            searchQuery() { this.dbCurrentPage = 1; },
                            dbFilterYear() { this.dbCurrentPage = 1; },
                            dbFilterBalancer() { this.dbCurrentPage = 1; },
                            dbFilterKind() { this.dbCurrentPage = 1; },
                            dbPerPage() { this.dbCurrentPage = 1; },

                            queueSearchQuery() { this.queueCurrentPage = 1; },
                            queueFilterType() { this.queueCurrentPage = 1; },
                            queueFilterYear() { this.queueCurrentPage = 1; },
                            queueFilterBalancer() { this.queueCurrentPage = 1; },
                            queuePerPage() { this.queueCurrentPage = 1; }
                        },
                        mounted() {
                            let params = new URLSearchParams(window.location.search); if(params.get('t')) this.activeTab = params.get('t'); this.changeTab(this.activeTab);

                            let isDark = document.documentElement.getAttribute('data-theme') === 'dark';
                            var icon = document.getElementById('themeIcon');
                            if(icon){ icon.className = isDark ? 'fa-solid fa-sun' : 'fa-solid fa-moon'; }

                            document.getElementById('themeBtn').addEventListener('click', () => {
                                let isDark = document.documentElement.getAttribute('data-theme') === 'dark'; let newTheme = isDark ? 'light' : 'dark';
                                document.documentElement.setAttribute('data-theme', newTheme); try { localStorage.setItem('lampac-theme', newTheme); } catch(e){}
                                var icon = document.getElementById('themeIcon');
                                if(icon){ icon.className = newTheme === 'dark' ? 'fa-solid fa-sun' : 'fa-solid fa-moon'; }
                            });
                        },
                        methods: {
                            toggleSelectAllQueue(e) {
                                let idsOnPage = this.paginatedQueue.map(i => i.tmdbId);
                                if (e.target.checked) {
                                    this.selectedQueueItems = [...new Set([...this.selectedQueueItems, ...idsOnPage])];
                                } else {
                                    this.selectedQueueItems = this.selectedQueueItems.filter(id => !idsOnPage.includes(id));
                                }
                            },
                            async startSelectedCsvCrawler() {
                                if (this.selectedQueueItems.length === 0) return;
                                let fd = new FormData();
                                fd.append('balancer', this.manualBalancer);
                                fd.append('targetIds', this.selectedQueueItems.join(','));
                                await fetch('/harvester/api/crawler/csv/start_selected', { method: 'POST', body: fd });
                                this.selectedQueueItems = [];
                                this.loadSchedulerStats();
                            },
                            async clearSelectedQueue() {
                                if (this.selectedQueueItems.length === 0) return;
                                if(!confirm(`Видалити ${this.selectedQueueItems.length} записів з черги?`)) return;
                                let fd = new FormData();
                                fd.append('targetIds', this.selectedQueueItems.join(','));
                                await fetch('/harvester/api/crawler/csv/clear_selected', { method: 'POST', body: fd });
                                this.selectedQueueItems = [];
                                this.loadQueue();
                                this.loadSchedulerStats();
                            },
                            handleFileUpload(event) {
                                this.csvFile = event.target.files[0];
                            },
                            closeModal() { this.showDeleteModal = false; },
                            closeUpdateModal() { this.showUpdateModal = false; },
                            getProviderIconOnlyUrl(provider) {
                                switch(provider) {
                                    case 'UAkinoTV': return `data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCA1MTIgNTEyIj48cGF0aCBmaWxsPSIjM2VjOWQxIiBkPSJNNDQwLjY1IDg2LjY1TDM3My4zMyAxNTRoMTE1LjU2VjM4LjQ0bC00OC4yNCA0OC4yNEM0NjEuMjYgNDAuODMgNDExLjYxIDEwLjQzIDM1Ni41MiAxLjE4Yy0xMTIuNDMtMTguODYtMjE2LjQxIDU0LjUxLTI1MC4yNiAxNjQuMTlsNzYuODYgMjQuMjdDMjEwLjA4IDExNS4xMyAyODAuOTUgNzIgMzU2LjUyIDcyYzM4Ljg1IDAgNzQuNzcgMTEuODkgMTA1LjAzIDMyLjEybC0yMC45LTIwLjkyeiIvPjxwYXRoIGZpbGw9IiMzZWM5ZDEiIGQ9Ik03MS4zNSA0MjUuMzVMMTM4LjY3IDM1OEgyMy4xMXYxMTUuNTZsNDguMjQtNDguMjRDMTE4Ljc0IDQ3MS4xNyAxNjguMzkgNTAxLjU3IDIyMy40OCA1MTAuODJjMTEyLjQzIDE4Ljg2IDIxNi40MS01NC41MSAyNTAuMjYtMTY0LjE5bC03Ni44Ni0yNC4yN0MzNjkuOTIgMzk2Ljg3IDI5OS4wNSA0NDAgMjIzLjQ4IDQ0MGMtMzguODUgMC03NC43Ny0xMS44OS0xMDUuMDMtMzIuMTJsMjAuOSAyMC45MnoiLz48L3N2Zz4=`;
                                    case 'Tortuga': return `https://tortuga.tw/favicon.ico`;
                                    case 'ASHDI': return `https://ilovekino.online/favicon.ico`;
                                    case 'Hdvbua': return `https://hdvbua.pro/favicon.png`;
                                    case 'UAflix': return `https://uafix.net/favicon.ico`;
                                    case 'MoviesTape': return `https://moviestape.lat/favicon.ico`;
                                    case 'DTube': return `https://d.tube/favicon.svg`;
                                    case 'VidLink': return `https://icons.duckduckgo.com/ip3/vidlink.pro.ico`;
                                    case 'Liveam': return `https://liveam.tv/redicon.ico`;
                                    case 'Teleportal': return `https://teleportal.ua/favicon.ico`;
                                    case '1plus1': return `https://1plus1.video/static/img/favicon_48x48.ico`;
                                    case 'AnimeON': return `https://animeon.club/favicon.ico`;
                                    case 'Mikai': return `https://mikai.me/favicon.ico`;
                                    case 'BamBoo': return `https://bambooua.com/templates/Bamboo/images/favicon.ico`;
                                    case 'UFDub': return `https://ufdub.com/templates/anime-light/images/favicon.png`;
                                    default: {
                                        let cb = this.customBalancers.find(x => x.name === provider);
                                        if (!cb) return '';
                                        if (cb.icon) return cb.icon;
                                        let host = ((cb.sites || [])[0] || '').replace(/^https?:\/\//i, '').split('/')[0];
                                        return host ? `https://icons.duckduckgo.com/ip3/${host}.ico` : '';
                                    }
                                }
                            },
                            getProviderIcon(provider) {
                                return `<img src="${this.getProviderIconOnlyUrl(provider)}" width="14" height="14" style="border-radius:2px; vertical-align:middle; margin-right:4px;">`;
                            },
                            getBalancerCategory(balancer) {
                                let cb = this.customBalancers.find(x => x.name === balancer);
                                if (cb) return cb.category;
                                var ua = ['Teleportal', '1plus1', 'VidLink', 'Liveam', 'DTube'];
                                var anime = ['AnimeON', 'Mikai', 'BamBoo', 'UFDub', 'AnimeLib', 'Shikimori'];
                                if (ua.includes(balancer)) return 'ua';
                                if (anime.includes(balancer)) return 'anime';
                                return 'world';
                            },
                            formatLog(logStr) { return logStr.replace(/^\[(.*?)\]/, '<span class="log-time">[$1]</span>'); },
                            changeTab(tab) {
                                this.activeTab = tab; if (this.autoRefreshTimer) { clearInterval(this.autoRefreshTimer); this.autoRefreshTimer = null; }
                                if (tab === 'db') this.loadDb();
                                if (tab === 'kinobaza') { this.loadDb().then(() => { this.loadQueue(); this.loadSchedulerStats(); this.loadKbStats(); }); this.autoRefreshTimer = setInterval(() => { this.loadQueue(); this.loadSchedulerStats(); this.loadKbStats(); }, 3000); }
                                if (tab === 'settings') { this.loadSettings(); this.loadTestTitles(); }
                                if (tab === 'logs') { this.loadLogs(); this.autoRefreshTimer = setInterval(this.loadLogs, 2500); }
                                if (tab === 'calendar') { this.loadCalendar(); this.autoRefreshTimer = setInterval(this.loadCalendarStatus, 3000); }
                                if (tab === 'scheduler') { this.loadSchedulerStats(); this.autoRefreshTimer = setInterval(this.loadSchedulerStats, 2000); }
                                if (tab === 'finder') { this.loadFinder(); this.loadFinderSettings(); this.autoRefreshTimer = setInterval(() => { this.loadFinderStatus(); if (this.finderStats && this.finderStats.isRunning) this.loadFinderResults(); }, 3000); }
                            },
                            tvSummary(item) { return tvSummary(item); },
                            async loadCalendar() {
                                try {
                                    let res = await fetch('/harvester/api/calendar'); if (!res.ok) return;
                                    let d = await res.json(); this.calRows = d.rows || []; this.calStatus = d.status || {};
                                } catch (e) {}
                            },
                            async loadCalendarStatus() {
                                try {
                                    let res = await fetch('/harvester/api/calendar/status'); if (!res.ok) return;
                                    let was = this.calStatus.isRunning; this.calStatus = await res.json();
                                    if (was && !this.calStatus.isRunning) this.loadCalendar();
                                } catch (e) {}
                            },
                            async runCalendar() {
                                await fetch('/harvester/api/calendar/run', { method: 'POST' });
                                this.$set(this.calStatus, 'isRunning', true);
                            },
                            async stopCalendar() { await fetch('/harvester/api/calendar/stop', { method: 'POST' }); },
                            // Без точного часу показуємо дату як є, щоб часовий пояс не зсунув її на день.
                            calAir(r) {
                                if (!r.airUtc) return r.date.split('-').reverse().join('.');
                                return new Date(r.airUtc).toLocaleString('uk-UA', { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' });
                            },
                            calMatch(r, f) { return f === 'wait' ? !!r.awaiting && r.sites === 'playlist' : f === 'soon' ? !r.aired : !!r.ua; },
                            calDate(d) { return new Date(d).toLocaleDateString('uk-UA', { day: '2-digit', month: '2-digit', year: 'numeric' }); },
                            matchKind(item) {
                                let k = this.dbFilterKind;
                                if (!k) return true;
                                if (k === 'movie') return item.type !== 'TV';
                                if (item.type !== 'TV') return false;
                                if (k === 'tv') return true;
                                let t = tvSummary(item);
                                return t.state === k;
                            },
                            getQueueType(item) {
                                if (item.contentType === 'movie') return 'movie';
                                if (item.contentType === 'tv') return 'tv';
                                let entryMovie = this.dbLookup['movie_' + item.tmdbId];
                                if (entryMovie) return 'movie';
                                let entryTv = this.dbLookup['tv_' + item.tmdbId];
                                if (entryTv) return 'tv';
                                return 'movie';
                            },
                            getQueueDbEntry(item) {
                                return this.dbLookup[this.getQueueType(item) + '_' + item.tmdbId];
                            },
                            getFoundBalancers(item) {
                                let entry = this.getQueueDbEntry(item);
                                if (!entry) return [];
                                return Object.keys(entry.balancers).filter(k => entry.balancers[k] !== 'NOT_FOUND' && k !== 'UAkinoTV');
                            },
                            async rescanQueueItem(item) {
                                let fd = new FormData();
                                fd.append('year', item.year);
                                fd.append('type', this.getQueueType(item));
                                fd.append('balancer', this.manualBalancer);
                                fd.append('tmdbId', item.tmdbId);
                                fd.append('imdbId', item.imdbId);
                                fd.append('titleUa', item.titleUa);
                                fd.append('titleEn', item.titleEn);
                                await fetch('/harvester/api/crawler/run_single', { method: 'POST', body: fd });
                                alert('Завдання додано на пересканування!');
                                this.loadSchedulerStats();
                            },
                            async checkAllSites() {
                                for (let b in this.settingsData) {
                                    if(this.getBalancerCategory(b) === this.activeSettingTab) {
                                        for (let s in this.settingsData[b]) {
                                            this.$set(this.urlStatuses, b + '_' + s, 'pending');
                                        }
                                    }
                                }
                                for (let b in this.settingsData) {
                                    if(this.getBalancerCategory(b) === this.activeSettingTab) {
                                        for (let s in this.settingsData[b]) {
                                            await this.checkUrl(b, s);
                                        }
                                    }
                                }
                            },
                            async checkUrl(balancer, url) {
                                this.$set(this.urlStatuses, balancer + '_' + url, 'pending');
                                let fd = new FormData(); fd.append('url', url); fd.append('balancer', balancer);
                                try {
                                    let res = await fetch('/harvester/api/settings/check', { method: 'POST', body: fd });
                                    let data = await res.json();
                                    this.$set(this.urlStatuses, balancer + '_' + url, data.success ? 'ok' : 'error');
                                } catch {
                                    this.$set(this.urlStatuses, balancer + '_' + url, 'error');
                                }
                            },
                            async loadDb() { let res = await fetch('/harvester/api/db'); this.dbData = Object.freeze(await res.json()); this.loadBalancerStats(); },
                            // Список балансерів для фільтрів і вікон береться з конфігу та бази, а не з жорсткого списку: нові балансери з'являються самі.
                            async loadBalancerStats() {
                                try {
                                    let res = await fetch('/harvester/api/db/balancer_stats'); if (!res.ok) return;
                                    let j = await res.json();
                                    this.balancerStats = j.stats || [];
                                    this.balancerJob = j.running || null;
                                    if (this.balancerStats.length) this.balancerList = this.balancerStats.map(x => x.name);
                                } catch (e) {}
                            },
                            openBalancerModal() {
                                this.showBalancerModal = true; this.loadBalancerStats();
                                if (this.balancerTimer) clearInterval(this.balancerTimer);
                                this.balancerTimer = setInterval(() => { if (!this.showBalancerModal) { clearInterval(this.balancerTimer); this.balancerTimer = null; return; } this.loadBalancerStats(); }, 4000);
                            },
                            async balancerUpdate(b, scope) {
                                let n = scope === 'found' ? b.found : b.notFound;
                                let what = scope === 'found' ? `оновити ${n} знайдених записів` : `ще раз шукати ${n} ненайдених записів`;
                                if (!confirm(`${b.name}: ${what}? Пошук іде у фоні по одному запису.`)) return;
                                let fd = new FormData(); fd.append('balancer', b.name); fd.append('scope', scope);
                                let r = await (await fetch('/harvester/api/db/update/balancer', { method: 'POST', body: fd })).json();
                                if (!r.success) alert('Не запущено. ' + (r.error || ''));
                                this.loadBalancerStats();
                            },
                            async balancerClear(b, scope) {
                                let msg = scope === 'all' ? `${b.name}: видалити ВСІ дані (${b.found} знайдених, ${b.notFound} «не знайдено»)? Відновити їх можна лише новим пошуком.` : `${b.name}: зняти ${b.notFound} позначок «не знайдено»?`;
                                if (!confirm(msg)) return;
                                let fd = new FormData(); fd.append('balancer', b.name); fd.append('scope', scope);
                                await fetch('/harvester/api/db/clear/balancer', { method: 'POST', body: fd });
                                let res = await fetch('/harvester/api/db'); this.dbData = Object.freeze(await res.json());
                                this.loadBalancerStats();
                            },
                            async stopBalancerJob() { await fetch('/harvester/api/crawler/stop', { method: 'POST' }); setTimeout(() => this.loadBalancerStats(), 1500); },
                            async loadQueue() { let res = await fetch('/harvester/api/crawler/csv/queue'); this.queueData = Object.freeze(await res.json()); },
                            async loadSchedulerStats() { let res = await fetch('/harvester/api/scheduler/stats'); this.schedStats = await res.json(); },
                            async loadKbStats() { try { let res = await fetch('/harvester/api/kinobaza/stats'); if (res.ok) this.kbStats = await res.json(); } catch (e) {} },
                            async runKinobaza(full) {
                                let fd = new FormData(); fd.append('full', full ? 'true' : 'false');
                                let res = await fetch('/harvester/api/kinobaza/run', { method: 'POST', body: fd });
                                let j = await res.json().catch(() => ({}));
                                if (j && j.busy) alert('Зараз виконується інша фонова задача: ' + j.busy);
                                setTimeout(this.loadKbStats, 500);
                            },
                            async stopKinobaza() { await fetch('/harvester/api/kinobaza/stop', { method: 'POST' }); this.loadKbStats(); },

                            async updateAllDb() { this.showUpdateModal = false; let r = await (await fetch('/harvester/api/db/update/all_balancers', { method: 'POST' })).json(); alert(r.success ? 'Оновлення бази запущено у фоновому режимі! Це може зайняти певний час.' : ('Не запущено. ' + (r.error || ''))); },
                            async updateSpecificBalancer() { let fd = new FormData(); fd.append('balancer', this.targetUpdateBalancer); this.showUpdateModal = false; let r = await (await fetch('/harvester/api/db/update/balancer', { method: 'POST', body: fd })).json(); alert(r.success ? `Оновлення ${this.targetUpdateBalancer} запущено у фоні!` : ('Не запущено. ' + (r.error || ''))); },
                            async refreshTvInfo(scope) {
                                let fd = new FormData(); fd.append('scope', scope);
                                let r = await (await fetch('/harvester/api/db/refresh_tv_info', { method: 'POST', body: fd })).json();
                                this.showUpdateModal = false;
                                alert(r.success ? `Оновлення даних TMDb запущено у фоні (${r.count} серіалів). Хід видно в «Логах».` : r.error);
                            },
                            async recalcEpisodes() { await fetch('/harvester/api/db/recalc_episodes', { method: 'POST' }); this.showUpdateModal = false; alert('Перерахунок успішно запущено у фоні! Перевірте логи.'); },

                            async deleteItem(key) { if(!confirm('Видалити весь запис?')) return; let fd = new FormData(); fd.append('dbKey', key); await fetch('/harvester/api/db/delete', { method: 'POST', body: fd }); this.loadDb(); },
                            async deleteBalancer(dbKey, balancerName) { if(!confirm(`Видалити балансер?`)) return; let fd = new FormData(); fd.append('dbKey', dbKey); fd.append('balancer', balancerName); await fetch('/harvester/api/db/balancer/delete', { method: 'POST', body: fd }); this.loadDb(); },
                            async updateBalancer(dbKey, balancerName) { let fd = new FormData(); fd.append('dbKey', dbKey); fd.append('balancer', balancerName); await fetch('/harvester/api/db/balancer/update', { method: 'POST', body: fd }); alert(`Очищено.`); this.loadDb(); },
                            async clearDb() { await fetch('/harvester/api/db/clear', { method: 'POST' }); this.showDeleteModal = false; this.loadDb(); },
                            async clearAllBalancers() { await fetch('/harvester/api/db/clear/all_balancers', { method: 'POST' }); this.showDeleteModal = false; this.loadDb(); },
                            async clearSpecificBalancer() { let fd = new FormData(); fd.append('balancer', this.targetBalancer); await fetch('/harvester/api/db/clear/balancer', { method: 'POST', body: fd }); this.showDeleteModal = false; this.loadDb(); },
                            async deleteSpecificBalancerFull() { let fd = new FormData(); fd.append('balancer', this.targetBalancer); await fetch('/harvester/api/db/clear/balancer_full', { method: 'POST', body: fd }); this.showDeleteModal = false; this.loadDb(); },
                            async loadSettings() {
                                let res = await fetch('/harvester/api/settings');
                                let json = await res.json();
                                if(!json["UAkinoTV"]) json["UAkinoTV"] = { "enable_balancer": false, "hide_others": false };
                                await this.loadCustom();
                                this.settingsData = json;
                                this.loadDomains();
                            },
                            async loadCustom() {
                                try {
                                    let r = await fetch('/harvester/api/custom');
                                    if (r.ok) this.customBalancers = await r.json();
                                    for (let b of this.customBalancers) if (!this.balancerList.includes(b.name)) this.balancerList.push(b.name);
                                } catch (e) { }
                            },
                            emptyCustom() {
                                return { name: '', displayName: '', icon: '', category: 'world', sites: [], searchMode: 'dle_post', searchUrl: '', searchByImdb: false, searchByTitle: true, resultLinkRegex: '', matchRule: 'imdb_or_title', playerHost: '', playerMode: 'iframe_playerjs', referer: '' };
                            },
                            newCustom(prefill) {
                                this.customForm = Object.assign(this.emptyCustom(), prefill || {});
                                this.customOriginal = '';
                                this.customSitesText = (this.customForm.sites || []).join('\n');
                                this.customErrors = []; this.customTestResult = null;
                                this.customTest.domain = (this.customForm.sites || [])[0] || '';
                            },
                            editCustom(b) {
                                this.customForm = Object.assign(this.emptyCustom(), JSON.parse(JSON.stringify(b)));
                                this.customOriginal = b.name;
                                this.customSitesText = (b.sites || []).join('\n');
                                this.customErrors = []; this.customTestResult = null;
                                this.customTest.domain = (b.sites || [])[0] || '';
                            },
                            customPayload() {
                                let b = Object.assign({}, this.customForm);
                                b.sites = this.customSitesList;
                                return b;
                            },
                            async saveCustom() {
                                let res = await fetch('/harvester/api/custom/save', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ original: this.customOriginal, balancer: this.customPayload() }) });
                                let j = await res.json();
                                if (!j.success) { this.customErrors = j.errors || ['Не збережено']; return; }
                                this.customForm = null; this.customErrors = []; this.customTestResult = null;
                                await this.loadSettings();
                            },
                            async deleteCustom(b) {
                                if (!confirm(`Видалити балансер ${b.displayName}? Знайдене ним у базі лишиться, доки не очистите балансер.`)) return;
                                let fd = new FormData(); fd.append('name', b.name);
                                await fetch('/harvester/api/custom/delete', { method: 'POST', body: fd });
                                await this.loadSettings();
                            },
                            async testCustom() {
                                this.customTesting = true; this.customTestResult = null;
                                try {
                                    let body = Object.assign({ balancer: this.customPayload() }, this.customTest);
                                    if (!body.domain) body.domain = this.customSitesList[0] || '';
                                    let res = await fetch('/harvester/api/custom/test', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
                                    let j = await res.json();
                                    this.customTestResult = j.success ? j : { errors: j.errors || ['Помилка'] };
                                } catch (e) { this.customTestResult = { errors: [String(e)] }; }
                                this.customTesting = false;
                            },
                            createCustomFromFinder(c) {
                                let host = (c.domain || '').replace(/^https?:\/\//i, '').split('/')[0];
                                let base = host.split('.').filter(x => x !== 'www')[0] || 'site';
                                let name = base.replace(/[^a-z0-9]/gi, '');
                                name = /^[a-z]/i.test(name) ? name.charAt(0).toUpperCase() + name.slice(1) : 'X' + name;
                                let player = (c.players || []).find(p => !p.configKey) || (c.players || [])[0];
                                let prefill = {
                                    name: name.substring(0, 24), displayName: host, sites: [host],
                                    searchByImdb: !!c.searchByImdb, searchByTitle: c.searchByTitle !== false || !c.searchByImdb,
                                    matchRule: c.yearOnPage ? 'imdb_or_title' : 'imdb_or_title',
                                    playerHost: player ? (player.host || '') : ''
                                };
                                if (c.searchUrlTemplate && (c.engine || '').toLowerCase() !== 'dle') {
                                    prefill.searchMode = 'url';
                                    prefill.searchUrl = c.searchUrlTemplate;
                                }
                                this.changeTab('settings');
                                this.activeSettingTab = 'custom';
                                this.newCustom(prefill);
                            },
                            async loadDomains() {
                                try {
                                    let res = await fetch('/harvester/api/domains');
                                    let json = await res.json();
                                    for (let k in json) { if (!json[k].mirrors) json[k].mirrors = []; }
                                    this.domainsData = json;
                                } catch (e) { this.domainsData = {}; }
                            },
                            toggleDomains(site) { this.$set(this.openDomains, site, !this.openDomains[site]); },
                            domainSummary(site) {
                                let a = this.domainsData[site];
                                if (!a) return '';
                                let host = (a.main || '').replace(/^https?:\/\//i, '');
                                let parts = [];
                                if (host && host.toLowerCase() !== site.toLowerCase()) parts.push('→ ' + host);
                                let m = (a.mirrors || []).filter(x => x && x.trim()).length;
                                if (m) parts.push('+' + m + ' дзерк.');
                                return parts.join(' ');
                            },
                            async saveSettings() {
                                let payload = {
                                    activeSites: [],
                                    uakinoConfig: this.settingsData["UAkinoTV"]
                                };
                                for(let b in this.settingsData) {
                                    if (b === "UAkinoTV") continue;
                                    for(let s in this.settingsData[b]) {
                                        if(this.settingsData[b][s]) payload.activeSites.push(`${b}|${s}`);
                                    }
                                }
                                await fetch('/harvester/api/settings/save', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
                                let domains = {};
                                for (let k in this.domainsData) {
                                    let a = this.domainsData[k];
                                    domains[k] = { main: (a.main || '').trim(), mirrors: (a.mirrors || []).map(x => (x || '').trim()).filter(x => x) };
                                }
                                let dres = await fetch('/harvester/api/domains/save', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(domains) });
                                let djson = await dres.json();
                                if (!djson.success) { alert('Налаштування збережено, але адреси не збережено:\n' + (djson.errors || []).join('\n')); return; }
                                await this.loadDomains();
                                alert('Збережено!');
                            },
                            async loadTestTitles() { let res = await fetch('/harvester/api/tests'); this.testTitles = await res.json(); },
                            async saveTestTitles() {
                                this.testTitles.forEach(t => t.isTv = (t.isTv === true || t.isTv === 'true'));
                                await fetch('/harvester/api/tests/save', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(this.testTitles) });
                                alert('Тести збережено!');
                            },
                            async loadLogs() {
                                if (this.isLogsPaused) return;
                                let res = await fetch('/harvester/api/logs'); let rawLogs = await res.json();
                                let consoleEl = document.getElementById('logConsole'); let isAtBottom = true;
                                if (consoleEl) { isAtBottom = (consoleEl.scrollHeight - consoleEl.scrollTop - consoleEl.clientHeight) < 150; }
                                this.logs = rawLogs.reverse();
                                this.$nextTick(() => { if (consoleEl && isAtBottom) { consoleEl.scrollTop = consoleEl.scrollHeight; } });
                            },
                            async clearLogs() { await fetch('/harvester/api/logs/clear', { method: 'POST' }); this.loadLogs(); },
                            async runScheduler() { await fetch('/harvester/api/scheduler/run', { method: 'POST' }); this.loadSchedulerStats(); },
                            async stopScheduler() { await fetch('/harvester/api/scheduler/stop', { method: 'POST' }); this.loadSchedulerStats(); },

                            // ---- Пошук джерел ----
                            async loadFinder() { await Promise.all([this.loadFinderStatus(), this.loadFinderResults()]); },
                            async loadFinderStatus() { let r = await fetch('/harvester/api/finder/status'); if (r.ok) this.finderStats = await r.json(); },
                            async loadFinderResults() { let r = await fetch('/harvester/api/finder/results'); if (r.ok) this.finderResults = await r.json(); },
                            async loadFinderSettings() {
                                let r = await fetch('/harvester/api/finder/settings'); if (!r.ok) return;
                                this.finderSettings = await r.json();
                                this.finderQueriesText = (this.finderSettings.queries || []).join('\n');
                                this.finderExcludeText = (this.finderSettings.excludeDomains || []).join('\n');
                            },
                            async saveFinderSettings() {
                                let body = Object.assign({}, this.finderSettings, {
                                    queries: this.finderQueriesText.split('\n').map(x => x.trim()).filter(x => x),
                                    excludeDomains: this.finderExcludeText.split('\n').map(x => x.trim()).filter(x => x)
                                });
                                let r = await fetch('/harvester/api/finder/settings', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
                                if (r.ok) { await this.loadFinderSettings(); alert('Налаштування пошуку збережено'); }
                            },
                            async runFinder() { await fetch('/harvester/api/finder/run', { method: 'POST' }); this.loadFinderStatus(); },
                            async stopFinder() { await fetch('/harvester/api/finder/stop', { method: 'POST' }); this.loadFinderStatus(); },
                            async checkFinderDomain() {
                                if (!this.finderDomain || this.finderChecking) return;
                                this.finderChecking = true;
                                try {
                                    let fd = new FormData(); fd.append('domain', this.finderDomain.trim());
                                    let r = await fetch('/harvester/api/finder/check', { method: 'POST', body: fd });
                                    let j = await r.json();
                                    if (!j.success) alert(j.error || 'Помилка перевірки');
                                    else { this.finderDomain = ''; this.finderFilter = 'all'; }
                                    await this.loadFinderResults();
                                } finally { this.finderChecking = false; }
                            },
                            async recheckFinder(c) { this.finderDomain = c.url || c.domain; await this.checkFinderDomain(); },
                            async addFinderSite(c, balancer) {
                                if (!confirm(`Додати ${c.domain} у балансер ${balancer}?`)) return;
                                let fd = new FormData(); fd.append('domain', c.domain); fd.append('balancer', balancer);
                                let r = await fetch('/harvester/api/finder/add', { method: 'POST', body: fd });
                                let j = await r.json();
                                if (!j.success) alert(j.error || 'Не вдалося додати');
                                await this.loadFinderResults();
                            },
                            async dismissFinder(c, dismissed) {
                                let fd = new FormData(); fd.append('domain', c.domain); fd.append('dismissed', dismissed);
                                await fetch('/harvester/api/finder/dismiss', { method: 'POST', body: fd });
                                await this.loadFinderResults();
                            },
                            finderAddable(c) {
                                const accepts = ['ASHDI', 'Tortuga', 'Hdvbua'];
                                let keys = (c.players || []).map(p => p.configKey).filter(k => k && accepts.includes(k) && !(c.alreadyIn || []).includes(k));
                                return [...new Set(keys)];
                            },
                            finderStatusText(s) {
                                return ({ can_add: 'Можна додати', needs_extractor: 'Потрібен екстрактор', known: 'Уже є', no_player: 'Плеєр не знайдено', not_ukrainian: 'Не україномовний', unreachable: 'Недоступний', error: 'Помилка' })[s] || s;
                            },
                            finderStatusClass(s) { return s === 'can_add' ? 'text-ok' : (s === 'needs_extractor' ? 'text-warn' : (s === 'error' || s === 'unreachable' ? 'text-err' : '')); },

                            async uploadCsvFile() {
                                if (!this.csvFile) return;
                                let fd = new FormData();
                                fd.append('file', this.csvFile);
                                fd.append('type', this.csvType);

                                try {
                                    let res = await fetch('/harvester/api/crawler/csv/add', { method: 'POST', body: fd });
                                    if (res.ok) {
                                        let data = await res.json();
                                        alert(`Файл успішно завантажено! Додано нових записів: ${data.added}. Тепер база Кінобази містить ${data.total} записів.`);
                                        document.getElementById('csvFileInput').value = '';
                                        this.csvFile = null;
                                        this.loadSchedulerStats();
                                        if (this.activeTab === 'kinobaza') this.loadQueue();
                                    } else {
                                        alert('Помилка завантаження файлу.');
                                    }
                                } catch (e) {
                                    alert('Помилка: ' + e);
                                }
                            },
                            async startCsvCrawler() {
                                let fd = new FormData();
                                fd.append('balancer', this.manualBalancer);
                                await fetch('/harvester/api/crawler/csv/start', { method: 'POST', body: fd });
                                this.loadSchedulerStats();
                            },
                            async clearQueue() {
                                if(!confirm('Точно очистити всю базу Кінобази? (Це не видалить знайдені балансери)')) return;
                                await fetch('/harvester/api/crawler/csv/clear', { method: 'POST' });
                                this.loadSchedulerStats();
                                if (this.activeTab === 'kinobaza') this.loadQueue();
                            },
                            async startCrawler() { if(!this.manualYear) return; let fd = new FormData(); fd.append('year', this.manualYear); fd.append('type', this.manualType); fd.append('balancer', this.manualBalancer); await fetch('/harvester/api/crawler/run', { method: 'POST', body: fd }); this.loadSchedulerStats(); },
                            async stopCrawler() { await fetch('/harvester/api/crawler/stop', { method: 'POST' }); this.loadSchedulerStats(); },
                            async runBackup() { await fetch('/harvester/api/backup/run', { method: 'POST' }); this.loadSchedulerStats(); alert('Копії створено!'); },
                            async restoreBackup() { if(!confirm('Відновити бази з копій?')) return; let res = await fetch('/harvester/api/backup/restore', { method: 'POST' }); let json = await res.json(); if (json.success) { alert('Відновлено!'); this.loadDb(); this.loadSchedulerStats(); } else { alert('Помилка.'); } }
                        }
                    });
                </script>
            </body>
            </html>
            """;
        }

        [HttpGet("")]
        [HttpGet("db")]
        [HttpGet("kinobaza")]
        [HttpGet("calendar")]
        [HttpGet("settings")]
        [HttpGet("logs")]
        [HttpGet("scheduler")]
        [HttpGet("finder")]
        public ActionResult Index() {
            if (!IsAuthorized()) return Redirect("/harvester/auth");
            return Content(RenderSpa(), "text/html; charset=utf-8");
        }

        [HttpGet("auth")]
        public ActionResult Auth() {
            if (IsAuthorized()) return Redirect("/harvester");
            return Content(RenderAuthSpa(), "text/html; charset=utf-8");
        }

        [HttpGet("api/db")]
        public ActionResult GetDbData() {
            if (!IsAuthorized()) return Unauthorized();
            // База вже в пам'яті. Повторний Load() тут конкурував із фоновими записами і міг обнулити її.
            var sites = HarvesterConfig.Sites;
            EnsureDefaultBalancers(sites);
            return Json(HarvesterDB.Cache.Values.OrderByDescending(x => x.UpdatedAt).ToList());
        }

        [HttpPost("api/db/delete")]
        public ActionResult DeleteDbEntry([FromForm] string dbKey) {
            if (!IsAuthorized()) return Unauthorized();
            HarvesterDB.Delete(dbKey); return Json(new { success = true });
        }

        [HttpPost("api/db/balancer/delete")]
        public ActionResult DeleteBalancer([FromForm] string dbKey, [FromForm] string balancer) {
            if (!IsAuthorized()) return Unauthorized();
            if (HarvesterDB.Cache.TryGetValue(dbKey, out var item)) {
                item.Balancers.TryRemove(balancer, out _);
                item.IframeUrls.TryRemove(balancer, out _);
                HarvesterDB.SaveToFile();
            }
            return Json(new { success = true });
        }

        [HttpPost("api/db/balancer/update")]
        public ActionResult UpdateBalancer([FromForm] string dbKey, [FromForm] string balancer) {
            if (!IsAuthorized()) return Unauthorized();
            if (HarvesterDB.Cache.TryGetValue(dbKey, out var item)) {
                item.Balancers.TryRemove(balancer, out _);
                HarvesterDB.SaveToFile();
            }
            return Json(new { success = true });
        }

        // Масове оновлення можна зупинити тією ж кнопкою "Зупинити", що й обхід (api/crawler/stop).
        private static CancellationTokenSource _bulkCts;
        private static CancellationToken BulkUpdateToken() {
            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _bulkCts, cts)?.Dispose();
            return cts.Token;
        }
        public static void StopBulkUpdate() { try { _bulkCts?.Cancel(); } catch { } }

        private static int _tvInfoRunning;

        /// <summary>
        /// Оновлює з TMDb статус, сезони й серії серіалів без повторного пошуку на сайтах.
        /// scope: missing — лише серіали, які ще не перевіряли (за замовчуванням), all — усі серіали бази.
        /// </summary>
        [HttpPost("api/db/refresh_tv_info")]
        public ActionResult RefreshTvInfo([FromForm] string scope = "missing") {
            if (!IsAuthorized()) return Unauthorized();
            var items = HarvesterDB.Cache.Values
                .Where(x => x.Type == "TV" && x.TmdbId > 0)
                .Where(x => scope == "all" || !x.TmdbCheckedAt.HasValue)
                .ToList();
            if (items.Count == 0) return Json(new { success = false, error = "Усі серіали вже мають дані TMDb" });
            if (Interlocked.CompareExchange(ref _tvInfoRunning, 1, 0) != 0) return Json(new { success = false, error = "Оновлення даних серіалів уже виконується" });

            AppLogger.Log($"[Серіали] ⏳ Оновлення даних TMDb: {items.Count} серіалів.");
            Task.Run(async () => {
                int ok = 0, failed = 0;
                try {
                    using var client = ScanHttp.CreateClient();
                    client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                    foreach (var item in items) {
                        try {
                            var code = await TvInfo.FetchAsync(client, item, CancellationToken.None);
                            if (code == System.Net.HttpStatusCode.OK) ok++; else failed++;
                            if ((ok + failed) % 50 == 0) HarvesterDB.SaveToFile();
                        } catch { failed++; }
                        await Task.Delay(150);
                    }
                    HarvesterDB.SaveToFile();
                    AppLogger.Log($"[Серіали] ✅ Дані TMDb оновлено: {ok}, з помилкою: {failed}.");
                } catch (Exception ex) {
                    AppLogger.Log($"[Серіали] ❌ Оновлення даних TMDb перервано: {ex.Message}");
                } finally { Interlocked.Exchange(ref _tvInfoRunning, 0); }
            });
            return Json(new { success = true, count = items.Count });
        }

        [HttpPost("api/db/update/all_balancers")]
        public ActionResult UpdateAllBalancers() {
            if (!IsAuthorized()) return Unauthorized();
            var job = ScanJobs.TryBegin("Масове оновлення всіх балансерів");
            if (job == null) return Json(new { success = false, error = $"Зараз виконується: {ScanJobs.Current}" });
            AppLogger.Log("[Оновлення] Запущено масове оновлення всіх балансерів.");
            var ct = BulkUpdateToken();
            Task.Run(async () => {
              ScanContext.MarkBackground();
              try {
                var entries = HarvesterDB.Cache.Values.OrderBy(x => x.UpdatedAt).ToList();
                int updated = 0;
                foreach (var item in entries) {
                    if (ct.IsCancellationRequested) break;
                    try {
                        bool isTv = item.Type == "TV";
                        var existingBalancers = item.Balancers.Where(b => b.Value != "NOT_FOUND").ToDictionary(k => k.Key, v => v.Value);
                        item.Balancers.Clear();
                        bool found = await KMM.Harvester.SearchEngine.BruteForcer.SearchAsync(item.TitleUa, item.OriginalTitle, item.Year, item.TmdbId, isTv, item.ImdbId);

                        // Якщо джерело зараз недоступне, не втрачаємо вже знайдене раніше.
                        var finalItem = HarvesterDB.GetEntry(item.TmdbId, isTv);
                        if (finalItem != null) {
                            foreach (var eb in existingBalancers) {
                                if (!finalItem.Balancers.ContainsKey(eb.Key) || finalItem.Balancers[eb.Key] == "NOT_FOUND") {
                                    finalItem.Balancers[eb.Key] = eb.Value;
                                }
                            }
                            HarvesterDB.SaveToFile();
                        }
                        if (found) updated++;
                        await ScanJobs.PaceAsync(ct);
                    } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch { }
                }
                AppLogger.Log($"[Оновлення] Завершено. Оновлено релізів: {updated}");
              } finally { job.Dispose(); }
            });
            return Json(new { success = true });
        }

        /// <summary>Записи бази, яких стосується дія над балансером: found — знайдені, not_found — позначені NOT_FOUND, all — усі записи бази.</summary>
        private static List<MediaItem> EntriesForScope(string balancer, string scope) {
            var all = HarvesterDB.Cache.Values.OrderBy(x => x.UpdatedAt);
            return (scope ?? "all") switch {
                "found" => all.Where(x => x.Balancers.TryGetValue(balancer, out var v) && v != "NOT_FOUND" && !string.IsNullOrWhiteSpace(v)).ToList(),
                "not_found" => all.Where(x => x.Balancers.TryGetValue(balancer, out var v) && v == "NOT_FOUND").ToList(),
                _ => all.ToList()
            };
        }

        /// <summary>Скільки записів кожен балансер знайшов / позначив NOT_FOUND — для вікна «Дані за балансерами».</summary>
        [HttpGet("api/db/balancer_stats")]
        public ActionResult BalancerStats() {
            if (!IsAuthorized()) return Unauthorized();
            var names = HarvesterConfig.Sites.Keys.Where(k => k != "UAkinoTV").ToList();
            foreach (var item in HarvesterDB.Cache.Values)
                foreach (var k in item.Balancers.Keys)
                    if (!names.Contains(k)) names.Add(k);

            var res = names.Select(name => {
                int found = 0, notFound = 0;
                foreach (var item in HarvesterDB.Cache.Values) {
                    if (!item.Balancers.TryGetValue(name, out var v)) continue;
                    if (v == "NOT_FOUND") notFound++; else if (!string.IsNullOrWhiteSpace(v)) found++;
                }
                bool inConfig = HarvesterConfig.Sites.TryGetValue(name, out var cfg);
                bool enabled = inConfig && (!cfg.TryGetValue("enable_balancer", out bool en) || en) && cfg.Any(x => x.Value && HarvesterDomains.IsSiteKey(x.Key));
                return new { name, category = KMM.Harvester.SearchEngine.BruteForcer.GetBalancerCategory(name), found, notFound, enabled, inConfig };
            })
            .OrderBy(x => x.category == "world" ? 0 : x.category == "ua" ? 1 : 2).ThenBy(x => x.name, StringComparer.OrdinalIgnoreCase)
            .ToList();
            return Json(new { stats = res, running = ScanJobs.Current });
        }

        /// <summary>
        /// Повторний пошук одного балансера у фоні.
        /// scope: found — оновити вже знайдені (нові посилання, нові серії), not_found — ще раз пошукати там, де було NOT_FOUND, all — усі записи бази.
        /// Якщо повторний пошук нічого не дав (сайт лежить, Cloudflare), старі дані балансера лишаються: для видалення є «Очистити».
        /// </summary>
        [HttpPost("api/db/update/balancer")]
        public ActionResult UpdateSpecificBalancer([FromForm] string balancer, [FromForm] string scope = "all") {
            if (!IsAuthorized()) return Unauthorized();
            if (string.IsNullOrWhiteSpace(balancer)) return Json(new { success = false, error = "Не вказано балансер" });
            var entries = EntriesForScope(balancer, scope);
            if (entries.Count == 0) return Json(new { success = false, error = "Немає записів для оновлення" });

            string scopeName = scope == "found" ? "знайдені" : scope == "not_found" ? "не знайдені" : "усі записи";
            var job = ScanJobs.TryBegin($"Оновлення {balancer} ({scopeName})");
            if (job == null) return Json(new { success = false, error = $"Зараз виконується: {ScanJobs.Current}" });
            AppLogger.Log($"[Оновлення] {balancer}: старт, {scopeName}, записів: {entries.Count}");
            var ct = BulkUpdateToken();
            Task.Run(async () => {
              ScanContext.MarkBackground();
              int updated = 0, kept = 0, done = 0;
              try {
                foreach (var item in entries) {
                    if (ct.IsCancellationRequested) break;
                    try {
                        bool isTv = item.Type == "TV";
                        var others = item.Balancers.Where(b => b.Value != "NOT_FOUND" && b.Key != balancer).ToDictionary(k => k.Key, v => v.Value);
                        item.Balancers.TryRemove(balancer, out string oldValue);

                        await KMM.Harvester.SearchEngine.BruteForcer.SearchAsync(item.TitleUa, item.OriginalTitle, item.Year, item.TmdbId, isTv, item.ImdbId, null, balancer);

                        var finalItem = HarvesterDB.GetEntry(item.TmdbId, isTv) ?? item;
                        foreach (var eb in others)
                            if (!finalItem.Balancers.ContainsKey(eb.Key) || finalItem.Balancers[eb.Key] == "NOT_FOUND") finalItem.Balancers[eb.Key] = eb.Value;

                        bool nowFound = finalItem.Balancers.TryGetValue(balancer, out var nv) && nv != "NOT_FOUND" && !string.IsNullOrWhiteSpace(nv);
                        if (nowFound) updated++;
                        else if (!string.IsNullOrEmpty(oldValue) && oldValue != "NOT_FOUND") { finalItem.Balancers[balancer] = oldValue; kept++; }
                        else if (!string.IsNullOrEmpty(oldValue) && !finalItem.Balancers.ContainsKey(balancer)) finalItem.Balancers[balancer] = oldValue;

                        finalItem.UpdatedAt = DateTime.Now;
                        HarvesterDB.SaveToFile();
                        if (++done % 25 == 0) AppLogger.Log($"[Оновлення] {balancer}: {done}/{entries.Count}, знайдено {updated}");
                        await ScanJobs.PaceAsync(ct);
                    } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch { }
                }
                AppLogger.Log($"[Оновлення] {balancer}: завершено. Перевірено {done}, знайдено {updated}, без змін (повторний пошук не вдався) {kept}");
              } finally { job.Dispose(); }
            });
            return Json(new { success = true, count = entries.Count });
        }

        [HttpPost("api/db/recalc_episodes")]
        public ActionResult RecalcEpisodes() {
            if (!IsAuthorized()) return Unauthorized();
            AppLogger.Log("[База Даних] ⏳ Запущено перерахунок збережених серій...");
            Task.Run(() => {
                int updated = 0;
                foreach (var item in HarvesterDB.Cache.Values.Where(x => x.Type == "TV")) {
                    int maxS = 0; int maxE = 0;
                    foreach (var bal in item.Balancers.Values) {
                        if (bal == "NOT_FOUND" || string.IsNullOrEmpty(bal)) continue;
                        try {
                            if (bal.StartsWith("[")) {
                                var mS = Regex.Matches(bal, @"""season(?:s|_number)?""\s*:\s*(\d+)");
                                foreach (Match m in mS) { if (int.TryParse(m.Groups[1].Value, out int s) && s > maxS) maxS = s; }

                                var mE = Regex.Matches(bal, @"""episode(?:s|_number)?""\s*:\s*(\d+)");
                                foreach (Match m in mE) { if (int.TryParse(m.Groups[1].Value, out int e) && e > maxE) maxE = e; }

                                var mTextS = Regex.Matches(bal, @"(\d+)\s*(?:сезон|season)", RegexOptions.IgnoreCase);
                                foreach (Match m in mTextS) { if (int.TryParse(m.Groups[1].Value, out int s) && s > maxS) maxS = s; }

                                var mTextE = Regex.Matches(bal, @"(\d+)\s*(?:серія|episode|ep)", RegexOptions.IgnoreCase);
                                foreach (Match m in mTextE) { if (int.TryParse(m.Groups[1].Value, out int e) && e > maxE) maxE = e; }
                            }
                        } catch { }
                    }
                    if (maxS > 0 || maxE > 0) {
                        item.ParsedMaxSeason = maxS;
                        item.ParsedMaxEpisode = maxE;
                        updated++;
                    }
                }
                if (updated > 0) HarvesterDB.SaveToFile();
                AppLogger.Log($"[База Даних] ✅ Перерахунок завершено. Оновлено {updated} серіалів.");
            });
            return Json(new { success = true });
        }

        [HttpPost("api/db/clear")]
        public ActionResult ClearDb() {
            if (!IsAuthorized()) return Unauthorized();
            HarvesterDB.ClearAll(); return Json(new { success = true });
        }

        [HttpPost("api/db/clear/all_balancers")]
        public ActionResult ClearAllBalancers() {
            if (!IsAuthorized()) return Unauthorized();
            foreach (var item in HarvesterDB.Cache.Values) { item.Balancers.Clear(); }
            HarvesterDB.SaveToFile();
            return Json(new { success = true });
        }

        /// <summary>
        /// Очистити дані одного балансера. scope: not_found — лише позначки NOT_FOUND (наступне відкриття картки шукатиме знову),
        /// found — знайдені плейлисти (посилання на сторінки лишаються), all — усе (плейлисти, NOT_FOUND і посилання).
        /// Без scope — як раніше: плейлисти й NOT_FOUND, посилання лишаються.
        /// </summary>
        [HttpPost("api/db/clear/balancer")]
        public ActionResult ClearSpecificBalancer([FromForm] string balancer, [FromForm] string scope = null) {
            if (!IsAuthorized()) return Unauthorized();
            int n = 0;
            foreach (var item in HarvesterDB.Cache.Values) {
                if (!item.Balancers.TryGetValue(balancer, out var v)) {
                    if (scope == "all" && item.IframeUrls.TryRemove(balancer, out _)) n++;
                    continue;
                }
                bool isNf = v == "NOT_FOUND";
                if (scope == "not_found" && !isNf) continue;
                if (scope == "found" && isNf) continue;
                item.Balancers.TryRemove(balancer, out _);
                if (scope == "all") item.IframeUrls.TryRemove(balancer, out _);
                n++;
            }
            HarvesterDB.SaveToFile();
            AppLogger.Log($"[База Даних] 🧹 {balancer}: очищено записів: {n} ({scope ?? "кеш"})");
            return Json(new { success = true, count = n });
        }

        [HttpPost("api/db/clear/balancer_full")]
        public ActionResult ClearSpecificBalancerFull([FromForm] string balancer) {
            if (!IsAuthorized()) return Unauthorized();
            foreach (var item in HarvesterDB.Cache.Values) {
                item.Balancers.TryRemove(balancer, out _);
                item.IframeUrls.TryRemove(balancer, out _);
            }
            HarvesterDB.SaveToFile();
            return Json(new { success = true });
        }

        public class SettingsPayload {
            public List<string> activeSites { get; set; }
            public Dictionary<string, bool> uakinoConfig { get; set; }
        }

        [HttpGet("api/settings")]
        public ActionResult GetSettingsData() {
            if (!IsAuthorized()) return Unauthorized();
            HarvesterConfig.Load();
            EnsureDefaultBalancers(HarvesterConfig.Sites);
            return Json(HarvesterConfig.Sites);
        }

        [HttpGet("api/domains")]
        public ActionResult GetDomains() {
            if (!IsAuthorized()) return Unauthorized();
            HarvesterConfig.Load();
            EnsureDefaultBalancers(HarvesterConfig.Sites);
            var keys = HarvesterConfig.Sites.Where(b => b.Key != "UAkinoTV").SelectMany(b => b.Value.Keys);
            return Json(HarvesterDomains.GetAll(keys));
        }

        [HttpPost("api/domains/save")]
        public ActionResult SaveDomains([FromBody] Dictionary<string, SiteAddress> payload) {
            if (!IsAuthorized()) return Unauthorized();
            if (payload == null) return BadRequest();
            var errors = HarvesterDomains.Save(payload);
            return Json(new { success = errors.Count == 0, errors });
        }

        [HttpPost("api/domains/check")]
        public async Task<ActionResult> CheckDomain([FromForm] string url) {
            if (!IsAuthorized()) return Unauthorized();
            string normalized = HarvesterDomains.Normalize(url);
            if (normalized == null) return Json(new { success = false, error = "Некоректна адреса" });
            var probe = await HarvesterDomains.ProbeAsync(normalized);
            return Json(new { success = probe.ok, status = probe.status, ms = probe.ms, error = probe.error, url = normalized });
        }

        [HttpPost("api/settings/save")]
        public ActionResult SaveSettingsData([FromBody] SettingsPayload payload) {
            if (!IsAuthorized()) return Unauthorized();
            if (payload == null) return BadRequest();

            var activeSites = payload.activeSites ?? new List<string>();
            EnsureDefaultBalancers(HarvesterConfig.Sites);

            foreach(var b in HarvesterConfig.Sites.Keys.ToList()) {
                if (b == "UAkinoTV") continue;
                foreach(var s in HarvesterConfig.Sites[b].Keys.ToList()) {
                    HarvesterConfig.Sites[b][s] = activeSites.Contains($"{b}|{s}");
                }
            }

            if (payload.uakinoConfig != null) {
                HarvesterConfig.Sites["UAkinoTV"] = payload.uakinoConfig;
            }

            HarvesterConfig.Save();

            bool uakinoEnabled = payload.uakinoConfig != null && payload.uakinoConfig.TryGetValue("enable_balancer", out bool e1) && e1;
            bool hideOthers = payload.uakinoConfig != null && payload.uakinoConfig.TryGetValue("hide_others", out bool e2) && e2;
            bool isHiding = uakinoEnabled && hideOthers;

            void SyncSearch(string name, bool isEnabled) {
                if (Shared.CoreInit.conf.online.with_search == null) Shared.CoreInit.conf.online.with_search = new System.Collections.Generic.HashSet<string>();
                if (isEnabled) {
                    if (!Shared.CoreInit.conf.online.with_search.Contains(name)) Shared.CoreInit.conf.online.with_search.Add(name);
                } else {
                    if (Shared.CoreInit.conf.online.with_search.Contains(name)) Shared.CoreInit.conf.online.with_search.Remove(name);
                }
            }

            bool IsEnabled(string name) {
                if (name == "UAkinoTV") return uakinoEnabled;
                if (isHiding) return false;
                if (HarvesterConfig.Sites.TryGetValue(name, out var cfg) && cfg.TryGetValue("enable_balancer", out bool en)) return en;
                return false;
            }

            SyncSearch("kmm_uakino", IsEnabled("UAkinoTV"));
            SyncSearch("kmm_tortuga", IsEnabled("Tortuga"));
            SyncSearch("kmm_ashdi", IsEnabled("ASHDI"));
            SyncSearch("kmm_uaflix", IsEnabled("UAflix"));
            SyncSearch("kmm_hdvbua", IsEnabled("Hdvbua"));
            SyncSearch("kmm_moviestape", IsEnabled("MoviesTape"));
            SyncSearch("kmm_dtube", IsEnabled("DTube"));
            SyncSearch("kmm_vidlink", IsEnabled("VidLink"));
            SyncSearch("kmm_1plus1", IsEnabled("1plus1"));
            SyncSearch("kmm_liveam", IsEnabled("Liveam"));
            SyncSearch("kmm_teleportal", IsEnabled("Teleportal"));
            foreach (var cb in CustomBalancers.All) CustomBalancers.SyncSearch(cb.Name, IsEnabled(cb.Name));

            return Json(new { success = true });
        }

        [HttpGet("api/tests")]
        public ActionResult GetTests() {
            if (!IsAuthorized()) return Unauthorized();
            TestTitlesManager.Load();
            return Json(TestTitlesManager.Titles);
        }

        [HttpPost("api/tests/save")]
        public ActionResult SaveTests([FromBody] List<TestTitle> titles) {
            if (!IsAuthorized()) return Unauthorized();
            if (titles != null) {
                TestTitlesManager.Titles = titles;
                TestTitlesManager.Save();
            }
            return Json(new { success = true });
        }

        [HttpPost("api/settings/check")]
        public async Task<ActionResult> CheckUrl([FromForm] string balancer, [FromForm] string url) {
            if (!IsAuthorized()) return Unauthorized();
            try {
                bool isFound = await TestTitlesManager.IsBalancerWorkingAsync(balancer, url);
                return Json(new { success = isFound });
            } catch {
                return Json(new { success = false });
            }
        }

        [HttpGet("api/logs")]
        public ActionResult GetLogsData() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(AppLogger.GetLogs());
        }

        [HttpPost("api/logs/clear")]
        public ActionResult ClearLogsData() {
            if (!IsAuthorized()) return Unauthorized();
            AppLogger.Clear(); return Json(new { success = true });
        }

        [HttpGet("api/scheduler/stats")]
        public ActionResult GetSchedulerStats() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(new {
                lastSchedulerRun = KMM.Harvester.SearchEngine.HarvesterScheduler.LastSchedulerRun,
                schedulerUpdatedCount = KMM.Harvester.SearchEngine.HarvesterScheduler.LastSchedulerUpdatedCount,
                schedulerUpdatedItems = KMM.Harvester.SearchEngine.HarvesterScheduler.LastSchedulerUpdatedItems,
                schedulerErrors = KMM.Harvester.SearchEngine.HarvesterScheduler.LastSchedulerErrors,
                schedulerErrorDetails = KMM.Harvester.SearchEngine.HarvesterScheduler.LastSchedulerErrorDetails,
                isSchedulerChecking = KMM.Harvester.SearchEngine.HarvesterScheduler.IsSchedulerChecking,

                lastCrawlerRun = KMM.Harvester.SearchEngine.HarvesterScheduler.LastCrawlerRun,
                crawlerAddedCount = KMM.Harvester.SearchEngine.HarvesterScheduler.LastCrawlerAddedCount,
                crawlerAddedItems = KMM.Harvester.SearchEngine.HarvesterScheduler.LastCrawlerAddedItems,
                crawlerErrors = KMM.Harvester.SearchEngine.HarvesterScheduler.LastCrawlerErrors,
                crawlerErrorDetails = KMM.Harvester.SearchEngine.HarvesterScheduler.LastCrawlerErrorDetails,
                isCrawlerRunning = KMM.Harvester.SearchEngine.HarvesterScheduler.IsCrawlerRunning,
                queueCount = KMM.Harvester.SearchEngine.HarvesterScheduler.GetQueueCount(),
                currentJob = ScanJobs.Current,
                currentJobStartedAt = ScanJobs.StartedAt,
                cooldowns = PoliteHandler.Cooldowns(),
                memFreeMb = MemoryGuard.AvailableMb(),
                memTotalMb = MemoryGuard.TotalMb(),
                moduleMb = System.GC.GetTotalMemory(false) / 1024 / 1024,

                lastBackupRun = HarvesterDB.GetLastBackupDate()
            });
        }

        [HttpPost("api/scheduler/run")]
        public ActionResult RunScheduler() {
            if (!IsAuthorized()) return Unauthorized();
            AppLogger.Log("[Scheduler] ⏱️ Запущено ручне оновлення.");
            System.Threading.Tasks.Task.Run(() => KMM.Harvester.SearchEngine.HarvesterScheduler.RunCheckAsync());
            return Json(new { success = true });
        }

        [HttpPost("api/scheduler/stop")]
        public ActionResult StopScheduler() {
            if (!IsAuthorized()) return Unauthorized();
            KMM.Harvester.SearchEngine.HarvesterScheduler.StopManualCheck();
            return Json(new { success = true });
        }

        [HttpPost("api/crawler/run")]
        public ActionResult RunCrawler([FromForm] string year, [FromForm] string type, [FromForm] string balancer) {
            if (!IsAuthorized()) return Unauthorized();
            string extraMsg = string.IsNullOrEmpty(balancer) ? "Всі балансери" : balancer;
            AppLogger.Log($"[Crawler] 🔍 Запущено масове сканування TMDb: {type} {year} року ({extraMsg}).");
            System.Threading.Tasks.Task.Run(() => KMM.Harvester.SearchEngine.HarvesterScheduler.CrawlTmdbAsync(year, type, balancer));
            return Json(new { success = true });
        }

        [HttpPost("api/crawler/run_single")]
        public ActionResult RunCrawlerSingle([FromForm] string year, [FromForm] string type, [FromForm] string balancer, [FromForm] long tmdbId, [FromForm] string imdbId, [FromForm] string titleUa, [FromForm] string titleEn) {
            if (!IsAuthorized()) return Unauthorized();
            int.TryParse(year, out int y);
            bool isTv = type == "tv";
            System.Threading.Tasks.Task.Run(async () => {
                KMM.Harvester.SearchEngine.HarvesterScheduler.SetCrawlerRunning(true);
                try {
                    bool found = await KMM.Harvester.SearchEngine.BruteForcer.SearchAsync(titleUa, titleEn, y, tmdbId, isTv, imdbId, "ignore_blocks", balancer);
                    if (found) {
                        var dbEntryToUpdate = HarvesterDB.GetEntry(tmdbId, isTv);
                        if (dbEntryToUpdate != null) {
                            if (!string.IsNullOrEmpty(imdbId)) dbEntryToUpdate.ImdbId = imdbId;
                            HarvesterDB.SaveToFile();
                        }
                    }
                    KMM.Harvester.SearchEngine.HarvesterScheduler.UpdateCsvItemScanDate(tmdbId);
                } finally {
                    KMM.Harvester.SearchEngine.HarvesterScheduler.SetCrawlerRunning(false);
                }
            });
            return Json(new { success = true });
        }

        [HttpGet("api/crawler/csv/queue")]
        public ActionResult GetCsvQueue() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(KMM.Harvester.SearchEngine.HarvesterScheduler.GetCsvBase());
        }

        [HttpPost("api/crawler/csv/add")]
        public async Task<IActionResult> AddCsvToQueue([FromForm] IFormFile file, [FromForm] string type) {
            if (!IsAuthorized()) return Unauthorized();

            if (file == null || file.Length == 0)
                return BadRequest("No file uploaded");

            var filePath = Path.GetTempFileName();
            using (var stream = new FileStream(filePath, FileMode.Create)) {
                await file.CopyToAsync(stream);
            }

            try {
                var (added, total) = KMM.Harvester.SearchEngine.HarvesterScheduler.AddCsvToBase(filePath, type);
                return Json(new { success = true, added = added, total = total });
            } finally {
                try { if (System.IO.File.Exists(filePath)) System.IO.File.Delete(filePath); } catch { }
            }
        }

        [HttpPost("api/crawler/csv/start")]
        public ActionResult StartCsvCrawler([FromForm] string balancer) {
            if (!IsAuthorized()) return Unauthorized();
            System.Threading.Tasks.Task.Run(() => KMM.Harvester.SearchEngine.HarvesterScheduler.ProcessCsvBaseAsync(balancer));
            return Json(new { success = true });
        }

        [HttpPost("api/crawler/csv/start_selected")]
        public ActionResult StartSelectedCsvCrawler([FromForm] string balancer, [FromForm] string targetIds) {
            if (!IsAuthorized()) return Unauthorized();
            var ids = string.IsNullOrEmpty(targetIds) ? new List<long>() : targetIds.Split(',').Select(x => long.Parse(x.Trim())).ToList();
            System.Threading.Tasks.Task.Run(() => KMM.Harvester.SearchEngine.HarvesterScheduler.ProcessCsvBaseAsync(balancer, ids));
            return Json(new { success = true });
        }

        [HttpPost("api/crawler/csv/clear")]
        public ActionResult ClearCsvQueue() {
            if (!IsAuthorized()) return Unauthorized();
            KMM.Harvester.SearchEngine.HarvesterScheduler.ClearCsvBase();
            return Json(new { success = true });
        }

        [HttpPost("api/crawler/csv/clear_selected")]
        public ActionResult ClearSelectedCsvQueue([FromForm] string targetIds) {
            if (!IsAuthorized()) return Unauthorized();
            var ids = string.IsNullOrEmpty(targetIds) ? new List<long>() : targetIds.Split(',').Select(x => long.Parse(x.Trim())).ToList();
            KMM.Harvester.SearchEngine.HarvesterScheduler.ClearCsvBaseSelected(ids);
            return Json(new { success = true });
        }

        [HttpGet("api/kinobaza/stats")]
        public ActionResult GetKinobazaStats() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(KMM.Harvester.SearchEngine.KinobazaSync.GetStats());
        }

        [HttpPost("api/kinobaza/run")]
        public ActionResult RunKinobaza([FromForm] string full) {
            if (!IsAuthorized()) return Unauthorized();
            if (KMM.Harvester.SearchEngine.KinobazaSync.IsRunning) return Json(new { success = false, busy = "kinobaza_sync" });
            if (ScanJobs.Current != null) return Json(new { success = false, busy = ScanJobs.Current });
            bool isFull = full == "true";
            AppLogger.Log($"[Kinobaza] ⏱️ Запущено вручну: {(isFull ? "повний імпорт" : "оновлення")}.");
            System.Threading.Tasks.Task.Run(() => KMM.Harvester.SearchEngine.KinobazaSync.RunAsync(isFull));
            return Json(new { success = true });
        }

        [HttpPost("api/kinobaza/stop")]
        public ActionResult StopKinobaza() {
            if (!IsAuthorized()) return Unauthorized();
            KMM.Harvester.SearchEngine.KinobazaSync.Stop();
            return Json(new { success = true });
        }

        [HttpPost("api/crawler/stop")]
        public ActionResult StopCrawler() {
            if (!IsAuthorized()) return Unauthorized();
            KMM.Harvester.SearchEngine.HarvesterScheduler.StopCrawler();
            StopBulkUpdate();
            return Json(new { success = true });
        }

        [HttpPost("api/backup/run")]
        public ActionResult RunBackup() {
            if (!IsAuthorized()) return Unauthorized();
            HarvesterDB.BackupDatabases();
            return Json(new { success = true });
        }

        [HttpPost("api/backup/restore")]
        public ActionResult RestoreBackup() {
            if (!IsAuthorized()) return Unauthorized();
            bool success = HarvesterDB.RestoreBackup();
            return Json(new { success = success });
        }
    }
}
