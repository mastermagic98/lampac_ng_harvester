# Екстрактори

Модуль компілюється Roslyn-ом з усіх `*.cs` у папках з `manifest.json` → `tree`
(папка `Extractors` береться рекурсивно), тож нові файли нікуди прописувати не треба.

## Будова

```
Extractors/
  IExtractor.cs
  Common/                  спільне для всіх балансерів
    SiteBase.cs            базовий клас сайту + реєстр (знаходить файли сайтів сам)
    DleSearch.cs           стандартний пошук DLE (index.php?do=search)
    TitleMatch.cs          порівняння назв і правила "це той фільм"
    HeadlessBrowser.cs     headless Playwright, коли сайт показує захист
    SearchCard.cs, TextUtil.cs
  Ashdi/
    AshdiExtractor.cs          порядок пошуку (однаковий для всіх сайтів)
    AshdiExtractor.Player.cs   розбір плеєра ashdi.vip
    AshdiSite.cs               поведінка звичайного DLE-сайту за замовчуванням
    Sites/UaSerials.cs         uaserials.fm
    Sites/Kinotron.cs          kinotron.tv
    Sites/SvitKino.cs          svitkino.online
    Sites/Eneyida.cs, UaTut.cs правила для цих адрес, якщо їх додати в ASHDI
  Hdvbua/   так само: HdvbuaExtractor*.cs, HdvbuaSite.cs, Sites/UaSerials.cs, Sites/Eneyida.cs
  Tortuga/  так само: TortugaExtractor*.cs (+ .Crypto.cs), TortugaSite.cs,
            Sites/UaSerials.cs, Kinovezha.cs, SvitKino.cs, Eneyida.cs, Kinotron.cs
  UaflixExtractor.cs, FrankoExtractor.cs, ...   балансери з одним сайтом — один файл
  UafilmExtractor.cs       uafilm.me (JSON API, збіг за IMDb/TMDB); серії — мітка [UAFILM_WATCH]{id}
  Anime/                   розділ «Аніме» (BruteForcer.SearchAnimeAsync)
    AnimeCommon.cs         назви для пошуку, номер сезону з назви, VoiceTree (озвучка → сезон → серія), AshdiVod
    AnimeOnExtractor.cs    animeon.club: сезони — окремі записи з imdbId; серія — мітка [ANIMEON_EP]{id}
    MikaiExtractor.cs      api.mikai.me: команди озвучення, провайдер ASHDI; серія — мітка [ASHDI_VOD]{url}
    BamBooExtractor.cs     bambooua.com: дорами, плейлист playerjs з прямими m3u8
```

Мітки [ANIMEON_EP], [ASHDI_VOD], [UAFILM_WATCH] перетворюються на потік лише під час відтворення
(`/harvester/vod/video` у HarvesterController), щоб пошук не робив запит на кожну серію.
AnimeON і Mikai шукаються лише для анімації; BamBoo — для всіх тайтлів розділу «Аніме»
(японські й корейські; тайські та китайські BruteForcer блокує раніше, крім режиму ignore_blocks).

## Як змінити сайт

Відкрийте його файл у `Sites/` і змініть лише те, що там є. Решта (пошук DLE,
перевірка назви, плеєр) спільна і лежить у базовому класі балансера.

## Як додати сайт

Створіть один файл, наприклад `Extractors/Ashdi/Sites/NewSite.cs`:

```csharp
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    public class NewSite : AshdiSite
    {
        // Частина адреси, за якою впізнається сайт.
        public override string[] Hosts => new[] { "newsite" };
        // З'явиться в config.json і в адмінці (домен, увімкнено).
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("newsite.tv", true) };
        public override int Order => 4;

        // Далі — лише те, чим сайт відрізняється від звичайного DLE, наприклад:
        // public override bool SupportsImdbSearch => true;
        // public override bool AcceptPage(PageCheck page) => page.ImdbOrTitle;
        // public override string BrowserSearchUrl(string baseDomain, string q) => $"{baseDomain}/search?q={q}";
    }
}
```

Що можна перевизначити — дивіться коментарі в `AshdiSite.cs`, `HdvbuaSite.cs`, `TortugaSite.cs`.
Адресу без власного файлу (додану вручну в адмінці) балансер обробляє як звичайний DLE-сайт.

Імена класів сайтів мають бути унікальні в межах папки балансера: однакові імена
в різних балансерах (`Ashdi.Sites.UaSerials` і `Tortuga.Sites.UaSerials`) — нормально.

## Пошук нових сайтів (вкладка «Пошук джерел»)

Код у `SearchEngine/SourceFinder/`:

- `SiteProbe.cs` перевіряє сайт: мова, рушій (DLE/WordPress), які способи пошуку знаходять фільм
  (IMDb, TMDB, назва, оригінальна назва, рік на сторінці), який балансер у плеєрі і чи плеєр віддає потік.
- `BalancerFingerprints.cs` — за якими адресами плеєра впізнається балансер. Коли з'являється новий
  екстрактор, допишіть його сюди з `ConfigKey` (і `AcceptsNewSites = true`, якщо він працює на будь-якому
  DLE-сайті), щоб пошук пропонував кнопку «Додати».
- `WebDiscovery.cs` — вебпошук (Brave Search API за ключем і/або DuckDuckGo) і перевірка знайдених сайтів.

Результати: `database/Harvester/source_finder.json`, налаштування: `database/Harvester/finder.json`.
