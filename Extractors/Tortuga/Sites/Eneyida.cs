using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Tortuga.Sites
{
    /// <summary>eneyida.tv (якщо додати в Tortuga): сторінку приймаємо лише за назвою і роком.</summary>
    public class Eneyida : TortugaSite
    {
        public override string[] Hosts => new[] { "eneyida" };

        public override bool AcceptPage(PageCheck page) => page.TitleAndYear;
    }
}
