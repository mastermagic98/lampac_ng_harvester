using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Shared;
using KMM.Harvester.Core;

namespace KMM.Harvester.Controllers
{
    /// <summary>
    /// Завантаження на пристрій (телефон, комп'ютер) для перегляду, коли немає світла й інтернету.
    /// /harvester/download.js        — плагін Lampa: «Завантажити на пристрій» і «Завантажити сезон» у меню серії чи фільму (довге натискання).
    /// /harvester/download           — один фільм або серія, файл MP4 вибраної якості (720p, 1080p).
    /// /harvester/download/season    — сезон одним ZIP-архівом (серії йдуть по черзі) або сторінка з посиланнями на кожну серію.
    /// /harvester/download/episode   — одна серія зі сторінки сезону.
    /// </summary>
    public class HarvesterDownloadController : Controller
    {
        [HttpGet]
        [Route("harvester/download.js")]
        public ActionResult PluginJs()
        {
            Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            string js = DownloadPlugin.Script.Replace("{localhost}", CoreInit.Host(HttpContext));
            return Content(js, "application/javascript; charset=utf-8");
        }

        [HttpGet]
        [Route("harvester/download/status")]
        public ActionResult Status()
        {
            var c = OfflineDownload.Conf;
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            return Json(new { enable = c.enable, active = OfflineDownload.Active, max = c.max_parallel, quality = c.default_quality });
        }

        #region Один файл
        [HttpGet]
        [Route("harvester/download")]
        public async Task Download(string u, int q = 0, string name = null)
        {
            var conf = OfflineDownload.Conf;
            if (!conf.enable) { await Fail(403, "Завантаження вимкнено в налаштуваннях модуля"); return; }

            var src = OfflineDownload.ToLocal(u, HttpContext);
            if (src.Error != null) { await Fail(400, src.Error); return; }

            await SendOne(src.Url, q > 0 ? q : conf.default_quality, name);
        }

        [HttpGet]
        [Route("harvester/download/episode")]
        public async Task Episode(string src, int i, int q = 0, string name = null)
        {
            var conf = OfflineDownload.Conf;
            if (!conf.enable) { await Fail(403, "Завантаження вимкнено в налаштуваннях модуля"); return; }
            int wanted = q > 0 ? q : conf.default_quality;

            var (list, error) = await OfflineDownload.SeasonEpisodes(src, HttpContext, HttpContext.RequestAborted);
            if (error != null) { await Fail(502, error); return; }
            if (i < 0 || i >= list.Count) { await Fail(404, "Немає такої серії"); return; }

            var ep = list[i];
            var local = OfflineDownload.ToLocal(ep.Pick(wanted), HttpContext, trusted: true);
            if (local.Error != null) { await Fail(502, local.Error); return; }

            await SendOne(local.Url, wanted, EpisodeName(name, ep));
        }

        async Task SendOne(string localUrl, int wanted, string name)
        {
            var conf = OfflineDownload.Conf;
            var ct = HttpContext.RequestAborted;

            if (!OfflineDownload.TryEnter())
            {
                await Fail(429, $"Сервер уже завантажує {conf.max_parallel} відео одночасно. Спробуйте за кілька хвилин.");
                return;
            }

            var sw = Stopwatch.StartNew();
            string fileName = null;
            try
            {
                var plan = await OfflineDownload.BuildPlan(localUrl, wanted, ct);
                if (plan.Error != null) { await Fail(502, plan.Error); return; }

                string label = plan.Height > 0 ? $"{plan.Height}p" : (wanted + "p");
                fileName = OfflineDownload.SafeFileName(string.IsNullOrWhiteSpace(name) ? "video" : $"{name} [{label}]", "mp4");

                var r = await OfflineDownload.Pump(plan, name, () =>
                {
                    AppLogger.Log($"[Download] ⬇️ Старт: {fileName} ({plan.Audio.Count} дор. звуку), активних: {OfflineDownload.Active}");
                    Response.StatusCode = 200;
                    Response.ContentType = "video/mp4";
                    FileHeaders(fileName);
                    return Task.FromResult(Response.Body);
                }, ct);

                if (!r.Started)
                {
                    AppLogger.Log($"[Download] ❌ {fileName}: {r.Error}");
                    if (!ct.IsCancellationRequested) await Fail(502, r.Error);
                }
                else if (r.Error != null)
                    AppLogger.Log($"[Download] ⚠️ {fileName}: {r.Error}, віддано {Mb(r.Sent)}");
                else
                    AppLogger.Log($"[Download] ✅ {fileName}: {Mb(r.Sent)} за {sw.Elapsed:hh\\:mm\\:ss}");
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is IOException)
            {
                AppLogger.Log($"[Download] ⏹ Перервано: {fileName}");
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[Download] ❌ {fileName}: {ex.Message}");
                if (!Response.HasStarted) await Fail(500, ex.Message);
            }
            finally
            {
                OfflineDownload.Leave();
            }
        }
        #endregion

