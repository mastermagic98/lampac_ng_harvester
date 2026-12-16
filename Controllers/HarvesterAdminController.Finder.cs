using System;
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
    }
}
