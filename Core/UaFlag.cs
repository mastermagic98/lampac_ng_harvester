using System;
using System.Collections.Generic;
using System.Linq;

namespace KMM.Harvester.Core
{
    /// <summary>
    /// Відповідь для прапора на картках (плагін Nightingale): чи має harvester відео українською для тайтлу.
    /// Дивиться лише в базу знайденого і не запускає пошук: одна сторінка каталогу — це десятки карток.
    /// </summary>
    public static class UaFlag
    {
        public const int Found = 1;     // є хоча б один робочий балансер
        public const int NotFound = 0;  // шукали, нічого придатного немає
        public const int Unknown = -1;  // у базі ще немає

        // Запис цих балансерів не доводить, що відео українською: VidLink — міжнародний плеєр за IMDb/TMDB,
        // DTube за відсутності точного збігу бере перше відео з пошуку.
        private static readonly HashSet<string> NotProof = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "VidLink", "DTube" };

        public static int Check(long tmdbId, bool isTv)
        {
            var entry = HarvesterDB.GetEntry(tmdbId, isTv);
            if (entry == null || entry.Balancers.IsEmpty) return Unknown;

            // «Приховати інші»: у Lampa лишається тільки UAkinoTV, тож діє і його список дозволених балансерів.
            var uakino = Site("UAkinoTV");
            bool onlyUakino = IsOn(uakino, "enable_balancer", false) && IsOn(uakino, "hide_others", false);

            foreach (var b in entry.Balancers)
            {
                if (NotProof.Contains(b.Key) || HarvesterDB.IsVirtualProvider(b.Key) || !HasStream(b.Value)) continue;
                if (!IsOn(Site(b.Key), "enable_balancer", true)) continue;
                if (onlyUakino && !IsOn(uakino, "allow_" + b.Key, true)) continue;
                return Found;
            }
            return NotFound;
        }

        private static bool HasStream(string value)
        {
            string v = value?.Trim();
            return !string.IsNullOrEmpty(v) && v != "NOT_FOUND" && v != "[]" && v != "{}";
        }

        private static Dictionary<string, bool> Site(string name) =>
            HarvesterConfig.Sites.FirstOrDefault(x => x.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

        private static bool IsOn(Dictionary<string, bool> cfg, string key, bool def)
        {
            if (cfg == null) return def;
            foreach (var x in cfg)
                if (x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) return x.Value;
            return def;
        }
    }
}
