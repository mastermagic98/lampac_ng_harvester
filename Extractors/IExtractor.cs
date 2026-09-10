using System.Threading.Tasks;
namespace KMM.Harvester.Extractors {
    public interface IExtractor {
        Task<bool> ExtractAsync(string domain, string query, int year, long tmdbId, string title, string origTitle, bool isTv, string imdbId, string cleanTitle);
    }
}
