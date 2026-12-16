namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    // Звичайні DLE-сайти, де пошук за IMDb ID підтверджено (аудит 16.12.2026).

    /// <summary>klonua.com: шукає за IMDb.</summary>
    public class Klonua : AshdiSite
    {
        public override string[] Hosts => new[] { "klonua" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("klonua.com", true) };
        public override int Order => 10;
        public override bool SupportsImdbSearch => true;
    }

    /// <summary>uakino.eu: шукає за IMDb; плеєр лежить у &lt;textarea class="uakino-embed__source"&gt;.</summary>
    public class UakinoEu : AshdiSite
    {
        public override string[] Hosts => new[] { "uakino.eu" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uakino.eu", true) };
        public override int Order => 11;
        public override bool SupportsImdbSearch => true;
    }

    /// <summary>lavakino.net: шукає за IMDb.</summary>
    public class Lavakino : AshdiSite
    {
        public override string[] Hosts => new[] { "lavakino" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("lavakino.net", true) };
        public override int Order => 12;
        public override bool SupportsImdbSearch => true;
    }

    /// <summary>uakino-hd.com: шукає за IMDb.</summary>
    public class UakinoHd : AshdiSite
    {
        public override string[] Hosts => new[] { "uakino-hd" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uakino-hd.com", true) };
        public override int Order => 13;
        public override bool SupportsImdbSearch => true;
    }
}
