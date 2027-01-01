using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using KMM.Harvester.Core;
using KMM.Harvester.SearchEngine;

namespace KMM.Harvester.Controllers
{
    // Календар серій: вихід оригіналу (getshows.io / TMDb) і поява українською на сайтах.
    public partial class HarvesterAdminController
    {
        [HttpGet("api/calendar")]
        public ActionResult CalendarData() {
            if (!IsAuthorized()) return Unauthorized();
            var now = DateTime.UtcNow;
            var rows = HarvesterDB.Cache.Values.Where(x => x.Type == "TV" && x.Calendar != null && x.Calendar.Count > 0).SelectMany(item => {
                // playlist — видно, які серії є; link — є лише посилання на плеєр; none — серіалу немає на сайтах.
                string sites = UaEpisodes.HasPlaylist(item) ? "playlist"
                    : item.Balancers.Values.Any(v => !string.IsNullOrWhiteSpace(v) && v != "NOT_FOUND") ? "link" : "none";
                double? delay = TvCalendar.DubDelayDays(item);
                return item.Calendar.Where(e => e.AirTime <= now.AddDays(90)).Select(e => {
                    DateTime? expected = !e.Ua && delay.HasValue ? e.AirTime.AddDays(delay.Value) : null;
                    return new {
                        tmdbId = item.TmdbId, getshows = item.CalendarFromGetShows, title = item.TitleUa ?? item.OriginalTitle, sites,
                        s = e.S, e = e.E, mark = e.Mark, date = e.Date,
                        sort = new DateTimeOffset(e.AirTime).ToUnixTimeMilliseconds(), aired = e.AirTime <= now,
                        awaiting = !e.Ua && e.AirTime <= now && e.AirTime >= now.AddDays(-TvCalendar.AwaitDays),
                        ua = e.Ua, uaAt = e.UaAt, expected = expected > now ? expected : null
                    };
                });
            }).ToList();
            return Json(new { rows, lastRun = HarvesterDB.Cache.Values.Max(x => x.CalendarCheckedAt) });
        }

        [HttpPost("api/calendar/run")]
        public async Task<ActionResult> CalendarRun() {
            if (!IsAuthorized()) return Unauthorized();
            string error = await CalendarSync.RunAsync();
            return Json(new { success = error == null, error });
        }
    }
}
