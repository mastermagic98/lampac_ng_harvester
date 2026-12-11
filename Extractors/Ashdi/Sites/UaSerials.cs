using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>uaserials.fm: шукає і за IMDb, серіали бувають у розділі фільмів.</summary>
    public class UaSerials : AshdiSite
    {
        public override string[] Hosts => new[] { "uaserials" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("uaserials.fm", true) };
        public override int Order => 1;

        public override bool SupportsImdbSearch => true;
        public override bool AllowFilmPagesForTv => true;

        public override Task<string> SearchAsync(HttpClient client, string baseDomain, string searchStr, bool isImdbSearch, CancellationToken ct)
        {
            // За IMDb — GET-запитом, за назвою — звичайною формою DLE.
            if (isImdbSearch) return DleSearch.GetAsync(client, DleSearch.GetUrl(baseDomain, searchStr), ct);
            return base.SearchAsync(client, baseDomain, searchStr, isImdbSearch, ct);
        }

        public override bool AcceptPage(PageCheck page) => page.ImdbOrTitle;
    }
}
