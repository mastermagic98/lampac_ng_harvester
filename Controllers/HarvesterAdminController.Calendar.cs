using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using KMM.Harvester.Core;
using KMM.Harvester.SearchEngine;

namespace KMM.Harvester.Controllers
{
    // Календар серій: вихід оригіналу (TVmaze / TMDb) і поява українською на сайтах.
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
                        tmdbId = item.TmdbId, tvMazeId = item.TvMazeId, title = item.TitleUa ?? item.OriginalTitle, sites,
                        s = e.S, e = e.E, name = e.Name, date = e.Date, airUtc = e.AirUtc,
                        sort = new DateTimeOffset(e.AirTime).ToUnixTimeMilliseconds(), aired = e.AirTime <= now,
                        awaiting = !e.Ua && e.AirTime <= now && e.AirTime >= now.AddDays(-TvCalendar.AwaitDays),
                        ua = e.Ua, uaAt = e.UaAt, expected = expected > now ? expected : null
                    };
                });
            }).ToList();
            return Json(new { rows, status = CalendarStatusObject() });
        }

        [HttpGet("api/calendar/status")]
        public ActionResult CalendarStatus() {
            if (!IsAuthorized()) return Unauthorized();
            return Json(CalendarStatusObject());
        }

        private static object CalendarStatusObject() => new {
            isRunning = CalendarSync.IsRunning, done = CalendarSync.Done, total = CalendarSync.Total, error = CalendarSync.LastError,
            lastRun = HarvesterDB.Cache.Values.Max(x => x.CalendarCheckedAt)
        };

        [HttpPost("api/calendar/run")]
        public ActionResult CalendarRun() {
            if (!IsAuthorized()) return Unauthorized();
            if (!CalendarSync.IsRunning) Task.Run(() => CalendarSync.RunAsync(force: true));
            return Json(new { success = true });
        }

        [HttpPost("api/calendar/stop")]
        public ActionResult CalendarStop() {
            if (!IsAuthorized()) return Unauthorized();
            CalendarSync.Stop();
            return Json(new { success = true });
        }
    }
}
