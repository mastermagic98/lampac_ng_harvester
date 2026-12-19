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
    Sites/Serialno.cs          serialno.tv (звичайний DLE)
    Sites/Makhno.cs            makhno.shares.zrok.io: API IMDb → плеєр Ashdi (без пошуку DLE)
    Sites/Kinostrain.cs        kinostrain.com: JSON API, озвучки й серії мітками [ASHDI_VOD]
    Sites/UakinoBest.cs        uakino.best: заголовки браузера проти Cloudflare, ajax-пошук і playlists.php
    AshdiDirect.cs             запит і відповідь для сайтів з API (IsDirect / ResolveDirectAsync)
  Hdvbua/   так само: HdvbuaExtractor*.cs, HdvbuaSite.cs, Sites/UaSerials.cs, Sites/Eneyida.cs
  Tortuga/  так само: TortugaExtractor*.cs (+ .Crypto.cs), TortugaSite.cs,
            Sites/UaSerials.cs, Kinovezha.cs, SvitKino.cs, Eneyida.cs, Kinotron.cs
  UaflixExtractor.cs, FrankoExtractor.cs, ...   балансери з одним сайтом — один файл
  Anime/                   розділ «Аніме» (BruteForcer.SearchAnimeAsync)
    AnimeCommon.cs         назви для пошуку, номер сезону з назви, VoiceTree (озвучка → сезон → серія), AshdiVod
    AnimeOnExtractor.cs    animeon.club: сезони — окремі записи з imdbId; серія — мітка [ANIMEON_EP]{id}
    MikaiExtractor.cs      api.mikai.me: команди озвучення, провайдер ASHDI; серія — мітка [ASHDI_VOD]{url}
    BamBooExtractor.cs     bambooua.com: дорами, плейлист playerjs з прямими m3u8
    MoonAnime.cs           плеєр moonanime.art без браузера: AES-GCM + zlib, далі XOR-шари; AnimeON і Mikai
                           беруть Moon для серій, яких немає на Ashdi
    UFDubExtractor.cs      ufdub.com: фандаб-студія, сезон — окрема сторінка; плеєр video.ufdub.com,
                           серії VIDEOS.php → 302 на mp4 (розкривається під час сканування)
```

Мітки [ANIMEON_EP], [ASHDI_VOD] перетворюються на потік лише під час відтворення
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

## Свої балансери з адмінки (без коду)

Налаштування → «Свої балансери» → «Додати балансер». Опис зберігається в
`database/Harvester/custom_balancers.json`, сайти — у `config.json` під назвою балансера, як у вбудованих.
Код: `Core/CustomBalancers.cs` (опис, збереження, реєстрація `kmm_{назва}` у Lampa без перезапуску),
`Extractors/Custom/CustomExtractor.cs` (пошук і плеєр), `SearchEngine/BruteForcer.Custom.cs` (порядок пошуку),
`Controllers/HarvesterAdminController.Custom.cs` (API форми і кнопки «Перевірити»).

Що задається у формі:

- розділ (Світ / Україна / Аніме) — для яких фільмів шукати;
- пошук: DLE POST, DLE GET або свій шаблон `{domain}/search?q={query}` (ще `{year}`, `{imdb}`, `{tmdb}`),
  за IMDb і/або за назвою, правило перевірки сторінки (IMDb або назва / назва і рік / будь-який збіг),
  за потреби regex посилання на сторінку фільму в результатах;
- плеєр: iframe, адреса якого містить задану частину, з PlayerJS `file:` (як ashdi, hdvbua, zetvideo),
  або відео прямо на сторінці (`file:` чи посилання `.m3u8`/`.mp4`); Referer для відтворення.

Дані в базу пишуться в тому ж форматі, що й у ASHDI (JSON-плейлист або `посилання|||субтитри`), тож
відтворення, серіали й озвучки працюють без змін у `HarvesterController`.

Чого так не додати: плеєри з шифруванням (Tortuga), джерела з API (Franko, AnimeON), плеєри, які
віддають відео лише після JS. Для них — окремий екстрактор у коді, як описано вище.

У «Пошуку джерел» для сайту з невідомим плеєром є кнопка «Створити балансер»: вона відкриває форму
з уже підставленими сайтом, способом пошуку й адресою плеєра.
