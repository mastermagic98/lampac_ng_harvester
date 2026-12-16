using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Tortuga.Sites
{
    /// <summary>uaserials.com: за IMDb не шукає, сторінку приймаємо за IMDb або назвою.</summary>
    public class UaSerials : TortugaSite
    {
        public override string[] Hosts => new[] { "uaserials" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uaserials.com", true) };
        public override int Order => 1;

        public override bool SupportsImdbSearch => false;

        public override bool AcceptPage(PageCheck page) => page.ImdbOrTitle;
    }
}
