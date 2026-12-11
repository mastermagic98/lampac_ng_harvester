namespace KMM.Harvester.Extractors.Common
{
    /// <summary>Картка з результатів пошуку на сайті: посилання, назва і оригінальна назва.</summary>
    public class SearchCard
    {
        public string Link;
        public string Title;
        public string OrigTitle;

        public SearchCard(string link, string title, string origTitle)
        {
            Link = link;
            Title = title ?? "";
            OrigTitle = origTitle ?? "";
        }
    }
}
