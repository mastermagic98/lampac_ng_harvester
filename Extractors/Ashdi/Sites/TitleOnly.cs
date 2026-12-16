namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    // Сайти з аудиту 16.12.2026, які шукають лише за назвою: за замовчуванням вимкнені.

    /// <summary>Дзеркала uaserials (.vip, .fun): лише пошук за назвою; uaserials.fun віддає плеєр у JSON-LD embedUrl.</summary>
    public class UaSerialsMirror : AshdiSite
    {
        // Order менший за UaSerials, щоб ці дзеркала не підхопив загальний хост "uaserials".
        public override string[] Hosts => new[] { "uaserials.vip", "uaserials.fun" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uaserials.vip", false), ("uaserials.fun", false) };
        public override int Order => 0;
        public override bool SupportsImdbSearch => false;
        public override bool AllowFilmPagesForTv => true;
    }

    /// <summary>ekino.club: лише пошук за назвою.</summary>
    public class Ekino : AshdiSite
    {
        public override string[] Hosts => new[] { "ekino.club" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("ekino.club", false) };
        public override int Order => 20;
    }
}
