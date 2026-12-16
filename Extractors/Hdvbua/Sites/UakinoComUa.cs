using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace KMM.Harvester.Extractors.Hdvbua.Sites
{
    /// <summary>uakino.com.ua: знаходить за IMDb ID лише без префікса "tt" (аудит 16.12.2026).</summary>
    public class UakinoComUa : HdvbuaSite
    {
        public override string[] Hosts => new[] { "uakino.com.ua" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uakino.com.ua", true) };
        public override int Order => 11;

        private static string Strip(string searchStr, bool isImdbSearch)
            => isImdbSearch && searchStr.StartsWith("tt") ? searchStr.Substring(2) : searchStr;

        public override Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
            => base.SearchAsync(client, baseDomain, Strip(searchStr, isImdbSearch), isImdbSearch, ct);

        public override string BrowserSearchUrl(string baseDomain, string searchStr)
            => base.BrowserSearchUrl(baseDomain, searchStr.StartsWith("tt") ? searchStr.Substring(2) : searchStr);
    }
}
