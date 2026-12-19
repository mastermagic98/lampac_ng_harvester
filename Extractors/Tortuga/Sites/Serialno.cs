namespace KMM.Harvester.Extractors.Tortuga.Sites
{
    /// <summary>serialno.tv: звичайний DLE, плеєри tortuga.tw/embed і /vod. Пошуку за IMDb немає.</summary>
    public class Serialno : TortugaSite
    {
        public override string[] Hosts => new[] { "serialno" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("serialno.tv", true) };
        public override int Order => 6;
        public override bool SupportsImdbSearch => false;
    }
}
