namespace KMM.Harvester.Extractors.Hdvbua.Sites
{
    /// <summary>ua.movie: звичайний DLE, шукає за IMDb (аудит 16.12.2026).</summary>
    public class UaMovie : HdvbuaSite
    {
        public override string[] Hosts => new[] { "ua.movie" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("ua.movie", true) };
        public override int Order => 10;
    }
}
