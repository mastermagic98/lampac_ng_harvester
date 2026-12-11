using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Hdvbua.Sites
{
    /// <summary>eneyida.tv: за IMDb не шукає, сторінку приймаємо лише за назвою і роком.</summary>
    public class Eneyida : HdvbuaSite
    {
        public override string[] Hosts => new[] { "eneyida" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("eneyida.tv", true) };
        public override int Order => 2;

        public override bool SupportsImdbSearch => false;

        public override bool AcceptPage(PageCheck page) => page.TitleAndYear;
    }
}
