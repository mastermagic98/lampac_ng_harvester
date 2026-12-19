using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>
    /// makhno.shares.zrok.io (раніше Wormhole): тунель IMDb → плеєр Ashdi.
    /// GET /?imdb_id=tt... → {"play":"https://ashdi.vip/vod/..."} або "Не знайдено". Пошуку за назвою немає.
    /// Адреса — тунель zrok, тож може змінитися: тоді нову адресу задають в адмінці (дзеркала).
    /// </summary>
    public class Makhno : AshdiSite
    {
        public override string[] Hosts => new[] { "makhno." };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("makhno.shares.zrok.io", true) };
        public override int Order => 0;

        public override bool IsDirect => true;
        public override bool SupportsImdbSearch => true;

        public override async Task<AshdiDirectResult> ResolveDirectAsync(HttpClient client, string baseDomain, AshdiQuery q, CancellationToken ct)
        {
            if (!q.IsImdbSearch || string.IsNullOrEmpty(q.ImdbId) || !q.ImdbId.StartsWith("tt")) return null;

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseDomain}/?imdb_id={Uri.EscapeDataString(q.ImdbId)}");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            // Інакше zrok віддає браузерному User-Agent сторінку-попередження замість відповіді.
            req.Headers.TryAddWithoutValidation("skip_zrok_interstitial", "1");
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;

            string body = (await res.Content.ReadAsStringAsync()).Trim();
            if (!body.StartsWith("{")) return null;

            string play = JObject.Parse(body)["play"]?.ToString();
            if (string.IsNullOrEmpty(play) || play.IndexOf("ashdi", StringComparison.OrdinalIgnoreCase) < 0) return null;
            if (play.StartsWith("//")) play = "https:" + play;

            // Серіал віддається як /serial/, фільм — як /vod/: інший тип означає чужий збіг.
            bool isSerialLink = play.Contains("/serial/", StringComparison.OrdinalIgnoreCase);
            if (q.IsTv != isSerialLink) return null;

            return new AshdiDirectResult { PlayerUrl = play };
        }
    }
}
