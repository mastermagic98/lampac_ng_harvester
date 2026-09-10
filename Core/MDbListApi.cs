using System;
using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    public static class MDbListApi {
        private static readonly string ApiKey = "rhgcj07hp1myp52bekgrn3kja";

        public static async Task<string> GetTvStatusAsync(string imdbId, long tmdbId) {
            try {
                using var client = new HttpClient(); client.Timeout = TimeSpan.FromSeconds(5);
                string queryId = !string.IsNullOrEmpty(imdbId) ? imdbId : $"tmdb{tmdbId}";
                var json = JObject.Parse(await client.GetStringAsync($"https://mdblist.com/api/?apikey={ApiKey}&i={queryId}"));
                string status = json["status"]?.ToString();
                if (string.IsNullOrEmpty(status)) return "";
                if (status.Equals("returning series", StringComparison.OrdinalIgnoreCase)) return "Знімається";
                if (status.Equals("ended", StringComparison.OrdinalIgnoreCase) || status.Equals("canceled", StringComparison.OrdinalIgnoreCase)) return "Закінчено";
                return status;
            } catch { return ""; }
        }
    }
}
