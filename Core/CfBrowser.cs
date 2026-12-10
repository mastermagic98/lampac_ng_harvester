using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Shared;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Браузер для сайтів за Cloudflare Turnstile ("Трохи зачекайте…").
    ///
    /// Headless Chromium із NG Cloudflare розпізнає і не пропускає. Тут, як у NG FlixCDN
    /// (Modules/OnlineRUS/FlixCDN/BrowserResolver.cs), запускається звичайний (headed) Chrome
    /// у віртуальному дисплеї Xvfb, без підміни User-Agent і sec-ch-ua.
    /// Контекст для кожного сайту живе між запитами, тож кука cf_clearance зберігається
    /// і перевірку треба пройти один раз, а не на кожен пошук.
    /// </summary>
    public static class CfBrowser
    {
        static readonly SemaphoreSlim slots = new SemaphoreSlim(2, 2);
        static readonly SemaphoreSlim lifecycleGate = new SemaphoreSlim(1, 1);
        static readonly object idleSync = new object();
        static readonly TimeSpan idleLifetime = TimeSpan.FromMinutes(10);

        static IPlaywright playwright;
        static IBrowser browser;
        static Process xvfb;
        static Timer idleTimer;
        static int activeRequests;
        static bool unavailableLogged;

        static readonly ConcurrentDictionary<string, IBrowserContext> contexts = new ConcurrentDictionary<string, IBrowserContext>(StringComparer.OrdinalIgnoreCase);

        // Сайти, де вже траплялась перевірка Cloudflare: туди одразу йдемо браузером, без HttpClient.
        static readonly ConcurrentDictionary<string, DateTime> protectedHosts = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        static readonly string[] ProtectionMarkers = {
            "<title>Just a moment",
            "<title>Трохи зачекайте",
            "<title>Один момент",
            "cf-browser-verification",
            "cf_chl_opt",
            "id=\"challenge-form\"",
            "Checking your browser",
            "Attention Required! | Cloudflare",
            "<title>DDoS-Guard",
            "ddos-guard/js-challenge"
        };

        /// <summary>Сторінка-заглушка захисту (Cloudflare / DDoS-Guard), а не справжній вміст.</summary>
        public static bool IsProtectionPage(string html)
        {
            if (string.IsNullOrEmpty(html) || html == "Cloudflare") return true;
            foreach (var marker in ProtectionMarkers)
            {
                if (html.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        public static string GetPageTitle(string html)
        {
            var m = Regex.Match(html ?? "", @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : "";
        }

        public static void MarkProtected(string url)
        {
            string host = HostOf(url);
            if (host != null) protectedHosts[host] = DateTime.Now;
        }

        /// <summary>На сайті нещодавно (до 6 год) була перевірка Cloudflare.</summary>
        public static bool IsKnownProtected(string url)
        {
            string host = HostOf(url);
            return host != null && protectedHosts.TryGetValue(host, out var t) && (DateTime.Now - t).TotalHours < 6;
        }

        /// <summary>
        /// Відкриває сторінку в headed Chrome і чекає, поки Cloudflare пропустить.
        /// Повертає null, якщо headed-браузер недоступний (немає Xvfb/Chrome) — тоді варто
        /// скористатися звичайним Playwright із NG.
        /// </summary>
        public static async Task<string> GetHtmlAsync(string url, int timeoutSeconds = 45, string logPrefix = "[CF]")
        {
            string host = HostOf(url);
            if (host == null) return null;

            if (!await slots.WaitAsync(TimeSpan.FromSeconds(60)))
            {
                AppLogger.Log($"{logPrefix} ⏳ Браузер зайнятий, пропускаю {url}");
                return "";
            }

            Interlocked.Increment(ref activeRequests);
            CancelIdleShutdown();

            IPage page = null;
            try
            {
                var context = await GetContextAsync(host);
                if (context == null) return null;

                page = await context.NewPageAsync();
                await page.AddInitScriptAsync("Object.defineProperty(navigator, 'webdriver', {get: () => undefined});");

                try
                {
                    await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });
                }
                catch (TimeoutException) { }

                var sw = Stopwatch.StartNew();
                string html = "";
                bool challengeSeen = false;
                int lastClick = -10;

                while (sw.Elapsed.TotalSeconds < timeoutSeconds)
                {
                    try { html = await page.ContentAsync(); }
                    catch { html = ""; } // сторінка саме перезавантажується після перевірки

                    if (!string.IsNullOrEmpty(html) && !IsProtectionPage(html))
                    {
                        if (challengeSeen)
                        {
                            AppLogger.Log($"{logPrefix} ✅ Захист Cloudflare пройдено за {sw.Elapsed.TotalSeconds:0} с: {host}");
                            await Task.Delay(1000);
                            try { html = await page.ContentAsync(); } catch { }
                            await SaveStateAsync(page.Context, host);
                        }
                        return html;
                    }

                    if (!challengeSeen && !string.IsNullOrEmpty(html))
                    {
                        challengeSeen = true;
                        MarkProtected(url);
                    }

                    // Turnstile зазвичай проходить сам; якщо з'явилась галочка — клікаємо по ній раз на 4 с.
                    int elapsed = (int)sw.Elapsed.TotalSeconds;
                    if (elapsed >= 3 && elapsed - lastClick >= 4)
                    {
                        lastClick = elapsed;
                        await TryClickTurnstileAsync(page);
                    }

                    await Task.Delay(700);
                }

                AppLogger.Log($"{logPrefix} ⛔ Захист не пройдено за {timeoutSeconds} с: {url} (title: '{GetPageTitle(html)}')");
                return html;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"{logPrefix} ⚠️ Браузер: {ex.Message}");
                // Зламаний контекст прибираємо, наступний запит створить новий.
                if (contexts.TryRemove(host, out var broken)) { try { await broken.CloseAsync(); } catch { } }
                return "";
            }
            finally
            {
                if (page != null) { try { await page.CloseAsync(); } catch { } }

                if (Interlocked.Decrement(ref activeRequests) == 0)
                    ScheduleIdleShutdown();

                slots.Release();
            }
        }

        static string StatePath(string host) =>
            Path.Combine("database/Harvester/cf", Regex.Replace(host, @"[^\w\.-]", "_") + ".json");

        static async Task SaveStateAsync(IBrowserContext context, string host)
        {
            try
            {
                Directory.CreateDirectory("database/Harvester/cf");
                await context.StorageStateAsync(new BrowserContextStorageStateOptions { Path = StatePath(host) });
            }
            catch { }
        }

        static async Task TryClickTurnstileAsync(IPage page)
        {
            try
            {
                foreach (var frame in page.Frames)
                {
                    if (!frame.Url.Contains("challenges.cloudflare.com")) continue;

                    var element = await frame.FrameElementAsync();
                    var box = element == null ? null : await element.BoundingBoxAsync();
                    if (box == null || box.Width < 10 || box.Height < 10) continue;

                    // Галочка у віджеті Turnstile ліворуч, по центру за висотою.
                    float x = box.X + Math.Min(30, box.Width / 2);
                    float y = box.Y + box.Height / 2;
                    await page.Mouse.MoveAsync(x - 40, y + 15, new MouseMoveOptions { Steps = 8 });
                    await page.Mouse.MoveAsync(x, y, new MouseMoveOptions { Steps = 6 });
                    await page.Mouse.ClickAsync(x, y);
                    return;
                }
            }
            catch { }
        }

        static async Task<IBrowserContext> GetContextAsync(string host)
        {
            if (contexts.TryGetValue(host, out var existing))
                return existing;

            var activeBrowser = await GetBrowserAsync();
            if (activeBrowser == null) return null;

            await lifecycleGate.WaitAsync();
            try
            {
                if (contexts.TryGetValue(host, out existing))
                    return existing;

                // User-Agent не підміняємо: Cloudflare звіряє його з тим, що бачить JavaScript.
                var options = new BrowserNewContextOptions
                {
                    Locale = "uk-UA",
                    ViewportSize = new ViewportSize { Width = 1280, Height = 720 },
                    ExtraHTTPHeaders = new Dictionary<string, string> { { "accept-language", "uk,en;q=0.9" } }
                };

                // Куки з минулого разу (cf_clearance), щоб не проходити перевірку після перезапуску.
                string statePath = StatePath(host);
                if (File.Exists(statePath) && (DateTime.Now - File.GetLastWriteTime(statePath)).TotalHours < 12)
                    options.StorageStatePath = statePath;

                var context = await activeBrowser.NewContextAsync(options);

                contexts[host] = context;
                return context;
            }
            finally
            {
                lifecycleGate.Release();
            }
        }

        static async Task<IBrowser> GetBrowserAsync()
        {
            await lifecycleGate.WaitAsync();
            try
            {
                if (browser?.IsConnected == true)
                    return browser;

                await CloseBrowserCoreAsync();

                string executablePath = GetChromiumExecutablePath();
                if (string.IsNullOrEmpty(executablePath))
                {
                    LogUnavailable("не знайдено Chrome/Chromium");
                    return null;
                }

                string display = null;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    var started = await StartXvfbAsync();
                    xvfb = started.process;
                    display = started.display;
                    if (xvfb == null || string.IsNullOrEmpty(display))
                    {
                        LogUnavailable("не вдалося запустити /usr/bin/Xvfb (apt install xvfb)");
                        return null;
                    }
                }

                playwright = await Playwright.CreateAsync();
                var launchOptions = new BrowserTypeLaunchOptions
                {
                    Headless = false,
                    ExecutablePath = executablePath,
                    Args = GetHeadedBrowserArgs()
                };

                if (!string.IsNullOrEmpty(display))
                    launchOptions.Env = BuildEnvironment(display);

                browser = await playwright.Chromium.LaunchAsync(launchOptions);
                unavailableLogged = false;
                AppLogger.Log($"[CF] 🖥️ Запущено headed Chrome v{browser.Version} для обходу Cloudflare");
                return browser;
            }
            catch (Exception ex)
            {
                LogUnavailable(ex.Message);
                await CloseBrowserCoreAsync();
                return null;
            }
            finally
            {
                lifecycleGate.Release();
            }
        }

        static void LogUnavailable(string reason)
        {
            if (unavailableLogged) return;
            unavailableLogged = true;
            AppLogger.Log($"[CF] ⚠️ Headed Chrome недоступний ({reason}). Використовую headless Playwright, Cloudflare він зазвичай не проходить.");
        }

        static async Task<(Process process, string display)> StartXvfbAsync()
        {
            const string executable = "/usr/bin/Xvfb";
            if (!File.Exists(executable))
                return default;

            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-displayfd");
            startInfo.ArgumentList.Add("1");
            startInfo.ArgumentList.Add("-screen");
            startInfo.ArgumentList.Add("0");
            startInfo.ArgumentList.Add("1280x720x24");
            startInfo.ArgumentList.Add("-nolisten");
            startInfo.ArgumentList.Add("tcp");

            var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                {
                    process.Dispose();
                    return default;
                }

                string displayNumber = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));

                if (process.HasExited || !int.TryParse(displayNumber, out int number) || number < 0)
                {
                    StopProcess(process);
                    return default;
                }

                return (process, $":{number}");
            }
            catch
            {
                StopProcess(process);
                return default;
            }
        }

        static Dictionary<string, string> BuildEnvironment(string display)
        {
            var environment = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
            {
                if (item.Key is string key && item.Value is string value)
                    environment[key] = value;
            }

            environment["DISPLAY"] = display;
            return environment;
        }

        static string GetChromiumExecutablePath()
        {
            string configured = CoreInit.conf?.chromium?.executablePath;
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
                return configured;

            string[] candidates;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                candidates = new[] { "/usr/bin/google-chrome-stable", ".playwright/chrome-linux/chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser" };
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                candidates = new[] { ".playwright/chrome-mac/Chromium.app/Contents/MacOS/Chromium", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" };
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                candidates = new[] { ".playwright\\chrome-win\\chrome.exe", ".playwright\\chrome-win32\\chrome.exe" };
            else
                return null;

            return candidates.FirstOrDefault(File.Exists);
        }

        static string[] GetHeadedBrowserArgs()
        {
            var args = CoreInit.conf?.chromium?.Args ?? new[] { "--disable-blink-features=AutomationControlled" };

            return args.Where(arg =>
                !string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase)
                && !(arg?.StartsWith("--headless=", StringComparison.OrdinalIgnoreCase) ?? false)
            ).ToArray();
        }

        static string HostOf(string url)
        {
            try { return new Uri(url).Host.Replace("www.", ""); }
            catch { return null; }
        }

        static void CancelIdleShutdown()
        {
            lock (idleSync)
                idleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        static void ScheduleIdleShutdown()
        {
            lock (idleSync)
            {
                if (idleTimer == null)
                    idleTimer = new Timer(_ => _ = CloseIfIdleAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                idleTimer.Change(idleLifetime, Timeout.InfiniteTimeSpan);
            }
        }

        static async Task CloseIfIdleAsync()
        {
            if (Volatile.Read(ref activeRequests) != 0)
                return;

            await lifecycleGate.WaitAsync();
            try
            {
                if (Volatile.Read(ref activeRequests) == 0)
                    await CloseBrowserCoreAsync();
            }
            finally
            {
                lifecycleGate.Release();
            }
        }

        static async Task CloseBrowserCoreAsync()
        {
            contexts.Clear();

            var currentBrowser = browser;
            browser = null;
            if (currentBrowser != null)
            {
                try { await currentBrowser.CloseAsync(); }
                catch { }
            }

            playwright?.Dispose();
            playwright = null;

            var currentXvfb = xvfb;
            xvfb = null;
            StopProcess(currentXvfb);
        }

        static void StopProcess(Process process)
        {
            if (process == null)
                return;

            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
            finally
            {
                process.Dispose();
            }
        }
    }
}
