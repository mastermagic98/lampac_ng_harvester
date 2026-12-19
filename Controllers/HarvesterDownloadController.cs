using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shared;
using KMM.Harvester.Core;

namespace KMM.Harvester.Controllers
{
    /// <summary>
    /// Завантаження на пристрій (телефон, комп'ютер) для перегляду, коли немає світла й інтернету.
    /// /harvester/download.js — плагін Lampa: додає «Завантажити на пристрій» у меню серії чи фільму (довге натискання).
    /// /harvester/download     — віддає файл MP4 вибраної якості (720p, 1080p).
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

        [HttpGet]
        [Route("harvester/download")]
        public async Task Download(string u, int q = 0, string name = null)
        {
            var conf = OfflineDownload.Conf;
            var ct = HttpContext.RequestAborted;

            if (!conf.enable) { await Fail(403, "Завантаження вимкнено в налаштуваннях модуля"); return; }

            int wanted = q > 0 ? q : conf.default_quality;

            var src = OfflineDownload.ToLocal(u, HttpContext);
            if (src.Error != null) { await Fail(400, src.Error); return; }

            if (!OfflineDownload.TryEnter())
            {
                await Fail(429, $"Сервер уже завантажує {conf.max_parallel} відео одночасно. Спробуйте за кілька хвилин.");
                return;
            }

            Process proc = null;
            var sw = Stopwatch.StartNew();
            long sent = 0;
            string fileName = null;
            var stderr = new StringBuilder();
            try
            {
                var plan = await OfflineDownload.BuildPlan(src.Url, wanted, ct);
                if (plan.Error != null) { await Fail(502, plan.Error); return; }

                string label = plan.Height > 0 ? $"{plan.Height}p" : (wanted + "p");
                fileName = OfflineDownload.SafeFileName(string.IsNullOrWhiteSpace(name) ? "video" : $"{name} [{label}]", "mp4");

                var buf = new byte[256 * 1024];
                int first = 0;
                Stream output = null;
                Task errTask = Task.CompletedTask;

                // Друга спроба без фільтра AAC: він потрібен майже завжди, але ламає рідкісні потоки з AC3/MP3.
                foreach (bool aacFix in new[] { true, false })
                {
                    lock (stderr) stderr.Clear();
                    var psi = OfflineDownload.BuildFfmpeg(plan, name, aacFix);
                    try { proc = Process.Start(psi); }
                    catch (Exception ex) { await Fail(500, "Не вдалося запустити ffmpeg: " + ex.Message); return; }

                    // stderr читаємо паралельно, інакше ffmpeg може зависнути на повному буфері.
                    var p = proc;
                    errTask = Task.Run(async () =>
                    {
                        try
                        {
                            string line;
                            while ((line = await p.StandardError.ReadLineAsync()) != null)
                                lock (stderr) { if (stderr.Length < 8000) stderr.AppendLine(line); }
                        }
                        catch { }
                    });

                    output = proc.StandardOutput.BaseStream;

                    // Заголовки відправляємо лише після перших байтів: якщо джерело не відкрилось, клієнт отримає зрозумілу помилку, а не порожній файл.
                    using (var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        startCts.CancelAfter(TimeSpan.FromSeconds(90));
                        try { first = await output.ReadAsync(buf, 0, buf.Length, startCts.Token); }
                        catch (OperationCanceledException) { first = 0; }
                    }
                    if (first > 0 || ct.IsCancellationRequested) break;

                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                    await Task.WhenAny(errTask, Task.Delay(2000));
                    string err; lock (stderr) err = stderr.ToString();
                    if (!aacFix || !err.Contains("bitstream filter")) break;
                    proc.Dispose();
                    proc = null;
                }

                if (first <= 0)
                {
                    try { if (proc != null && !proc.HasExited) proc.Kill(true); } catch { }
                    await Task.WhenAny(errTask, Task.Delay(2000));
                    string err; lock (stderr) err = stderr.ToString().Trim();
                    AppLogger.Log($"[Download] ❌ {fileName}: {Tail(err)}");
                    if (!ct.IsCancellationRequested) await Fail(502, "Джерело не віддало відео. " + Tail(err));
                    return;
                }

                AppLogger.Log($"[Download] ⬇️ Старт: {fileName} ({plan.Audio.Count} дор. звуку), активних: {OfflineDownload.Active}");

                Response.StatusCode = 200;
                Response.ContentType = "video/mp4";
                Response.Headers["Content-Disposition"] = OfflineDownload.ContentDisposition(fileName);
                Response.Headers["Accept-Ranges"] = "none";
                Response.Headers["Cache-Control"] = "no-store";
                Response.Headers["X-Accel-Buffering"] = "no";
                Response.Headers["Access-Control-Allow-Origin"] = "*";
                Response.Headers["Access-Control-Expose-Headers"] = "Content-Disposition";

                await Response.Body.WriteAsync(buf, 0, first, ct);
                sent += first;

                int n;
                while ((n = await output.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                {
                    await Response.Body.WriteAsync(buf, 0, n, ct);
                    sent += n;
                }
                await Response.Body.FlushAsync(ct);

                await proc.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAny(errTask, Task.Delay(2000));
                string tail; lock (stderr) tail = stderr.ToString().Trim();
                if (proc.ExitCode != 0)
                    AppLogger.Log($"[Download] ⚠️ {fileName}: ffmpeg завершився з кодом {proc.ExitCode}, віддано {Mb(sent)}. {Tail(tail)}");
                else
                    AppLogger.Log($"[Download] ✅ {fileName}: {Mb(sent)} за {sw.Elapsed:hh\\:mm\\:ss}");
            }
            catch (OperationCanceledException)
            {
                AppLogger.Log($"[Download] ⏹ Перервано клієнтом: {fileName}, віддано {Mb(sent)}");
            }
            catch (IOException)
            {
                AppLogger.Log($"[Download] ⏹ З'єднання з клієнтом обірвалось: {fileName}, віддано {Mb(sent)}");
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[Download] ❌ {fileName}: {ex.Message}");
                if (!Response.HasStarted) await Fail(500, ex.Message);
            }
            finally
            {
                try { if (proc != null && !proc.HasExited) proc.Kill(true); } catch { }
                proc?.Dispose();
                OfflineDownload.Leave();
            }
        }

        static string Mb(long bytes) => $"{bytes / 1048576.0:0.0} МБ";

        static string Tail(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", "").Trim();
            return s.Length > 300 ? s.Substring(s.Length - 300) : s;
        }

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
