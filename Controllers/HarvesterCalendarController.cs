using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using KMM.Harvester.Core;

namespace KMM.Harvester.Controllers
{
    /// <summary>
    /// «Календар» для Lampa: вихід усіх серіалів і фільмів на 30 днів.
    /// /harvester/calendar.js                     — плагін.
    /// /harvester/calendar/days?from=2027-01-01   — по днях: кількість і перші назви; {"building":true,...}, поки календар збирається.
    /// /harvester/calendar/day?date=2027-01-01    — усі виходи дня.
    /// </summary>
    public class HarvesterCalendarController : Controller
    {
        [HttpGet]
        [Route("harvester/calendar.js")]
        public ActionResult PluginJs() {
            Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            return Content(CalendarPlugin.Script.Replace("{localhost}", CoreInit.Host(HttpContext)), "application/javascript; charset=utf-8");
        }

        [HttpGet]
        [Route("harvester/calendar/days")]
        public ActionResult Days(string from) {
            if (!DateTime.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) return BadRequest();
            var all = ReleaseCalendar.Get();
            if (all == null) return Reply(new JObject { ["building"] = ReleaseCalendar.IsBuilding, ["done"] = ReleaseCalendar.Done, ["total"] = ReleaseCalendar.Total });

            var days = new JArray();
            for (int i = 0; i < ReleaseCalendar.Days; i++) {
                string date = start.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var items = all.TryGetValue(date, out var list) ? Sorted(list) : new List<(ReleaseCalendar.Item item, bool ua)>();
                days.Add(new JObject { ["date"] = date, ["count"] = items.Count, ["top"] = new JArray(items.Take(3).Select(x => x.item.Title)) });
            }
            return Reply(new JObject { ["days"] = days });
        }

        [HttpGet]
        [Route("harvester/calendar/day")]
        public ActionResult Day(string date) {
            var all = ReleaseCalendar.Get();
            if (string.IsNullOrEmpty(date) || all == null || !all.TryGetValue(date, out var list)) return Reply(new JObject { ["results"] = new JArray() });
            return Reply(new JObject { ["results"] = new JArray(Sorted(list).Select(x => {
                var o = JObject.FromObject(x.item, JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
                o.Remove("weight");
                o["ua"] = x.ua;
                return o;
            })) });
        }

        /// <summary>Спершу те, що harvester уже має українською, далі за популярністю.</summary>
        private static List<(ReleaseCalendar.Item item, bool ua)> Sorted(List<ReleaseCalendar.Item> list) =>
            list.Select(x => (item: x, ua: UaFlag.Check(x.Id, x.Type == "tv") == UaFlag.Found))
                .OrderByDescending(x => x.ua).ThenByDescending(x => x.item.Weight).ToList();

        private ActionResult Reply(JObject json) {
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            return Content(json.ToString(Formatting.None), "application/json; charset=utf-8");
        }
    }
}
