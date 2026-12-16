using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Playwright;

namespace KMM.Harvester.Extractors.Common
{
    /// <summary>
    /// Один сайт, на якому балансер шукає плеєр (наприклад, uaserials.fm для ASHDI).
    /// Кожен сайт лежить в окремому файлі Extractors/{Балансер}/Sites/*.cs.
    /// Новий файл сайту підхоплюється сам: реєструвати його ніде не треба.
    /// </summary>
    public abstract class SiteBase
    {
        /// <summary>Частини адреси, за якими впізнається сайт (порівняння "адреса містить ...").</summary>
        public abstract string[] Hosts { get; }

        /// <summary>Адреси, які з'являються в config.json і в адмінці за замовчуванням: домен і чи увімкнений.</summary>
        public virtual (string Domain, bool Enabled)[] DefaultDomains => Array.Empty<(string, bool)>();

        /// <summary>Порядок сайту в списку адмінки (менше — вище).</summary>
        public virtual int Order => 100;

        /// <summary>Чи належить адреса цьому сайту.</summary>
        public virtual bool Matches(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;
            foreach (var h in Hosts)
                if (!string.IsNullOrEmpty(h) && url.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        /// <summary>Кукі, які треба поставити в браузері перед відкриттям адреси (для будь-якого сайту балансера).</summary>
        public virtual IEnumerable<Cookie> BrowserCookies(Uri uri) => Enumerable.Empty<Cookie>();
    }

    /// <summary>Знаходить усі класи сайтів типу T у модулі.</summary>
    public static class SiteRegistry<T> where T : SiteBase
    {
        private static readonly Lazy<T[]> _all = new Lazy<T[]>(Discover);

        public static IReadOnlyList<T> All => _all.Value;

        /// <summary>Сайт, якому належить адреса, або fallback, якщо жоден не підійшов.</summary>
        public static T Find(string url, T fallback)
        {
            foreach (var s in All) if (s.Matches(url)) return s;
            return fallback;
        }

        /// <summary>Адреси за замовчуванням з усіх файлів сайтів, у порядку Order.</summary>
        public static Dictionary<string, bool> DefaultDomains()
        {
            var res = new Dictionary<string, bool>();
            foreach (var s in All)
                foreach (var d in s.DefaultDomains)
                    if (!res.ContainsKey(d.Domain)) res[d.Domain] = d.Enabled;
            return res;
        }

        /// <summary>Кукі для браузера від усіх сайтів балансера.</summary>
        public static List<Cookie> BrowserCookies(string url)
        {
            var list = new List<Cookie>();
            try {
                var uri = new Uri(url);
                foreach (var s in All) list.AddRange(s.BrowserCookies(uri));
            } catch { }
            return list;
        }

        private static T[] Discover()
        {
            Type[] types;
            try { types = typeof(T).Assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }

            return types
                .Where(t => !t.IsAbstract && typeof(T).IsAssignableFrom(t) && t.GetConstructor(Type.EmptyTypes) != null)
                .Select(t => (T)Activator.CreateInstance(t))
                .OrderBy(s => s.Order).ThenBy(s => s.GetType().Name, StringComparer.Ordinal)
                .ToArray();
        }
    }
}
