using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc;
using Shared;
using KMM.Harvester.Core;

namespace KMM.Harvester.Controllers
{
    /// <summary>
    /// Прапор України на картках Lampa за базою harvester.
    /// /harvester/nightingale.js     — плагін Lampa.
    /// /harvester/nightingale/flags  — ids=movie-157336,tv-1396 → {"movie-157336":1,"tv-1396":0}; значення див. у UaFlag.
    /// </summary>
    public class HarvesterNightingaleController : Controller
    {
        const int MaxIds = 100;

        [HttpGet]
        [Route("harvester/nightingale.js")]
        public ActionResult PluginJs()
        {
            Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            string js = NightingalePlugin.Script.Replace("{localhost}", CoreInit.Host(HttpContext));
            return Content(js, "application/javascript; charset=utf-8");
        }

        [HttpGet]
        [Route("harvester/nightingale/flags")]
        public ActionResult Flags(string ids)
        {
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["Access-Control-Allow-Origin"] = "*";

            var result = new Dictionary<string, int>();
            foreach (string key in (ids ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (result.Count >= MaxIds) break;
                int dash = key.IndexOf('-');
                if (dash < 1 || !long.TryParse(key.AsSpan(dash + 1), out long id) || id <= 0) continue;

                string kind = key.Substring(0, dash);
                if (kind != "movie" && kind != "tv") continue;
                result[key] = UaFlag.Check(id, kind == "tv");
            }
            return Json(result);
        }
    }
}
