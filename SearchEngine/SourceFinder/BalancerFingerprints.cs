using System;
using System.Collections.Generic;
using System.Linq;

namespace KMM.Harvester.SearchEngine.SourceFinder
{
    /// <summary>Відомий балансер (плеєр): за якими адресами iframe його впізнати і чи є для нього екстрактор у модулі.</summary>
    public class BalancerFingerprint
    {
        /// <summary>Назва для таблиці.</summary>
        public string Name;
        /// <summary>Ключ балансера в config.json, куди можна додати сайт. null, якщо екстрактора немає.</summary>
        public string ConfigKey;
        /// <summary>Чи можна просто додати сайт у config.json (балансер шукає на будь-якому DLE-сайті).</summary>
        public bool AcceptsNewSites;
        /// <summary>Модуль бере цей плеєр напряму за IMDb/TMDB, без сайту (сайт додавати не треба).</summary>
        public bool Direct;
        /// <summary>Частини адреси плеєра.</summary>
        public string[] Hosts;
    }

    /// <summary>
    /// Відбитки балансерів. Перші — ті, що вже має модуль; далі — поширені плеєри без екстрактора,
    /// щоб у таблиці було видно, під що варто писати новий екстрактор.
    /// Новий балансер достатньо дописати сюди.
    /// </summary>
    public static class BalancerFingerprints
    {
        public static readonly List<BalancerFingerprint> All = new List<BalancerFingerprint> {
            // Є екстрактор, сайти додаються в config.json.
            new BalancerFingerprint { Name = "ASHDI", ConfigKey = "ASHDI", AcceptsNewSites = true, Hosts = new[] { "ashdi.vip", "ashdi." } },
            new BalancerFingerprint { Name = "Tortuga", ConfigKey = "Tortuga", AcceptsNewSites = true, Hosts = new[] { "tortuga.tw", "tortuga.wtf", "tortuga." } },
            new BalancerFingerprint { Name = "Hdvbua", ConfigKey = "Hdvbua", AcceptsNewSites = true, Hosts = new[] { "hdvbua." } },
            // Є екстрактор, але він прив'язаний до одного сайту.
            new BalancerFingerprint { Name = "Franko", ConfigKey = "Franko", Direct = true, Hosts = new[] { "franko.uacdn", "uacdn.online" } },
            new BalancerFingerprint { Name = "UAflix (vod)", ConfigKey = "UAflix", Hosts = new[] { "uafix.net/vod", "zetvideo." } },
            new BalancerFingerprint { Name = "MoviesTape", ConfigKey = "MoviesTape", Hosts = new[] { "moviestape." } },
            new BalancerFingerprint { Name = "BamBoo", ConfigKey = "BamBoo", Direct = true, Hosts = new[] { "hls.bambooua", "friends.bambooua" } },
            // Без екстрактора.
            new BalancerFingerprint { Name = "Kodik", Hosts = new[] { "kodik.", "kodikapi", "aniqit." } },
            new BalancerFingerprint { Name = "Alloha", Hosts = new[] { "alloha.", "alloeclub", "allohalive", "thealloha" } },
            new BalancerFingerprint { Name = "Collaps", Hosts = new[] { "collaps.", "delivembd", "api.namy.ws", "kinokrad" } },
            new BalancerFingerprint { Name = "VideoCDN", Hosts = new[] { "videocdn.", "vcdn", "svetacdn", "kinoplay" } },
            new BalancerFingerprint { Name = "HDVB", Hosts = new[] { "hdvb.", "vb17", "farsihd" } },
            new BalancerFingerprint { Name = "Voidboost/Rezka", Hosts = new[] { "voidboost.", "rezka.", "hdrezka" } },
            new BalancerFingerprint { Name = "Bazon", Hosts = new[] { "bazon." } },
            new BalancerFingerprint { Name = "CDNMovies", Hosts = new[] { "cdnmovies." } },
            new BalancerFingerprint { Name = "Vidsrc", Hosts = new[] { "vidsrc.", "vidlink.", "embed.su", "2embed" } },
            new BalancerFingerprint { Name = "Moonwalk-like", Hosts = new[] { "moonwalk.", "mastarti" } },
            new BalancerFingerprint { Name = "UMT", Hosts = new[] { "umt-player", "umtvplayer" } },
            // Аніме-плеєри: MoonAnime розшифровується без браузера (Extractors/Anime/MoonAnime.cs), але лише всередині AnimeON і Mikai.
            new BalancerFingerprint { Name = "MoonAnime", Hosts = new[] { "moonanime.", "mooncdn." } },
            new BalancerFingerprint { Name = "Fenix", Hosts = new[] { "fenixplay." } },
            new BalancerFingerprint { Name = "UFDub", ConfigKey = "UFDub", Direct = true, Hosts = new[] { "video.ufdub." } },
        };

        /// <summary>Адреси, які не є плеєрами фільму (трейлери, реклама, соцмережі).</summary>
        private static readonly string[] Ignored = {
            "youtube.", "youtu.be", "trailer", "tr=1", "facebook.", "twitter.", "t.me/", "telegram.", "vk.com", "googletagmanager",
            "google.com/recaptcha", "doubleclick", "yandex.", "disqus", "instagram.", "tiktok.", "about:blank", "mc.yandex", "googlesyndication",
            "cloudflare.com", "hcaptcha", "addthis", "sharethis", "gravatar"
        };

        public static bool IsIgnored(string url) {
            if (string.IsNullOrWhiteSpace(url)) return true;
            string u = url.ToLowerInvariant();
            return Ignored.Any(i => u.Contains(i));
        }

        /// <summary>Відомий балансер за адресою плеєра або null.</summary>
        public static BalancerFingerprint Match(string playerUrl) {
            if (string.IsNullOrEmpty(playerUrl)) return null;
            string u = playerUrl.ToLowerInvariant();
            foreach (var fp in All)
                if (fp.Hosts.Any(h => u.Contains(h))) return fp;
            return null;
        }

        /// <summary>Хост адреси без www., або сама адреса, якщо її не розібрати.</summary>
        public static string HostOf(string url) {
            try {
                if (url.StartsWith("//")) url = "https:" + url;
                return new Uri(url).Host.ToLowerInvariant().Replace("www.", "");
            } catch { return url; }
        }
    }
}
