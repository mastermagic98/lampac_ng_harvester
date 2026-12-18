using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Hdvbua.Sites
{
    /// <summary>
    /// uafilm.me: DLE (lazydev dle_search). Шукає лише за українською назвою: оригінальна назва й IMDb дають 0 результатів
    /// (перевірено 18.12.2026). Плеєр у &lt;div id="watch-player" data-player-url="franko..." data-player-backup-url="https://hdvbua.pro/embed/..."&gt;.
    /// Franko модуль бере напряму за IMDb, тут — запасний hdvbua. Сторінку приймаємо за назвою і роком; у серіалів сайт ставить рік останнього сезону
    /// (Breaking Bad = 2013), тому тоді достатньо точної оригінальної назви на сторінці.
    /// </summary>
    public class Uafilm : HdvbuaSite
    {
        public override string[] Hosts => new[] { "uafilm" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uafilm.me", true) };
        public override int Order => 12;

        public override bool SupportsImdbSearch => false;

        public override bool AcceptPage(PageCheck page) => page.TitleMatch && (!page.HasYear || page.YearMatch || page.OrigTitleExact);
    }
}
