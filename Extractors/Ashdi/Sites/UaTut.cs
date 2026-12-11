namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>uatut (якщо додати в ASHDI): звичайний DLE, але шукає й за IMDb.</summary>
    public class UaTut : AshdiSite
    {
        public override string[] Hosts => new[] { "uatut" };

        public override bool SupportsImdbSearch => true;
    }
}
