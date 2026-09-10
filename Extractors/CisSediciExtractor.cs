using System;
using System.Net.Http;
using System.Threading.Tasks;
using KMM.Harvester.Core;

namespace KMM.Harvester.Extractors
{
    // Заглушка для майбутньої реалізації
    public class CisSediciExtractor : IExtractor
    {
        private readonly HttpClient _client;
        public CisSediciExtractor(HttpClient client) { _client = client; }

        public Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle)
        {
            return Task.FromResult(false);
        }
    }
}
