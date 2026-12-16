using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>kinotron.tv: звичайний DLE, сторінку приймаємо лише за IMDb або назвою.</summary>
    public class Kinotron : AshdiSite
    {
        public override string[] Hosts => new[] { "kinotron" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("kinotron.tv", true) };
        public override int Order => 2;

        public override bool AcceptPage(PageCheck page) => page.ImdbOrTitle;
    }
}
