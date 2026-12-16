namespace KMM.Harvester.Extractors.Tortuga.Sites
{
    /// <summary>kinovezha.tv: звичайний DLE-сайт, нічого особливого.</summary>
    public class Kinovezha : TortugaSite
    {
        public override string[] Hosts => new[] { "kinovezha" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("kinovezha.tv", true) };
        public override int Order => 2;
    }
}
