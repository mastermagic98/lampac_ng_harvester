using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>eneyida.tv (якщо додати в ASHDI): сторінку приймаємо лише за назвою і роком.</summary>
    public class Eneyida : AshdiSite
    {
        public override string[] Hosts => new[] { "eneyida" };

        public override bool AcceptPage(PageCheck page) => page.TitleAndYear;
    }
}
