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
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.Playwright;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
        static readonly SemaphoreSlim lifecycleGate = new SemaphoreSlim(1, 1);
        static readonly object idleSync = new object();
        // Скільки тримати Chrome відкритим без запитів (scan_policy.json: browser_idle_minutes).
        static TimeSpan idleLifetime => TimeSpan.FromMinutes(Math.Max(1, ScanPolicy.Current.BrowserIdleMinutes));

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
        #region Налаштування: database/Harvester/cloudflare.json
        public class Clearance
        {
            public string cf_clearance { get; set; }
            public string user_agent { get; set; }
        }

        public class Settings
        {
            // FlareSolverr або Byparr (той самий API), напр. "http://flaresolverr:8191/v1". Порожньо — вимкнено.
            public string solver { get; set; } = "";
            // Скільки секунд чекати на розв'язувач.
            public int solver_timeout { get; set; } = 60;
            // Чи пробувати headed Chrome у Xvfb, якщо інші способи не спрацювали.
            public bool headed_chrome { get; set; } = true;
            // Кука cf_clearance і User-Agent, скопійовані зі свого браузера (з тієї ж IP-адреси, що й Lampac).
            public Dictionary<string, Clearance> manual { get; set; } = new Dictionary<string, Clearance>();
        }

        const string SettingsPath = "database/Harvester/cloudflare.json";
        static Settings settings = new Settings();
        static DateTime settingsTime = DateTime.MinValue;

        public static Settings GetSettings()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                {
                    Directory.CreateDirectory("database/Harvester");
                    var template = new Settings();
                    File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(template, Formatting.Indented));
                }

                var mtime = File.GetLastWriteTimeUtc(SettingsPath);
                if (mtime != settingsTime)
                {
                    settings = JsonConvert.DeserializeObject<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings();
                    settings.manual ??= new Dictionary<string, Clearance>(StringComparer.OrdinalIgnoreCase);
                    settings.manual = new Dictionary<string, Clearance>(settings.manual, StringComparer.OrdinalIgnoreCase);
                    settingsTime = mtime;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Log($"[CF] ⚠️ Помилка в {SettingsPath}: {ex.Message}");
            }
            return settings;
        }
        #endregion

        // Отримані від розв'язувача куки + User-Agent: ними ходимо звичайним HTTP, поки Cloudflare їх приймає.
        static readonly ConcurrentDictionary<string, (string ua, string cookie)> solved = new ConcurrentDictionary<string, (string ua, string cookie)>(StringComparer.OrdinalIgnoreCase);

        // Сайти, де headed Chrome нещодавно не пройшов перевірку: не витрачаємо на них знову по 45 с.
        static readonly ConcurrentDictionary<string, DateTime> chromeFailed = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        static readonly HttpClient http = new HttpClient(new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true
        }) { Timeout = TimeSpan.FromSeconds(15) };

        /// <summary>
        /// Запит із готовою кукою. Заголовки максимально як у Chrome/Edge з цим User-Agent
        /// (HTTP/2, sec-ch-ua, sec-fetch-*), бо Cloudflare звіряє їх із кукою.
        /// </summary>
        static async Task<(string html, int status, string error)> GetWithClearanceAsync(string url, string ua, string cookie)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Version = HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };

                var m = Regex.Match(ua, @"(?:Chrome|Edg)/(\d+)");
                if (m.Success)
                {
                    string ver = m.Groups[1].Value;
                    string brand = ua.Contains("Edg/") ? "Microsoft Edge" : "Google Chrome";
                    req.Headers.TryAddWithoutValidation("sec-ch-ua", $"\"Chromium\";v=\"{ver}\", \"{brand}\";v=\"{ver}\", \"Not_A Brand\";v=\"24\"");
                    req.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", ua.Contains("Mobile") ? "?1" : "?0");
                    string platform = ua.Contains("Windows") ? "Windows" : ua.Contains("Android") ? "Android" : ua.Contains("Mac OS") ? "macOS" : "Linux";
                    req.Headers.TryAddWithoutValidation("sec-ch-ua-platform", $"\"{platform}\"");
                }
                req.Headers.TryAddWithoutValidation("upgrade-insecure-requests", "1");
                req.Headers.TryAddWithoutValidation("User-Agent", ua);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7");
                req.Headers.TryAddWithoutValidation("sec-fetch-site", "none");
                req.Headers.TryAddWithoutValidation("sec-fetch-mode", "navigate");
                req.Headers.TryAddWithoutValidation("sec-fetch-user", "?1");
                req.Headers.TryAddWithoutValidation("sec-fetch-dest", "document");
                req.Headers.TryAddWithoutValidation("Accept-Language", "uk,en;q=0.9");
                req.Headers.TryAddWithoutValidation("Cookie", cookie);

                using var res = await http.SendAsync(req);
                return (await res.Content.ReadAsStringAsync(), (int)res.StatusCode, null);
            }
            catch (Exception ex) { return ("", 0, ex.Message); }
        }

        /// <summary>
        /// Приводить вписане вручну значення до заголовка Cookie. Приймає саме значення,
        /// "cf_clearance=..." або весь рядок Cookie з DevTools.
        /// </summary>
        static string NormalizeManualCookie(string raw)
        {
            string v = Regex.Replace(raw ?? "", @"[\r\n\t]", "").Trim().Trim('"', '\'');
            if (v.Contains("="))
                return v; // уже "cf_clearance=..." або кілька кук через ";"
            return "cf_clearance=" + v;
        }

        static string ManualClearanceValue(string cookieHeader)
        {
            var m = Regex.Match(cookieHeader ?? "", @"(?:^|;\s*)cf_clearance=([^;]+)");
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        static async Task<string> SolveAsync(Settings conf, string url, string host, string logPrefix)
        {
            try
            {
                int timeout = Math.Clamp(conf.solver_timeout, 10, 180);
                var body = JsonConvert.SerializeObject(new { cmd = "request.get", url, maxTimeout = timeout * 1000 });
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout + 15));
                using var res = await http.PostAsync(conf.solver, new StringContent(body, Encoding.UTF8, "application/json"), cts.Token);
                var json = JObject.Parse(await res.Content.ReadAsStringAsync());

                if (json.Value<string>("status") != "ok")
                {
                    AppLogger.Log($"{logPrefix} ⛔ Розв'язувач не пройшов захист {host}: {json.Value<string>("message")}");
                    return "";
                }

                var solution = json["solution"];
                string html = solution?.Value<string>("response") ?? "";
                string ua = solution?.Value<string>("userAgent");
                var cookies = solution?["cookies"] as JArray;

                if (!string.IsNullOrEmpty(ua) && cookies != null && cookies.Count > 0)
                {
                    string cookie = string.Join("; ", cookies.Select(c => $"{c.Value<string>("name")}={c.Value<string>("value")}"));
                    solved[host] = (ua, cookie);
                }

                AppLogger.Log($"{logPrefix} ✅ Розв'язувач пройшов захист {host} ({html.Length} байт)");
                return html;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"{logPrefix} ⚠️ Розв'язувач недоступний ({conf.solver}): {ex.Message}");
                return "";
            }
        }

        /// <summary>
        /// Завантажує сторінку із захищеного Cloudflare сайту. Порядок:
        /// 1) куки від розв'язувача або вписані вручну (звичайний HTTP, швидко);
        /// 2) FlareSolverr/Byparr, якщо вказано в cloudflare.json;
        /// 3) headed Chrome у Xvfb.
        /// Повертає null, якщо жоден спосіб недоступний — тоді варто взяти headless Playwright із NG.
        /// </summary>
        public static async Task<string> GetHtmlAsync(string url, int timeoutSeconds = 45, string logPrefix = "[CF]")
        {
            string host = HostOf(url);
            if (host == null) return null;

            var conf = GetSettings();
            string lastHtml = null;

            if (solved.TryGetValue(host, out var sv))
            {
                var (html, _, _) = await GetWithClearanceAsync(url, sv.ua, sv.cookie);
                if (!IsProtectionPage(html)) return html;
                solved.TryRemove(host, out _);
                lastHtml = html;
            }

            if (conf.manual.TryGetValue(host, out var man) && !string.IsNullOrWhiteSpace(man?.cf_clearance) && !string.IsNullOrWhiteSpace(man.user_agent))
            {
                string cookie = NormalizeManualCookie(man.cf_clearance);
                string clearance = ManualClearanceValue(cookie);
                if (clearance == null)
                    AppLogger.Log($"{logPrefix} ⚠️ У {SettingsPath} для {host} немає куки cf_clearance");
                else if (clearance.Length < 40 || clearance.Contains(' '))
                    AppLogger.Log($"{logPrefix} ⚠️ Значення cf_clearance для {host} закоротке або містить пробіли ({clearance.Length} символів). Можливо, воно обрізане");

                var (html, status, error) = await GetWithClearanceAsync(url, man.user_agent.Trim(), cookie);
                if (!IsProtectionPage(html)) {
                    AppLogger.Log($"{logPrefix} ✅ Ручна кука cf_clearance працює для {host}");
                    return html;
                }
                AppLogger.Log($"{logPrefix} ⚠️ Ручна кука для {host} не пройшла через HTTP " +
                    (error != null ? $"(помилка: {error})" : $"(HTTP {status}, {html.Length} байт, title: '{GetPageTitle(html)}')") +
                    ". Пробую ту саму куку в браузері");
                lastHtml = html;
            }

            if (!string.IsNullOrWhiteSpace(conf.solver))
            {
                string html = await SolveAsync(conf, url, host, logPrefix);
                if (!IsProtectionPage(html)) return html;
                lastHtml = html;
            }

            if (!conf.headed_chrome)
                return lastHtml;

            Clearance manualForChrome = null;
            if (man != null && !string.IsNullOrWhiteSpace(man.cf_clearance) && !string.IsNullOrWhiteSpace(man.user_agent))
                manualForChrome = man;

            // Після невдалої спроби Chrome не запускаємо його для цього сайту 30 хв: на слабкому сервері
            // одна спроба може тривати хвилини і забирати всю пам'ять.
            if (chromeFailed.TryGetValue(host, out var failedAt) && (DateTime.Now - failedAt).TotalMinutes < 30)
                return lastHtml ?? "";

            return await GetHtmlWithChromeAsync(url, host, timeoutSeconds, logPrefix, manualForChrome);
        }

        static async Task<string> GetHtmlWithChromeAsync(string url, string host, int timeoutSeconds, string logPrefix, Clearance manual = null)
        {
            // Спільний з Chromium NG слот і перевірка вільної пам'яті: на 2 ГБ два браузери разом вішають сервер.
            var slot = await MemoryGuard.TryEnterBrowserAsync(logPrefix, TimeSpan.FromSeconds(60));
            if (slot == null)
                return "";

            Interlocked.Increment(ref activeRequests);
            CancelIdleShutdown();

            IPage page = null;
            // Ліміт часу на всю спробу, разом із запуском сторінки й переходом.
            var sw = Stopwatch.StartNew();
            try
            {
                string manualUa = manual?.user_agent?.Trim();
                var context = await GetContextAsync(host, manualUa);
                if (context == null) return null;

                if (manual != null)
                {
                    // Та сама кука, що й у вашому браузері; домен ".host", щоб діяла і для www.
                    var cookies = new List<Microsoft.Playwright.Cookie>();
                    foreach (var part in NormalizeManualCookie(manual.cf_clearance).Split(';'))
                    {
                        int eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        cookies.Add(new Microsoft.Playwright.Cookie
                        {
                            Name = part.Substring(0, eq).Trim(),
                            Value = part.Substring(eq + 1).Trim(),
                            Domain = "." + host,
                            Path = "/",
                            Secure = true,
                            HttpOnly = true,
                            SameSite = SameSiteAttribute.None
                        });
                    }
                    if (cookies.Count > 0) await context.AddCookiesAsync(cookies);
                }

                page = await context.NewPageAsync();

                try
                {
                    float gotoTimeout = (float)Math.Max(5000, Math.Min(30000, timeoutSeconds * 1000 - sw.Elapsed.TotalMilliseconds));
                    await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = gotoTimeout });
                }
                catch (TimeoutException) { }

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

                chromeFailed[host] = DateTime.Now;
                AppLogger.Log($"{logPrefix} ⛔ Захист не пройдено за {timeoutSeconds} с: {url} (title: '{GetPageTitle(html)}'). " +
                    $"Наступні 30 хв Chrome для {host} не запускатиму. Вкажіть FlareSolverr/Byparr або cf_clearance у {SettingsPath}");
                return html;
            }
            catch (Exception ex)
            {
                chromeFailed[host] = DateTime.Now;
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

                slot.Dispose();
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

        // User-Agent, з яким створено контекст сайту (null — рідний UA браузера).
        static readonly ConcurrentDictionary<string, string> contextUa = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        static readonly ConcurrentDictionary<string, DateTime> contextUsed = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        static async Task<IBrowserContext> GetContextAsync(string host, string userAgent = null)
        {
            contextUsed[host] = DateTime.Now;
            if (contexts.TryGetValue(host, out var existing))
            {
                contextUa.TryGetValue(host, out var existingUa);
                if (existingUa == userAgent)
                    return existing;

                // Змінився User-Agent ручної куки — контекст треба створити заново.
                contexts.TryRemove(host, out _);
                try { await existing.CloseAsync(); } catch { }
            }

            var activeBrowser = await GetBrowserAsync();
            if (activeBrowser == null) return null;

            await lifecycleGate.WaitAsync();
            try
            {
                if (contexts.TryGetValue(host, out existing))
                    return existing;

                // User-Agent не підміняємо: Cloudflare звіряє його з тим, що бачить JavaScript.
                // Виняток — ручна кука: вона прив'язана до UA браузера, з якого її взято.
                var options = new BrowserNewContextOptions
                {
                    UserAgent = string.IsNullOrEmpty(userAgent) ? null : userAgent,
                    Locale = "uk-UA",
                    ViewportSize = new ViewportSize { Width = 1280, Height = 720 },
                    ExtraHTTPHeaders = new Dictionary<string, string> { { "accept-language", "uk,en;q=0.9" } }
                };

                // Куки з минулого разу (cf_clearance), щоб не проходити перевірку після перезапуску.
                string statePath = StatePath(host);
                if (File.Exists(statePath) && (DateTime.Now - File.GetLastWriteTime(statePath)).TotalHours < 12)
                    options.StorageStatePath = statePath;

                // Кожен контекст сайту — окремі процеси Chrome. Тримаємо лише кілька останніх, решту закриваємо
                // (куки cf_clearance збережені у файл і підхопляться при наступному відкритті).
                int maxContexts = Math.Max(1, ScanPolicy.Current.BrowserMaxContexts);
                while (contexts.Count >= maxContexts)
                {
                    string oldest = contextUsed.OrderBy(x => x.Value).Select(x => x.Key).FirstOrDefault(k => contexts.ContainsKey(k))
                        ?? contexts.Keys.FirstOrDefault();
                    if (oldest == null) break;
                    contextUsed.TryRemove(oldest, out _);
                    if (contexts.TryRemove(oldest, out var old)) { try { await old.CloseAsync(); } catch { } }
                }

                var context = await activeBrowser.NewContextAsync(options);

                // Картинки, відео і шрифти для проходження перевірки й читання HTML не потрібні, а пам'ять їдять.
                try
                {
                    await context.RouteAsync("**/*", async route =>
                    {
                        string type = route.Request.ResourceType;
                        if (type == "image" || type == "media" || type == "font") await route.AbortAsync();
                        else await route.ContinueAsync();
                    });
                }
                catch { }

                contexts[host] = context;
                contextUa[host] = userAgent;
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

            var list = args.Where(arg =>
                !string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase)
                && !(arg?.StartsWith("--headless=", StringComparison.OrdinalIgnoreCase) ?? false)
            ).ToList();

            // Ощадливий режим пам'яті: менше процесів рендера, без GPU і фонових служб, /dev/shm у Docker малий.
            foreach (var extra in new[] {
                "--disable-dev-shm-usage", "--disable-gpu", "--renderer-process-limit=2", "--disable-extensions",
                "--disable-background-networking", "--disable-component-update", "--disable-default-apps",
                "--disable-sync", "--mute-audio", "--no-first-run", "--js-flags=--max-old-space-size=256" })
            {
                string name = extra.Split('=')[0];
                if (!list.Any(a => a != null && a.Split('=')[0] == name)) list.Add(extra);
            }
            return list.ToArray();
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
            contextUsed.Clear();
            contextUa.Clear();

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
