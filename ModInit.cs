using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json.Linq;
using Shared.Models.Online.Settings;
using Shared.Models.Module;
using Shared.Models.Module.Interfaces;
using Shared.Models;
using Shared.Services;
using Shared.Models.Events;
using KMM.Harvester.Core;
using KMM.Harvester.SearchEngine;

namespace KMM.Harvester
{
    public class ModInit : IModuleLoaded
    {
        public static double Version => 5.0;
        public static OnlinesSettings UAkinoTVSettings;
        public static OnlinesSettings TortugaSettings;
        public static OnlinesSettings AshdiSettings;
        public static OnlinesSettings UAflixSettings;
        public static OnlinesSettings HdvbuaSettings;

        public static OnlinesSettings MoviesTapeSettings;
        public static OnlinesSettings DTubeSettings;

        public static OnlinesSettings VidLinkSettings;
        public static OnlinesSettings OnePlusOneSettings;
        public static OnlinesSettings TeleportalSettings;
        public static OnlinesSettings LiveamSettings;

        public static OnlinesSettings AnimeONSettings;
        public static OnlinesSettings MikaiSettings;
        public static OnlinesSettings BamBooSettings;
        public static OnlinesSettings UFDubSettings;

        public void Loaded(InitspaceModel initspace)
        {
            EventListener.Accsdb += (ev) => {
                string path = ev.httpContext.Request.Path.Value;
                // Плагін і файл завантаження відкриває браузер пристрою без облікових даних Lampa;
                // сам ендпоінт приймає лише посилання на потоки цього ж сервера.
                // Nightingale віддає лише «є/немає» для TMDB id.
                // «Особи» віддають лише загальнодоступні дані про акторів.
                if (path != null && (path.Contains("/lite/kmm_uakino/count") || path.Contains("/lite/kmm_uakino/next")
                    || path.StartsWith("/harvester/download", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/harvester/nightingale", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/harvester/persons", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/harvester/calendar", StringComparison.OrdinalIgnoreCase))) {
                    ev.requestInfo.IsAnonymousRequest = true;
                    return true;
                }
                return false;
            };

            HarvesterConfig.Load();
            HarvesterDB.Load();

            // Реєструємо всі балансери в системі з увімкненим станом за замовчуванням, 
            // а динамічне приховування/відображення делегуємо контролеру OnlineApi
            UAkinoTVSettings = InitBalancer("kmm_uakino", "UAkinoTV", 0);
            TortugaSettings = InitBalancer("kmm_tortuga", "Tortuga", 1);
            AshdiSettings = InitBalancer("kmm_ashdi", "ASHDI", 2);
            UAflixSettings = InitBalancer("kmm_uaflix", "UAflix", 3);
            HdvbuaSettings = InitBalancer("kmm_hdvbua", "HDVB UA", 4);

            MoviesTapeSettings = InitBalancer("kmm_moviestape", "MoviesTape", 7);
            DTubeSettings = InitBalancer("kmm_dtube", "DTube", 8);

            VidLinkSettings = InitBalancer("kmm_vidlink", "VidLink", 9);
            OnePlusOneSettings = InitBalancer("kmm_1plus1", "1+1 Video", 10);
            LiveamSettings = InitBalancer("kmm_liveam", "Liveam", 11);
            TeleportalSettings = InitBalancer("kmm_teleportal", "Teleportal", 12);

            AnimeONSettings = InitBalancer("kmm_animeon", "AnimeON", 14);
            MikaiSettings = InitBalancer("kmm_mikai", "Mikai", 15);
            BamBooSettings = InitBalancer("kmm_bamboo", "BamBoo", 16);
            UFDubSettings = InitBalancer("kmm_ufdub", "UFDub", 17);

            AddSearch("kmm_uakino");
            AddSearch("kmm_tortuga");
            AddSearch("kmm_ashdi");
            AddSearch("kmm_uaflix");
            AddSearch("kmm_hdvbua");
            AddSearch("kmm_moviestape");
            AddSearch("kmm_dtube");
            AddSearch("kmm_vidlink");
            AddSearch("kmm_1plus1");
            AddSearch("kmm_liveam");
            AddSearch("kmm_teleportal");
            AddSearch("kmm_animeon");
            AddSearch("kmm_mikai");
            AddSearch("kmm_bamboo");
            AddSearch("kmm_ufdub");

            // Свої балансери з адмінки (database/Harvester/custom_balancers.json).
            int customIndex = 20;
            foreach (var cb in CustomBalancers.All) CustomBalancers.GetSettings(cb, customIndex++);

            // Щоденне оновлення з kinobazaua.com (перший запуск — повний імпорт).
            if (!HarvesterScheduler.ExtraDailyJobs.Contains(KinobazaSync.DailyJob))
                HarvesterScheduler.ExtraDailyJobs.Add(KinobazaSync.DailyJob);
            // Дати серій серіалів бази з TVmaze: за ними планувальник дошукує дубляж.
            if (!HarvesterScheduler.ExtraDailyJobs.Contains(CalendarSync.DailyJob))
                HarvesterScheduler.ExtraDailyJobs.Add(CalendarSync.DailyJob);
            // Календар усіх серіалів і фільмів для плагіна Lampa.
            if (!HarvesterScheduler.ExtraDailyJobs.Contains(ReleaseCalendar.BuildAsync))
                HarvesterScheduler.ExtraDailyJobs.Add(ReleaseCalendar.BuildAsync);

            HarvesterScheduler.StartBackgroundWorker();
        }

        private void AddSearch(string name) {
            if (Shared.CoreInit.conf.online.with_search == null) {
                Shared.CoreInit.conf.online.with_search = new System.Collections.Generic.HashSet<string>();
            }
            if (!Shared.CoreInit.conf.online.with_search.Contains(name)) {
                Shared.CoreInit.conf.online.with_search.Add(name);
            }
        }

        private OnlinesSettings InitBalancer(string sysName, string displayName, int index)
        {
            var def = new OnlinesSettings(sysName, "{localhost}/lite/" + sysName, streamproxy: true)
            { displayname = displayName, displayindex = index };

            var defaults = JObject.FromObject(def);
            defaults["enable"] = true;

            var conf = ModuleInvoke.Init(sysName, defaults);
            conf["enable"] = true;

            return conf.ToObject<OnlinesSettings>();
        }

        public void Dispose()
        {
            HarvesterScheduler.StopBackgroundWorker();
        }
    }
}
