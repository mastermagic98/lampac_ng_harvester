using Microsoft.AspNetCore.Http;
using Shared.Models;
using Shared.Models.Base;
using Shared.Models.Events;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Models.Online.Settings;
using System.Collections.Generic;
using System.Linq;
using KMM.Harvester.Core;

namespace KMM.Harvester
{
    public class OnlineApi : IModuleOnline
    {
        public List<ModuleOnlineItem> Invoke(HttpContext httpContext, RequestModel requestInfo, string host, OnlineEventsModel args)
        {
            var online = new List<ModuleOnlineItem>();
            HarvesterConfig.Load();

            bool uakinoEnabled = false;
            bool hideOthers = false;

            if (HarvesterConfig.Sites.TryGetValue("UAkinoTV", out var uakinoCfg)) {
                uakinoCfg.TryGetValue("enable_balancer", out uakinoEnabled);
                uakinoCfg.TryGetValue("hide_others", out hideOthers);
            }

            if (uakinoEnabled && hideOthers) {
                if (ModInit.TortugaSettings != null) ModInit.TortugaSettings.enable = false;
                if (ModInit.AshdiSettings != null) ModInit.AshdiSettings.enable = false;
                if (ModInit.UAflixSettings != null) ModInit.UAflixSettings.enable = false;
                if (ModInit.HdvbuaSettings != null) ModInit.HdvbuaSettings.enable = false;
                if (ModInit.FrankoSettings != null) ModInit.FrankoSettings.enable = false;
                if (ModInit.MoviesTapeSettings != null) ModInit.MoviesTapeSettings.enable = false;
                if (ModInit.DTubeSettings != null) ModInit.DTubeSettings.enable = false;
                if (ModInit.VidLinkSettings != null) ModInit.VidLinkSettings.enable = false;
                if (ModInit.OnePlusOneSettings != null) ModInit.OnePlusOneSettings.enable = false;
                if (ModInit.LiveamSettings != null) ModInit.LiveamSettings.enable = false;
                if (ModInit.TeleportalSettings != null) ModInit.TeleportalSettings.enable = false;
                if (ModInit.UAFilmSettings != null) ModInit.UAFilmSettings.enable = false;
                if (ModInit.AnimeONSettings != null) ModInit.AnimeONSettings.enable = false;
                if (ModInit.MikaiSettings != null) ModInit.MikaiSettings.enable = false;
                if (ModInit.BamBooSettings != null) ModInit.BamBooSettings.enable = false;

                if (ModInit.UAkinoTVSettings != null) {
                    ModInit.UAkinoTVSettings.enable = true;
                    online.Add(new ModuleOnlineItem(ModInit.UAkinoTVSettings, "kmm_uakino"));
                }
                return online;
            }

            bool IsEnabled(string name) {
                if (name == "UAkinoTV") return uakinoEnabled;
                if (HarvesterConfig.Sites.TryGetValue(name, out var cfg)) {
                    if (cfg.TryGetValue("enable_balancer", out bool en) && !en) return false;
                }
                return true;
            }

            void AddIfEnabled(OnlinesSettings settings, string key, string name) {
                if (settings != null) {
                    settings.enable = IsEnabled(name);
                    if (settings.enable) online.Add(new ModuleOnlineItem(settings, key));
                }
            }

            if (uakinoEnabled && ModInit.UAkinoTVSettings != null) {
                ModInit.UAkinoTVSettings.enable = true;
                online.Add(new ModuleOnlineItem(ModInit.UAkinoTVSettings, "kmm_uakino"));
            }

            AddIfEnabled(ModInit.TortugaSettings, "kmm_tortuga", "Tortuga");
            AddIfEnabled(ModInit.AshdiSettings, "kmm_ashdi", "ASHDI");
            AddIfEnabled(ModInit.UAflixSettings, "kmm_uaflix", "UAflix");
            AddIfEnabled(ModInit.HdvbuaSettings, "kmm_hdvbua", "Hdvbua");
            AddIfEnabled(ModInit.FrankoSettings, "kmm_franko", "Franko");
            AddIfEnabled(ModInit.MoviesTapeSettings, "kmm_moviestape", "MoviesTape");
            AddIfEnabled(ModInit.DTubeSettings, "kmm_dtube", "DTube");
            AddIfEnabled(ModInit.VidLinkSettings, "kmm_vidlink", "VidLink");
            AddIfEnabled(ModInit.OnePlusOneSettings, "kmm_1plus1", "1plus1");
            AddIfEnabled(ModInit.LiveamSettings, "kmm_liveam", "Liveam");
            AddIfEnabled(ModInit.TeleportalSettings, "kmm_teleportal", "Teleportal");
            AddIfEnabled(ModInit.UAFilmSettings, "kmm_uafilm", "UAFilm");

            // Розділ «Аніме»: українське аніме — лише для аніме-карток, дорами BamBoo — для азійських.
            string lang = (args?.original_language ?? "").Split('|')[0].Trim().ToLowerInvariant();
            bool asian = lang is "ja" or "ko" or "zh" or "cn" or "th" or "vi" or "tl";
            if (args != null && args.isanime) {
                AddIfEnabled(ModInit.AnimeONSettings, "kmm_animeon", "AnimeON");
                AddIfEnabled(ModInit.MikaiSettings, "kmm_mikai", "Mikai");
            }
            if (args != null && (args.isanime || asian))
                AddIfEnabled(ModInit.BamBooSettings, "kmm_bamboo", "BamBoo");

            // Свої балансери з адмінки: з'являються в Lampa одразу після збереження, без перезапуску.
            int idx = 20;
            foreach (var cb in CustomBalancers.All) {
                var cs = CustomBalancers.GetSettings(cb, idx++);
                AddIfEnabled(cs, cb.SysName, cb.Name);
            }

            return online;
        }
    }
}
