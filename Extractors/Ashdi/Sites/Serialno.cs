namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>serialno.tv: звичайний DLE (пошук POST), картки .th-item; плеєри Ashdi і Tortuga. Пошуку за IMDb немає.</summary>
    public class Serialno : AshdiSite
    {
        public override string[] Hosts => new[] { "serialno" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("serialno.tv", true) };
        public override int Order => 14;
    }
}