        #region Сезон
        [HttpGet]
        [Route("harvester/download/season")]
        public async Task Season(string src, int q = 0, string name = null, string mode = "page")
        {
            var conf = OfflineDownload.Conf;
            if (!conf.enable) { await Fail(403, "Завантаження вимкнено в налаштуваннях модуля"); return; }
            int wanted = q > 0 ? q : conf.default_quality;
            var ct = HttpContext.RequestAborted;

            var (list, error) = await OfflineDownload.SeasonEpisodes(src, HttpContext, ct);
            if (error != null) { await Fail(502, error); return; }

            int seasonNum = list.Select(x => x.Season).FirstOrDefault(x => x > 0);
            string show = string.IsNullOrWhiteSpace(name) ? "Серіал" : name.Trim();
            string seasonTitle = $"{show} S{seasonNum:00}";

            if (mode != "zip")
            {
                await Page(src, list, show, seasonTitle);
                return;
            }

            if (!OfflineDownload.TryEnter())
            {
                await Fail(429, $"Сервер уже завантажує {conf.max_parallel} відео одночасно. Спробуйте за кілька хвилин.");
                return;
            }

            string zipName = OfflineDownload.SafeFileName($"{seasonTitle} [{wanted}p]", "zip");
            var sw = Stopwatch.StartNew();
            long total = 0;
            int ok = 0;
            try
            {
                // ZipArchive пише частину заголовків синхронно; для цього запиту дозволяємо так писати у відповідь.
                var bodyControl = HttpContext.Features.Get<IHttpBodyControlFeature>();
                if (bodyControl != null) bodyControl.AllowSynchronousIO = true;

                Response.StatusCode = 200;
                Response.ContentType = "application/zip";
                FileHeaders(zipName);
                AppLogger.Log($"[Download] 📦 Старт сезону: {zipName}, серій: {list.Count}");

                using (var zip = new ZipArchive(Response.Body, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
                {
                    var notes = new StringBuilder();
                    for (int i = 0; i < list.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var ep = list[i];
                        string epName = EpisodeName(show, ep);
                        string why = null;

                        var local = OfflineDownload.ToLocal(ep.Pick(wanted), HttpContext, trusted: true);
                        if (local.Error != null) why = local.Error;
                        else
                        {
                            var plan = await OfflineDownload.BuildPlan(local.Url, wanted, ct);
                            if (plan.Error != null) why = plan.Error;
                            else
                            {
                                string label = plan.Height > 0 ? $"{plan.Height}p" : wanted + "p";
                                string entryName = OfflineDownload.SafeFileName($"{epName} [{label}]", "mp4");
                                Stream entryStream = null;
                                try
                                {
                                    var r = await OfflineDownload.Pump(plan, epName, () =>
                                    {
                                        // Відео вже стиснене, тож без стиснення: менше навантаження і та сама вага.
                                        entryStream = zip.CreateEntry(entryName, CompressionLevel.NoCompression).Open();
                                        return Task.FromResult(entryStream);
                                    }, ct);
                                    total += r.Sent;
                                    if (!r.Started) why = r.Error;
                                    else if (r.Error != null) { ok++; notes.AppendLine($"{entryName}: можливо, не повністю. {r.Error}"); }
                                    else ok++;
                                }
                                finally
                                {
                                    entryStream?.Dispose();
                                }
                            }
                        }

                        if (why != null)
                        {
                            notes.AppendLine($"{epName}: не завантажено. {why}");
                            AppLogger.Log($"[Download] ⚠️ {epName}: {why}");
                        }
                    }

                    if (notes.Length > 0)
                    {
                        using var w = new StreamWriter(zip.CreateEntry("_помилки.txt", CompressionLevel.Optimal).Open(), new UTF8Encoding(true));
                        w.Write(notes.ToString());
                    }
                }
                await Response.Body.FlushAsync(ct);
                AppLogger.Log($"[Download] ✅ {zipName}: {ok} з {list.Count} серій, {Mb(total)} за {sw.Elapsed:hh\\:mm\\:ss}");
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is IOException)
            {
                AppLogger.Log($"[Download] ⏹ Перервано: {zipName}, віддано {Mb(total)}");
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[Download] ❌ {zipName}: {ex.Message}");
                if (!Response.HasStarted) await Fail(500, ex.Message);
            }
            finally
            {
                OfflineDownload.Leave();
            }
        }

        async Task Page(string src, System.Collections.Generic.List<OfflineDownload.Episode> list, string show, string seasonTitle)
        {
            string H(string s) => WebUtility.HtmlEncode(s ?? "");
            string E(string s) => Uri.EscapeDataString(s ?? "");
            string host = CoreInit.Host(HttpContext);

            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html><html lang=\"uk\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
            sb.Append($"<title>{H(seasonTitle)}</title><style>");
            sb.Append("body{font-family:system-ui,sans-serif;background:#16181d;color:#eee;margin:0 auto;padding:16px;max-width:720px}");
            sb.Append("h1{font-size:20px;margin:0 0 4px}p{color:#aaa;font-size:14px;line-height:1.4}");
            sb.Append(".q a{display:inline-block;margin:0 8px 8px 0;padding:10px 14px;border-radius:8px;background:#2f855a;color:#fff;text-decoration:none}");
            sb.Append("ul{list-style:none;padding:0}li{display:flex;justify-content:space-between;align-items:center;padding:10px 0;border-bottom:1px solid #2a2d35}");
            sb.Append("li a{color:#90cdf4;margin-left:14px;text-decoration:none;white-space:nowrap}");
            sb.Append("</style></head><body>");
            sb.Append($"<h1>{H(seasonTitle)}</h1><p>Серій: {list.Count}. Кожна серія завантажується окремим файлом MP4 з усіма озвучками, що є в потоці. Сервер віддає до {OfflineDownload.Conf.max_parallel} файлів одночасно, тож запускайте наступні, коли попередні завершаться.</p><ul>");

            for (int i = 0; i < list.Count; i++)
            {
                var ep = list[i];
                string epTitle = string.IsNullOrWhiteSpace(ep.Title) ? $"Серія {ep.Number}" : ep.Title;
                sb.Append($"<li><span>{H(epTitle)}</span><span>");
                foreach (int q in new[] { 1080, 720 })
                    sb.Append($"<a href=\"{host}/harvester/download/episode?i={i}&amp;q={q}&amp;name={E(show)}&amp;src={E(src)}\" download>{q}p</a>");
                sb.Append("</span></li>");
            }

            sb.Append("</ul><p>Або весь сезон одним архівом (серії завантажуються по черзі в одному файлі). Зручно на комп'ютері; на телефоні архів займає стільки ж місця, скільки серії, і його треба розпакувати.</p><div class=\"q\">");
            foreach (int q in new[] { 1080, 720 })
                sb.Append($"<a href=\"{host}/harvester/download/season?mode=zip&amp;q={q}&amp;name={E(show)}&amp;src={E(src)}\">Сезон одним ZIP, {q}p</a>");
            sb.Append("</div></body></html>");

            Response.StatusCode = 200;
            Response.ContentType = "text/html; charset=utf-8";
            Response.Headers["Cache-Control"] = "no-store";
            await Response.WriteAsync(sb.ToString());
        }

        static string EpisodeName(string show, OfflineDownload.Episode ep)
        {
            string s = string.IsNullOrWhiteSpace(show) ? "Серія" : show.Trim();
            return $"{s} S{Math.Max(ep.Season, 0):00}E{ep.Number:00}";
        }
        #endregion

        void FileHeaders(string fileName)
        {
            Response.Headers["Content-Disposition"] = OfflineDownload.ContentDisposition(fileName);
            Response.Headers["Accept-Ranges"] = "none";
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["X-Accel-Buffering"] = "no";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            Response.Headers["Access-Control-Expose-Headers"] = "Content-Disposition";
        }

        static string Mb(long bytes) => $"{bytes / 1048576.0:0.0} МБ";

        async Task Fail(int code, string message)
        {
            if (Response.HasStarted) return;
            Response.StatusCode = code;
            Response.ContentType = "text/plain; charset=utf-8";
            Response.Headers["Access-Control-Allow-Origin"] = "*";
            await Response.WriteAsync(message ?? "Помилка");
        }
    }
}
