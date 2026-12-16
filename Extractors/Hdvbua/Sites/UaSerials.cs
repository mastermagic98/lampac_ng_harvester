using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Hdvbua.Sites
{
    /// <summary>uaserials.fm / uaserials.my: пошук за IMDb GET-запитом, бічну колонку не відрізаємо.</summary>
    public class UaSerials : HdvbuaSite
    {
        public override string[] Hosts => new[] { "uaserials" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uaserials.fm", true), ("uaserials.my", true) };
        public override int Order => 1;

        public override bool StripAside => false;

        public override Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
        {
            if (isImdbSearch) return DleSearch.GetAsync(client, DleSearch.GetUrl(baseDomain, searchStr), ct);
            return base.SearchAsync(client, baseDomain, searchStr, isImdbSearch, ct);
        }

        public override bool AcceptPage(PageCheck page) => page.ImdbOrTitle;
    }
}
