using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Tortuga.Sites
{
    /// <summary>kinotron.tv (якщо додати в Tortuga): сторінку приймаємо за IMDb або назвою.</summary>
    public class Kinotron : TortugaSite
    {
        public override string[] Hosts => new[] { "kinotron" };

        public override bool AcceptPage(PageCheck page) => page.ImdbOrTitle;
    }
}
