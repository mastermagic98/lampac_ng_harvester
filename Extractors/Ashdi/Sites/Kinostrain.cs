using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Extractors.Anime;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors.Ashdi.Sites
{
    /// <summary>
    /// kinostrain.com: SPA з JSON API на api.kinostrain.com.
    /// /api/search?q= → [{name, originalName, slug, type, yearStart}];
    /// /api/content/{slug}?season=N → seasons[].playerData лише для запитаного сезону:
    /// фільм — {"ashdi":[{name: озвучка, link: ashdi.vip/vod/...}], "vidsrc":[...imdb=tt...]},
    /// серіал — {"1": {"ashdi":[...]}, "2": ...} (ключ — номер серії).
    /// Беремо лише Ashdi; серії зберігаються мітками [ASHDI_VOD] і розбираються під час відтворення.
    /// IMDb є в посиланні vidsrc: за ним відкидаємо чужий тайтл з тією ж назвою.
    /// </summary>
    public class Kinostrain : AshdiSite
    {
        public override string[] Hosts => new[] { "kinostrain" };
        public override (string Domain, bool Enabled)[] DefaultDomains => new[] { ("kinostrain.com", true) };
        public override int Order => 15;

        public override bool IsDirect => true;
        // API шукає лише за назвою.
        public override bool SupportsImdbSearch => false;

        private const int MaxCandidates = 3;
        private const int MaxSeasons = 40;
        private static readonly Regex ImdbInLink = new Regex(@"imdb=(tt\d+)", RegexOptions.Compiled);

        private static string ApiBase(string baseDomain)
        {
            var uri = new Uri(baseDomain);
            string host = uri.Host.StartsWith("www.") ? uri.Host.Substring(4) : uri.Host;
            return $"{uri.Scheme}://api.{host}/api";
        }

        private static async Task<JToken> GetJsonAsync(HttpClient client, string url, string baseDomain, CancellationToken ct)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64; rv:158.0) Gecko/20100101 Firefox/158.0");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Referer", baseDomain + "/");
            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            string body = await res.Content.ReadAsStringAsync();
            return body.TrimStart().StartsWith("{") ? JToken.Parse(body) : null;
        }

        private static bool IsSerialType(string type) =>
            !string.IsNullOrEmpty(type) && (type.Contains("serial", StringComparison.OrdinalIgnoreCase) || type.Contains("series", StringComparison.OrdinalIgnoreCase));

        public override async Task<AshdiDirectResult> ResolveDirectAsync(HttpClient client, string baseDomain, AshdiQuery q, CancellationToken ct)
        {
            if (q.IsImdbSearch) return null;
            string api = ApiBase(baseDomain);

            var search = await GetJsonAsync(client, $"{api}/search?q={Uri.EscapeDataString(q.Query)}&limit=20", baseDomain, ct);
            if (!(search?["data"] is JArray items)) return null;

            var candidates = items.OfType<JObject>()
                .Where(x => IsSerialType(x["type"]?.ToString()) == q.IsTv)
                .Where(x => TitleMatch.CardMatches(new SearchCard(x["slug"]?.ToString(), x["name"]?.ToString(), x["originalName"]?.ToString()), q.CleanTitle, q.OrigTitle, q.Title))
                .Where(x => {
                    int y = x["yearStart"]?.Type == JTokenType.Integer ? x["yearStart"].Value<int>() : 0;
                    return q.Year <= 0 || y <= 0 || Math.Abs(y - q.Year) <= 1;
                })
                .Take(MaxCandidates)
                .ToList();

            foreach (var c in candidates) {
                string slug = c["slug"]?.ToString();
                if (string.IsNullOrEmpty(slug)) continue;
                var res = await FromContentAsync(client, api, baseDomain, slug, q, ct);
                if (res != null) return res;
            }
            return null;
        }

        private async Task<AshdiDirectResult> FromContentAsync(HttpClient client, string api, string baseDomain, string slug, AshdiQuery q, CancellationToken ct)
        {
            string url = $"{api}/content/{Uri.EscapeDataString(slug)}";
            var first = (await GetJsonAsync(client, url, baseDomain, ct))?["data"] as JObject;
            if (!(first?["seasons"] is JArray seasons) || seasons.Count == 0) return null;

            var tree = new VoiceTree();
            bool imdbChecked = false;

            // Повертає false, якщо IMDb у посиланнях належить іншому тайтлу.
            bool ImdbOk(JToken playerData) {
                if (imdbChecked || string.IsNullOrEmpty(q.ImdbId)) return true;
                var m = ImdbInLink.Match(playerData.ToString(Newtonsoft.Json.Formatting.None));
                if (!m.Success) return true;
                imdbChecked = true;
                return m.Groups[1].Value == q.ImdbId;
            }

            if (!q.IsTv) {
                var pd = seasons.OfType<JObject>().Select(s => s["playerData"] as JObject).FirstOrDefault(x => x != null);
                if (pd == null || !ImdbOk(pd)) return null;
                AddVoices(tree, pd, 1, 1);
                return tree.EpisodeCount == 0 ? null : new AshdiDirectResult { StreamJson = tree.ToMovieJson(), Summary = $"{slug}, озвучок: {tree.EpisodeCount}" };
            }

            var numbers = seasons.OfType<JObject>().Select(s => s["number"]?.Type == JTokenType.Integer ? s["number"].Value<int>() : 0)
                .Where(n => n > 0).Distinct().OrderBy(n => n).Take(MaxSeasons).ToList();

            foreach (int n in numbers) {
                JObject data = first;
                var have = seasons.OfType<JObject>().FirstOrDefault(s => s["number"]?.ToString() == n.ToString());
                if (!(have?["playerData"] is JObject)) {
                    data = (await GetJsonAsync(client, $"{url}?season={n}", baseDomain, ct))?["data"] as JObject;
                    have = (data?["seasons"] as JArray)?.OfType<JObject>().FirstOrDefault(s => s["number"]?.ToString() == n.ToString());
                }
                if (!(have?["playerData"] is JObject pd)) continue;
                if (!ImdbOk(pd)) return null;

                foreach (var ep in pd.Properties()) {
                    if (!int.TryParse(ep.Name, out int epNum) || !(ep.Value is JObject cdns)) continue;
                    AddVoices(tree, cdns, n, epNum);
                }
            }

            return tree.EpisodeCount == 0 ? null : new AshdiDirectResult { StreamJson = tree.ToSerialJson(), Summary = $"{slug}, серій: {tree.EpisodeCount}" };
        }

        private static void AddVoices(VoiceTree tree, JObject cdns, int season, int episode)
        {
            var ashdi = cdns.Properties().FirstOrDefault(p => p.Name.Equals("ashdi", StringComparison.OrdinalIgnoreCase))?.Value as JArray;
            if (ashdi == null) return;
            foreach (JObject item in ashdi.OfType<JObject>()) {
                string link = item["link"]?.ToString();
                if (string.IsNullOrEmpty(link) || link.IndexOf("ashdi", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (link.StartsWith("//")) link = "https:" + link;
                tree.Add(item["name"]?.ToString(), season, episode, MikaiExtractor.Marker + link);
            }
        }
    }
}
