using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json.Linq;
using Shared;
using KMM.Harvester.Core;

namespace KMM.Harvester.Controllers
{
    /// <summary>
    /// Модуль «Особи» для Lampa.
    /// /harvester/persons.js               — плагін.
    /// /harvester/persons/home             — рядки головної сторінки.
    /// /harvester/persons/list?page=1      — усі люди; filter=actor|director|female|male|ua.
    /// /harvester/persons/search?query=    — пошук за ім'ям.
    /// /harvester/persons/info?id=17419    — біографія і фільмографія.
    /// </summary>
    public class HarvesterPersonsController : Controller
    {
        [HttpGet]
        [Route("harvester/persons.js")]
        public ActionResult PluginJs()
        {
            Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            return Content(PersonsPlugin.Script.Replace("{localhost}", CoreInit.Host(HttpContext)), "application/javascript; charset=utf-8");
        }

        [HttpGet]
        [Route("harvester/persons/home")]
        public Task<ActionResult> Home() => Reply(Persons.Home);

        [HttpGet]
        [Route("harvester/persons/list")]
        public Task<ActionResult> List(string filter, int page = 1) => Reply(() => Persons.List(filter, Math.Clamp(page, 1, 500)));

        [HttpGet]
        [Route("harvester/persons/search")]
        public Task<ActionResult> Search(string query)
        {
            query = query?.Trim();
            if (string.IsNullOrEmpty(query) || query.Length > 100) return Task.FromResult<ActionResult>(BadRequest());
            return Reply(() => Persons.Search(query));
        }

        [HttpGet]
        [Route("harvester/persons/info")]
        public Task<ActionResult> Info(long id) =>
            id <= 0 ? Task.FromResult<ActionResult>(BadRequest()) : Reply(() => Persons.Info(id));

        async Task<ActionResult> Reply(Func<Task<JObject>> load)
        {
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            JObject json = null;
            try { json = await load(); }
            catch (Exception ex) { Console.WriteLine("KMM.Harvester persons: " + ex.Message); }
            if (json == null) return StatusCode(502);
            return Content(json.ToString(Newtonsoft.Json.Formatting.None), "application/json; charset=utf-8");
        }
    }
}
