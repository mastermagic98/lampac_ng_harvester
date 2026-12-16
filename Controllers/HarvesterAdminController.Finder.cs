using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using KMM.Harvester.Core;
using KMM.Harvester.SearchEngine.SourceFinder;

namespace KMM.Harvester.Controllers
{
    // Пошук джерел: перевірка сайтів з українським контентом (який балансер, як шукати, чи грає).
    public partial class HarvesterAdminController
    {
        private static readonly SemaphoreSlim _finderCheckLock = new SemaphoreSlim(2, 2);

        [HttpGet("api/finder/results")]
        public ActionResult FinderResults() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(SourceFinderStore.All());
        }

        /// <summary>Перевірити один сайт вручну і зберегти результат у таблицю.</summary>
        [HttpPost("api/finder/check")]
        public async Task<ActionResult> FinderCheck([FromForm] string domain) {
            if (!IsAuthorized()) return Unauthorized();
            if (HarvesterDomains.Normalize(domain) == null) return Json(new { success = false, error = "Некоректна адреса" });
            if (!await _finderCheckLock.WaitAsync(TimeSpan.FromSeconds(1))) return Json(new { success = false, error = "Уже йдуть дві перевірки, спробуйте пізніше" });
            try {
                AppLogger.Log($"[Finder] 🔎 Перевірка сайту {domain}");
                using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4))) {
                    var res = await SiteProbe.CheckAsync(domain, null, cts.Token);
                    SourceFinderStore.Put(res);
                    AppLogger.Log($"[Finder] {res.Domain}: {res.Status} — {res.Note}");
                    return Json(new { success = true, result = res });
                }
            } finally { _finderCheckLock.Release(); }
        }

        /// <summary>Приховати рядок (або повернути: dismissed=false).</summary>
        [HttpPost("api/finder/dismiss")]
        public ActionResult FinderDismiss([FromForm] string domain, [FromForm] bool dismissed = true) {
            if (!IsAuthorized()) return Unauthorized();
            SourceFinderStore.Load();
            if (string.IsNullOrEmpty(domain) || !SourceFinderStore.Items.TryGetValue(BalancerFingerprints.HostOf(HarvesterDomains.DefaultUrl(domain)), out var c))
                return Json(new { success = false });
            c.Dismissed = dismissed;
            SourceFinderStore.Save();
            return Json(new { success = true });
        }

        [HttpGet("api/finder/status")]
        public ActionResult FinderStatus() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(new {
                isRunning = WebDiscovery.IsRunning,
                lastRun = WebDiscovery.LastRun,
                stage = WebDiscovery.Stage,
                current = WebDiscovery.CurrentDomain,
                total = WebDiscovery.Total,
                done = WebDiscovery.Done,
                canAdd = WebDiscovery.FoundCanAdd,
                needsExtractor = WebDiscovery.FoundNeedsExtractor,
                errors = WebDiscovery.Errors.ToList()
            });
        }

        [HttpPost("api/finder/run")]
        public ActionResult FinderRun() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(new { success = WebDiscovery.Start() });
        }

        [HttpPost("api/finder/stop")]
        public ActionResult FinderStop() {
            if (!IsAuthorized()) return Unauthorized();
            WebDiscovery.Stop();
            return Json(new { success = true });
        }

        private const string KeyMask = "••••••";

        [HttpGet("api/finder/settings")]
        public ActionResult FinderGetSettings() {
            if (!IsAuthorized()) return Unauthorized();
            var s = FinderSettings.Current;
            string key = s.BraveApiKey ?? "";
            return Json(new {
                braveApiKey = key.Length > 4 ? KeyMask + key.Substring(key.Length - 4) : "",
                useDuckDuckGo = s.UseDuckDuckGo,
                queries = s.Queries,
                maxCandidates = s.MaxCandidates,
                recheckDays = s.RecheckDays,
                excludeDomains = s.ExcludeDomains
            });
        }

        public class FinderSettingsPayload {
            public string braveApiKey { get; set; }
            public bool useDuckDuckGo { get; set; } = true;
            public List<string> queries { get; set; }
            public int maxCandidates { get; set; } = 40;
            public int recheckDays { get; set; } = 14;
            public List<string> excludeDomains { get; set; }
        }

        [HttpPost("api/finder/settings")]
        public ActionResult FinderSaveSettings([FromBody] FinderSettingsPayload p) {
            if (!IsAuthorized()) return Unauthorized();
            if (p == null) return BadRequest();
            var old = FinderSettings.Current;
            string key = (p.braveApiKey ?? "").Trim();
            if (key.StartsWith(KeyMask)) key = old.BraveApiKey; // ключ не змінювали
            FinderSettings.Save(new FinderSettings {
                BraveApiKey = key,
                UseDuckDuckGo = p.useDuckDuckGo,
                Queries = (p.queries ?? new List<string>()).Select(q => q?.Trim()).Where(q => !string.IsNullOrEmpty(q)).Distinct().ToList(),
                MaxCandidates = Math.Clamp(p.maxCandidates, 1, 500),
                RecheckDays = Math.Clamp(p.recheckDays, 0, 365),
                ExcludeDomains = (p.excludeDomains ?? new List<string>()).Select(d => d?.Trim()).Where(d => !string.IsNullOrEmpty(d)).Distinct().ToList()
            });
            return Json(new { success = true });
        }

        /// <summary>Додати знайдений сайт у config.json балансера (лише за рішенням адміна).</summary>
        [HttpPost("api/finder/add")]
        public ActionResult FinderAdd([FromForm] string domain, [FromForm] string balancer) {
            if (!IsAuthorized()) return Unauthorized();
            var fp = BalancerFingerprints.All.FirstOrDefault(f => f.ConfigKey == balancer && f.AcceptsNewSites);
            if (fp == null) return Json(new { success = false, error = "У цей балансер сайти не додаються" });
            string host = BalancerFingerprints.HostOf(HarvesterDomains.DefaultUrl(domain ?? ""));
            if (HarvesterDomains.Normalize(host) == null) return Json(new { success = false, error = "Некоректна адреса" });

            HarvesterConfig.Load();
            EnsureDefaultBalancers(HarvesterConfig.Sites);
            if (!HarvesterConfig.Sites.TryGetValue(balancer, out var sites)) HarvesterConfig.Sites[balancer] = sites = new Dictionary<string, bool>();
            sites[host] = true;
            HarvesterConfig.Save();

            SourceFinderStore.Load();
            if (SourceFinderStore.Items.TryGetValue(host, out var c)) {
                if (!c.AlreadyIn.Contains(balancer)) c.AlreadyIn.Add(balancer);
                if (!c.AddableTo.Any()) { c.Status = "known"; c.Note = "Уже є в: " + string.Join(", ", c.AlreadyIn); }
                SourceFinderStore.Save();
            }
            AppLogger.Log($"[Finder] ➕ {host} додано в {balancer}");
            return Json(new { success = true });
        }
    }
}
