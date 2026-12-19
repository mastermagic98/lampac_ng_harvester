using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using Shared;
using Shared.Services;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Завантаження фільму чи серії на пристрій для перегляду без інтернету.
    /// Сервер бере той самий потік, що й плеєр (HLS або mp4), і без перекодування (ffmpeg -c copy)
    /// склеює його в один файл MP4, який одразу йде в браузер як звичайне завантаження.
    /// На диску сервера нічого не зберігається, процесор майже не навантажується.
    /// </summary>
    public static class OfflineDownload
    {
        public class Settings
        {
            public bool enable { get; set; } = true;
            /// <summary>Скільки завантажень може йти одночасно (увесь трафік іде через сервер).</summary>
            public int max_parallel { get; set; } = 2;
            /// <summary>Якість за замовчуванням, якщо клієнт її не передав.</summary>
            public int default_quality { get; set; } = 1080;
            /// <summary>Шлях до ffmpeg; порожньо = data/ffmpeg з образу Lampac або ffmpeg із PATH.</summary>
            public string ffmpeg { get; set; } = "";
        }

        public const string SettingsPath = "database/Harvester/download.json";

        static Settings _conf;
        static DateTime _confRead;
        static SemaphoreSlim _gate;
        static int _gateSize;
        static int _active;
        static readonly object _lock = new object();

        public static int Active => _active;

        public static Settings Conf
        {
            get
            {
                lock (_lock)
                {
                    if (_conf == null || (DateTime.UtcNow - _confRead).TotalSeconds > 30)
                    {
                        _confRead = DateTime.UtcNow;
                        Settings s = null;
                        try { if (File.Exists(SettingsPath)) s = JsonConvert.DeserializeObject<Settings>(File.ReadAllText(SettingsPath)); } catch { }
                        if (s == null)
                        {
                            s = new Settings();
                            try { Directory.CreateDirectory("database/Harvester"); File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(s, Formatting.Indented)); } catch { }
                        }
                        if (s.max_parallel < 1) s.max_parallel = 1;
                        _conf = s;
                    }
                    if (_gate == null || _gateSize != _conf.max_parallel)
                    {
                        // Нові ліміти діють для нових завантажень; ті, що йдуть, доходять до кінця.
                        _gate = new SemaphoreSlim(_conf.max_parallel, _conf.max_parallel);
                        _gateSize = _conf.max_parallel;
                    }
                    return _conf;
                }
            }
        }

        static string _ffmpegPath;
        static bool? _extensionPicky;

        public static string FfmpegPath
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Conf.ffmpeg)) return Conf.ffmpeg;
                if (_ffmpegPath != null) return _ffmpegPath;
                bool win = Environment.OSVersion.Platform == PlatformID.Win32NT;
                string local = win ? "data/ffmpeg.exe" : "data/ffmpeg";
                _ffmpegPath = File.Exists(local) ? local : "ffmpeg";
                return _ffmpegPath;
            }
        }

        /// <summary>Нові збірки ffmpeg відкидають HLS-сегменти з «чужими» розширеннями (.jpg, .png, без розширення); вимикаємо цю перевірку, якщо опція є.</summary>
        static bool SupportsExtensionPicky()
        {
            if (_extensionPicky.HasValue) return _extensionPicky.Value;
            bool ok = false;
            try
            {
                var psi = new ProcessStartInfo(FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-h");
                psi.ArgumentList.Add("demuxer=hls");
                using var p = Process.Start(psi);
                string txt = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                p.WaitForExit(5000);
                ok = txt.Contains("extension_picky");
            }
            catch { }
            _extensionPicky = ok;
            return ok;
        }

        #region Посилання
        public class Source
        {
            public string Url;
            public string Error;
        }

        /// <summary>
        /// Посилання, яке бачить клієнт (/proxy/... чи /harvester/...?play=true), прив'язане до його IP.
        /// Тут воно перетворюється на локальне посилання, яке сервер може відкрити сам через свій же проксі.
        /// Сторонні адреси не приймаються, щоб ендпоінт не став відкритим проксі.
        /// </summary>
        public static Source ToLocal(string url, HttpContext ctx, bool trusted = false)
        {
            if (string.IsNullOrWhiteSpace(url)) return new Source { Error = "Немає посилання" };
            url = url.Trim();
            int or = url.IndexOf(" or ", StringComparison.Ordinal);
            if (or > 0) url = url.Substring(0, or);
            if (url.StartsWith("//")) url = ctx.Request.Scheme + ":" + url;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return new Source { Error = "Невірне посилання" };

            if (!trusted && !IsOwnHost(uri, ctx))
                return new Source { Error = "Завантажити можна лише потік, який віддає цей сервер" };

            // Якщо в init.conf задано listen.host, проксі Lampac пише в плейлисти саме цю адресу.
            // Тоді й перший запит робимо на неї, щоб усі запити ffmpeg ішли з однієї IP (посилання на сегменти прив'язані до IP).
            string local = LocalBase(ctx);
            string path = uri.AbsolutePath;

            if (path.StartsWith("/proxy/", StringComparison.OrdinalIgnoreCase))
            {
                string hash = Uri.UnescapeDataString(path.Substring("/proxy/".Length));
                var model = ProxyLink.Decrypt(hash.AsSpan(), null);
                if (model == null || string.IsNullOrEmpty(model.uri))
                    return new Source { Error = "Посилання застаріло, відкрийте список серій ще раз" };

                string ext = "";
                int dot = hash.LastIndexOf('.');
                if (dot > 0 && hash.Length - dot <= 5) ext = hash.Substring(dot);
                string hint = model.uri.Contains("#") ? model.uri : model.uri + (ext.Length > 0 ? "#" + ext : "");

                // Те саме джерело, ті самі заголовки, але без прив'язки до IP глядача: читати буде сам сервер.
                string enc = ProxyLink.Encrypt(hint.AsSpan(), null, model.headers, model.proxy, model.plugin, verifyip: false);
                if (string.IsNullOrEmpty(enc)) return new Source { Error = "Не вдалося підготувати посилання" };
                return new Source { Url = $"{local}/proxy/{enc}" };
            }

            // Власні ендпоінти модулів (/harvester/vod/video?...&play=true тощо): сервер викликає їх сам,
            // і вони перенаправляють на /proxy/ вже під його адресу.
            return new Source { Url = local + uri.PathAndQuery };
        }

        static string LocalBase(HttpContext ctx) => string.IsNullOrWhiteSpace(CoreInit.conf.listen.host)
            ? $"http://{LocalHost()}:{CoreInit.conf.listen.port}"
            : CoreInit.Host(ctx).TrimEnd('/');

        static string LocalHost()
        {
            string h = CoreInit.conf.listen.localhost;
            if (string.IsNullOrWhiteSpace(h) || h == "any" || h == "0.0.0.0") h = "127.0.0.1";
            return h;
        }

        static bool IsOwnHost(Uri uri, HttpContext ctx)
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string h)
            {
                if (string.IsNullOrWhiteSpace(h)) return;
                h = Regex.Replace(h.Trim(), "^https?://", "").TrimEnd('/');
                hosts.Add(h);
                int c = h.LastIndexOf(':');
                if (c > 0 && !h.Contains("]")) hosts.Add(h.Substring(0, c));
            }
            Add(ctx.Request.Host.Value);
            Add(CoreInit.conf.listen.host);
            try { Add(new Uri(CoreInit.Host(ctx)).Authority); } catch { }

            return hosts.Contains(uri.Authority) || hosts.Contains(uri.Host);
        }
        #endregion


        #region Сезон
        public class Episode
        {
            public int Season;
            public int Number;
            public string Title;
            public string File;
            public Dictionary<string, string> Quality = new Dictionary<string, string>();

            /// <summary>Найвища якість, що не перевищує бажану; якщо міток немає, основне посилання (якість підбере master-плейлист).</summary>
            public string Pick(int wanted)
            {
                string best = null; int bestH = -1;
                foreach (var kv in Quality)
                {
                    int h = HeightOf(kv.Key);
                    if (h > 0 && h <= wanted && h > bestH) { best = kv.Value; bestH = h; }
                }
                string u = best ?? File ?? Quality.Values.FirstOrDefault();
                if (u != null) { int or = u.IndexOf(" or ", StringComparison.Ordinal); if (or > 0) u = u.Substring(0, or); }
                return u;
            }
        }

        public static int HeightOf(string label)
        {
            var m = Regex.Match(label ?? "", "(\\d{3,4})p", RegexOptions.IgnoreCase);
            if (m.Success) return int.Parse(m.Groups[1].Value);
            if (Regex.IsMatch(label ?? "", "4k|uhd", RegexOptions.IgnoreCase)) return 2160;
            return 0;
        }

        static readonly Dictionary<string, (DateTime at, List<Episode> list)> _seasonCache = new Dictionary<string, (DateTime, List<Episode>)>();

        /// <summary>
        /// Список серій сезону: сервер сам викликає той самий /lite/kmm_... ?s=&t=, що й Lampa (rjson), від імені локального запиту.
        /// Приймаються лише адреси балансерів Harvester на цьому сервері.
        /// </summary>
        public static async Task<(List<Episode> list, string error)> SeasonEpisodes(string src, HttpContext ctx, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(src) || !Uri.TryCreate(src.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return (null, "Невірне посилання на сезон");
            if (!IsOwnHost(uri, ctx) || !Regex.IsMatch(uri.AbsolutePath, "^/lite/kmm_[A-Za-z0-9_]+$"))
                return (null, "Сезон можна завантажити лише з балансерів Harvester цього сервера");

            string query = Regex.Replace(uri.Query, "([?&])(rjson|play|e)=[^&]*", "$1").Trim('?', '&');
            if (!Regex.IsMatch(query, "(^|&)s=\\d+")) return (null, "У посиланні немає номера сезону");
            string url = LocalBase(ctx) + uri.AbsolutePath + "?" + query + "&rjson=true";

            lock (_seasonCache)
            {
                if (_seasonCache.TryGetValue(url, out var c) && (DateTime.UtcNow - c.at).TotalMinutes < 20) return (c.list, null);
            }

            string body;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                // Локальний запит Lampac: без облікового запису глядача, як це роблять інші модулі ядра.
                if (!string.IsNullOrEmpty(CoreInit.rootPasswd)) req.Headers.TryAddWithoutValidation("lcrqpasswd", CoreInit.rootPasswd);
                using var res = await _http.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) return (null, $"Балансер відповів {(int)res.StatusCode}");
                body = await res.Content.ReadAsStringAsync(ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return (null, "Не вдалося отримати список серій: " + ex.Message); }

            var list = new List<Episode>();
            try
            {
                var arr = Newtonsoft.Json.Linq.JArray.Parse(body.Trim());
                foreach (var t in arr)
                {
                    var ep = new Episode
                    {
                        Season = (int?)t["season"] ?? 0,
                        Number = (int?)t["episode"] ?? (list.Count + 1),
                        Title = (string)t["title"],
                        File = (string)(t["file"] ?? t["url"])
                    };
                    if (t["quality"] is Newtonsoft.Json.Linq.JObject q)
                        foreach (var p in q.Properties()) if (p.Value.Type == Newtonsoft.Json.Linq.JTokenType.String) ep.Quality[p.Name] = (string)p.Value;
                    if (!string.IsNullOrEmpty(ep.File) || ep.Quality.Count > 0) list.Add(ep);
                }
            }
            catch { return (null, "Балансер не віддав список серій"); }

            if (list.Count == 0) return (null, "У сезоні немає серій з відео");
            lock (_seasonCache)
            {
                foreach (var k in _seasonCache.Where(x => (DateTime.UtcNow - x.Value.at).TotalMinutes > 20).Select(x => x.Key).ToList()) _seasonCache.Remove(k);
                _seasonCache[url] = (DateTime.UtcNow, list);
            }
            return (list, null);
        }
        #endregion

        #region HLS master
        class Variant { public string Url; public int Height; public long Bandwidth; public string Audio; }
        public class AudioTrack { public string Url; public string Name; public string Lang; }

        public class Plan
        {
            public string Video;
            public List<AudioTrack> Audio = new List<AudioTrack>();
            public int Height;
            public string Error;
        }

        static readonly HttpClient _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false, AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };

        /// <summary>Якщо це master-плейлист з кількома якостями, вибирає найвищу, що не перевищує бажану (720/1080), і окремі звукові доріжки до неї.</summary>
        public static async Task<Plan> BuildPlan(string localUrl, int wanted, CancellationToken ct)
        {
            var plan = new Plan { Video = localUrl };
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, localUrl);
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!res.IsSuccessStatusCode)
                {
                    plan.Error = $"Джерело відповіло {(int)res.StatusCode}";
                    return plan;
                }

                var baseUri = res.RequestMessage?.RequestUri ?? new Uri(localUrl);
                string ctype = res.Content.Headers.ContentType?.MediaType ?? "";
                if (ctype.StartsWith("video/") && !ctype.Contains("mpegurl"))
                {
                    plan.Video = baseUri.ToString(); // звичайний mp4
                    return plan;
                }

                // Плейлист невеликий; читаємо не більше 2 МБ, щоб випадково не тягнути відео.
                string text;
                using (var s = await res.Content.ReadAsStreamAsync(ct))
                {
                    var buf = new byte[2 * 1024 * 1024];
                    int total = 0, n;
                    while (total < buf.Length && (n = await s.ReadAsync(buf, total, buf.Length - total, ct)) > 0) total += n;
                    text = Encoding.UTF8.GetString(buf, 0, total);
                }

                plan.Video = baseUri.ToString();
                if (!text.TrimStart('\uFEFF', ' ', '\r', '\n').StartsWith("#EXTM3U") || !text.Contains("#EXT-X-STREAM-INF"))
                    return plan; // медіаплейлист однієї якості

                var variants = new List<Variant>();
                var audios = new List<(string group, AudioTrack track, bool def)>();
                var lines = text.Split('\n').Select(l => l.Trim()).ToArray();
                for (int i = 0; i < lines.Length; i++)
                {
                    string l = lines[i];
                    if (l.StartsWith("#EXT-X-STREAM-INF:"))
                    {
                        var v = new Variant();
                        var r = Regex.Match(l, "RESOLUTION=\\d+x(\\d+)");
                        if (r.Success) v.Height = int.Parse(r.Groups[1].Value);
                        var b = Regex.Match(l, "[^-]BANDWIDTH=(\\d+)");
                        if (b.Success) long.TryParse(b.Groups[1].Value, out v.Bandwidth);
                        v.Audio = Attr(l, "AUDIO");
                        for (int j = i + 1; j < lines.Length; j++)
                        {
                            if (lines[j].Length == 0 || lines[j].StartsWith("#")) continue;
                            v.Url = Resolve(baseUri, lines[j]);
                            i = j;
                            break;
                        }
                        if (v.Url != null) variants.Add(v);
                    }
                    else if (l.StartsWith("#EXT-X-MEDIA:") && Attr(l, "TYPE") == "AUDIO")
                    {
                        string u = Attr(l, "URI");
                        if (string.IsNullOrEmpty(u)) continue;
                        audios.Add((Attr(l, "GROUP-ID"), new AudioTrack { Url = Resolve(baseUri, u), Name = Attr(l, "NAME"), Lang = Attr(l, "LANGUAGE") }, Attr(l, "DEFAULT") == "YES"));
                    }
                }

                if (variants.Count == 0) return plan;

                // Висоту без RESOLUTION оцінюємо за бітрейтом, щоб не обрати 4K замість 1080.
                foreach (var v in variants.Where(x => x.Height == 0))
                    v.Height = v.Bandwidth >= 9_000_000 ? 2160 : v.Bandwidth >= 3_500_000 ? 1080 : v.Bandwidth >= 1_800_000 ? 720 : v.Bandwidth >= 900_000 ? 480 : 360;

                var fit = variants.Where(v => v.Height <= wanted).OrderByDescending(v => v.Height).ThenByDescending(v => v.Bandwidth).FirstOrDefault()
                       ?? variants.OrderBy(v => v.Height).ThenBy(v => v.Bandwidth).First();

                plan.Video = fit.Url;
                plan.Height = fit.Height;
                if (!string.IsNullOrEmpty(fit.Audio))
                {
                    foreach (var a in audios.Where(a => a.group == fit.Audio).OrderByDescending(a => a.def))
                        if (!plan.Audio.Any(x => x.Url == a.track.Url)) plan.Audio.Add(a.track);
                }
                return plan;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                plan.Error = "Не вдалося прочитати плейлист: " + ex.Message;
                return plan;
            }
        }

        static string Attr(string line, string name)
        {
            var m = Regex.Match(line, "[:,]" + Regex.Escape(name) + "=(\"([^\"]*)\"|([^,]*))");
            if (!m.Success) return null;
            return m.Groups[2].Success && m.Groups[2].Length > 0 ? m.Groups[2].Value : m.Groups[3].Value;
        }

        static string Resolve(Uri baseUri, string u)
        {
            try { return new Uri(baseUri, u).ToString(); } catch { return u; }
        }
        #endregion


        #region Запуск
        public class PumpResult
        {
            public bool Started;
            public long Sent;
            public int ExitCode = -1;
            public string Error;
        }

        /// <summary>
        /// Запускає ffmpeg і переписує його вихід у потік, який відкриває open() (тіло відповіді або запис ZIP).
        /// open() викликається лише після перших байтів відео, тож при помилці джерела нічого не записано.
        /// </summary>
        public static async Task<PumpResult> Pump(Plan plan, string title, Func<Task<Stream>> open, CancellationToken ct)
        {
            var r = new PumpResult();
            var stderr = new StringBuilder();
            var buf = new byte[256 * 1024];

            // Друга спроба без фільтра AAC: він потрібен майже завжди, але ламає рідкісні потоки з AC3/MP3.
            foreach (bool aacFix in new[] { true, false })
            {
                lock (stderr) stderr.Clear();
                Process proc;
                try { proc = Process.Start(BuildFfmpeg(plan, title, aacFix)); }
                catch (Exception ex) { r.Error = "Не вдалося запустити ffmpeg: " + ex.Message; return r; }

                using (proc)
                {
                    var errTask = Task.Run(async () =>
                    {
                        try
                        {
                            string line;
                            while ((line = await proc.StandardError.ReadLineAsync()) != null)
                                lock (stderr) { if (stderr.Length < 8000) stderr.AppendLine(line); }
                        }
                        catch { }
                    });

                    try
                    {
                        var output = proc.StandardOutput.BaseStream;
                        int first;
                        using (var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            startCts.CancelAfter(TimeSpan.FromSeconds(90));
                            try { first = await output.ReadAsync(buf, 0, buf.Length, startCts.Token); }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { first = 0; }
                        }

                        if (first <= 0)
                        {
                            try { if (!proc.HasExited) proc.Kill(true); } catch { }
                            await Task.WhenAny(errTask, Task.Delay(2000));
                            string err; lock (stderr) err = stderr.ToString();
                            if (aacFix && err.Contains("bitstream filter")) continue;
                            r.Error = "Джерело не віддало відео. " + Tail(err);
                            return r;
                        }

                        var target = await open();
                        r.Started = true;
                        await target.WriteAsync(buf, 0, first, ct);
                        r.Sent += first;
                        int n;
                        while ((n = await output.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                        {
                            await target.WriteAsync(buf, 0, n, ct);
                            r.Sent += n;
                        }
                        await target.FlushAsync(ct);

                        await proc.WaitForExitAsync(CancellationToken.None);
                        await Task.WhenAny(errTask, Task.Delay(2000));
                        r.ExitCode = proc.ExitCode;
                        if (proc.ExitCode != 0) { string err; lock (stderr) err = stderr.ToString(); r.Error = $"ffmpeg завершився з кодом {proc.ExitCode}. " + Tail(err); }
                        return r;
                    }
                    finally
                    {
                        try { if (!proc.HasExited) proc.Kill(true); } catch { }
                    }
                }
            }
            return r;
        }

        public static string Tail(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", "").Trim();
            return s.Length > 300 ? s.Substring(s.Length - 300) : s;
        }
        #endregion

        #region ffmpeg
        public static bool TryEnter()
        {
            var gate = (Conf != null) ? _gate : null;
            if (gate == null || !gate.Wait(0)) return false;
            Interlocked.Increment(ref _active);
            return true;
        }

        public static void Leave()
        {
            Interlocked.Decrement(ref _active);
            try { _gate?.Release(); } catch (SemaphoreFullException) { }
        }

        static string Iso639_2(string lang)
        {
            if (string.IsNullOrEmpty(lang)) return null;
            switch (lang.ToLowerInvariant())
            {
                case "uk": case "ua": case "ukr": return "ukr";
                case "en": case "eng": return "eng";
                case "ru": case "rus": return "rus";
                case "ja": case "jpn": return "jpn";
                case "ko": case "kor": return "kor";
                case "pl": case "pol": return "pol";
                case "de": case "deu": case "ger": return "deu";
                case "fr": case "fra": case "fre": return "fra";
                default: return lang.Length == 3 ? lang.ToLowerInvariant() : null;
            }
        }

        public static ProcessStartInfo BuildFfmpeg(Plan plan, string title, bool aacFix = true)
        {
            var psi = new ProcessStartInfo(FfmpegPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false
            };
            var a = psi.ArgumentList;
            void Add(params string[] xs) { foreach (var x in xs) a.Add(x); }

            Add("-hide_banner", "-nostdin", "-loglevel", "error");
            bool picky = SupportsExtensionPicky();

            void Input(string url)
            {
                // Лише мережеві протоколи: плейлист не зможе підсунути file:// чи інші локальні джерела.
                Add("-protocol_whitelist", "http,https,tcp,tls,crypto");
                Add("-reconnect", "1", "-reconnect_streamed", "1", "-reconnect_on_network_error", "1", "-reconnect_delay_max", "15");
                Add("-rw_timeout", "60000000");
                if (picky) Add("-extension_picky", "0");
                Add("-i", url);
            }

            Input(plan.Video);
            foreach (var t in plan.Audio) Input(t.Url);

            Add("-map", "0:v:0?");
            if (plan.Audio.Count == 0)
                Add("-map", "0:a?");
            else
            {
                for (int i = 0; i < plan.Audio.Count; i++) Add("-map", $"{i + 1}:a:0?");
                for (int i = 0; i < plan.Audio.Count; i++)
                {
                    string lang = Iso639_2(plan.Audio[i].Lang);
                    if (lang != null) Add($"-metadata:s:a:{i}", "language=" + lang);
                    if (!string.IsNullOrEmpty(plan.Audio[i].Name)) Add($"-metadata:s:a:{i}", "title=" + plan.Audio[i].Name);
                }
                Add("-disposition:a:0", "default");
            }

            Add("-c", "copy", "-dn", "-sn", "-ignore_unknown");
            // HLS віддає AAC у вигляді ADTS; MP4 і MKV потребують іншого заголовка. Для не-AAC звуку контролер повторює запуск без фільтра.
            if (aacFix) Add("-bsf:a", "aac_adtstoasc");
            if (!string.IsNullOrEmpty(title)) Add("-metadata", "title=" + title);

            // Фрагментований MP4 можна писати в потік без перемотування; VLC, MX Player, Windows і браузери його відтворюють.
            // MKV не підходить: при копіюванні з HLS заголовок звуку ще невідомий на момент запису початку файлу.
            Add("-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1");

            return psi;
        }

        public static string SafeFileName(string name, string ext)
        {
            name = string.IsNullOrWhiteSpace(name) ? "video" : name.Trim();
            name = Regex.Replace(name, "[\\\\/:*?\"<>|\\x00-\\x1F]+", " ");
            name = Regex.Replace(name, "\\s{2,}", " ").Trim(' ', '.');
            if (name.Length > 150) name = name.Substring(0, 150).Trim();
            if (name.Length == 0) name = "video";
            return name + "." + ext;
        }

        public static string ContentDisposition(string fileName)
        {
            string ascii = Regex.Replace(fileName, "[^\\x20-\\x7E]", "_").Replace("\"", "'");
            return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
        }
        #endregion
    }
}
