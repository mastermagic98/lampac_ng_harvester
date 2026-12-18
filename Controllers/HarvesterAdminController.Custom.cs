using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Core;
using KMM.Harvester.Extractors.Custom;

namespace KMM.Harvester.Controllers
{
    // Свої балансери: додаються, змінюються й перевіряються з адмінки, без змін у коді.
    public partial class HarvesterAdminController
    {
        private static readonly SemaphoreSlim _customTestLock = new SemaphoreSlim(1, 1);

        // Newtonsoft і явні імена полів: стандартний серіалізатор NG відкидає false/0, а форма їх потребує.
        private ContentResult NJson(object o) => Content(JsonConvert.SerializeObject(o), "application/json; charset=utf-8");

        private async Task<JObject> ReadJsonBody() {
            using var reader = new StreamReader(Request.Body);
            string body = await reader.ReadToEndAsync();
            try { return JObject.Parse(body); } catch { return null; }
        }

        [HttpGet("api/custom")]
        public ActionResult CustomList() {
            if (!IsAuthorized()) return Unauthorized();
            return NJson(CustomBalancers.All);
        }

        /// <summary>Тіло: { "original": "старе ім'я або порожньо", "balancer": { ... } }.</summary>
        [HttpPost("api/custom/save")]
        public async Task<ActionResult> CustomSave() {
            if (!IsAuthorized()) return Unauthorized();
            var j = await ReadJsonBody();
            var b = j?["balancer"]?.ToObject<CustomBalancer>();
            if (b == null) return NJson(new { success = false, errors = new[] { "Порожній запит" } });
            HarvesterConfig.Load();
            var errors = CustomBalancers.Upsert(b, j["original"]?.ToString());
            return NJson(new { success = errors.Count == 0, errors });
        }

        [HttpPost("api/custom/delete")]
        public ActionResult CustomDelete([FromForm] string name) {
            if (!IsAuthorized()) return Unauthorized();
            HarvesterConfig.Load();
            return NJson(new { success = CustomBalancers.Delete(name ?? "") });
        }

        /// <summary>
        /// Пробний пошук одного фільму на одному сайті за описом з форми (його можна ще не зберігати).
        /// У базу нічого не пише. Тіло: { balancer, domain, title, orig, year, imdb, tmdb, isTv }.
        /// </summary>
        [HttpPost("api/custom/test")]
        public async Task<ActionResult> CustomTest() {
            if (!IsAuthorized()) return Unauthorized();
            var j = await ReadJsonBody();
            var b = j?["balancer"]?.ToObject<CustomBalancer>();
            if (b == null) return NJson(new { success = false, errors = new[] { "Порожній запит" } });

            // Ім'я для тесту може бути ще не задане — перевіряємо решту полів.
            if (string.IsNullOrWhiteSpace(b.Name)) b.Name = "Test";
            var errors = CustomBalancers.Validate(b, null).Where(e => !e.StartsWith("Назва")).ToList();
            if (errors.Count > 0) return NJson(new { success = false, errors });

            string domain = HarvesterDomains.Normalize(j["domain"]?.ToString() ?? b.Sites.FirstOrDefault() ?? "");
            if (domain == null) return NJson(new { success = false, errors = new[] { "Некоректна адреса сайту" } });

            string title = j["title"]?.ToString() ?? "";
            string orig = j["orig"]?.ToString() ?? "";
            int year = j["year"]?.Type == JTokenType.Integer ? j["year"].Value<int>() : (int.TryParse(j["year"]?.ToString(), out int y) ? y : 0);
            long tmdb = long.TryParse(j["tmdb"]?.ToString(), out long t) ? t : 0;
            string imdb = (j["imdb"]?.ToString() ?? "").Trim();
            bool isTv = j["isTv"]?.Type == JTokenType.Boolean && j["isTv"].Value<bool>();
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(orig) && string.IsNullOrWhiteSpace(imdb))
                return NJson(new { success = false, errors = new[] { "Вкажіть назву або IMDb фільму для перевірки" } });

            if (!await _customTestLock.WaitAsync(TimeSpan.FromSeconds(1)))
                return NJson(new { success = false, errors = new[] { "Уже йде інша перевірка, спробуйте за хвилину" } });
            try {
                using var client = ScanHttp.CreateClient(TimeSpan.FromSeconds(15));
                var ex = new CustomExtractor(client, b);
                string cleanTitle = Regex.Replace((title ?? "").ToLower(), @"[^\w\sа-яієїґ]", "").Trim();

                var queries = new List<string>();
                if (b.SearchByImdb && imdb.StartsWith("tt")) queries.Add(imdb);
                if (b.SearchByTitle) {
                    if (!string.IsNullOrWhiteSpace(orig)) queries.Add(orig.Trim());
                    if (!string.IsNullOrWhiteSpace(title) && title.Trim() != orig.Trim()) queries.Add(title.Trim());
                }

                var trace = new List<string>();
                CustomResult found = null;
                foreach (var q in queries.Distinct()) {
                    var r = await ex.RunAsync(domain, q, year, tmdb, title, orig, isTv, imdb, cleanTitle);
                    trace.AddRange(r.Trace);
                    if (r.Found) { found = r; break; }
                }
                AppLogger.Log($"[Custom] 🧪 Перевірка {b.Name} на {domain}: {(found != null ? "знайдено" : "не знайдено")}");
                string preview = found?.Data;
                if (preview != null && preview.Length > 600) preview = preview.Substring(0, 600) + "…";
                return NJson(new { success = true, found = found != null, page = found?.PageUrl, iframe = found?.IframeUrl, data = preview, trace });
            } finally { _customTestLock.Release(); }
        }
    }
}
