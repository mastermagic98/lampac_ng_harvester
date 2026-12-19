using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace KMM.Harvester.Extractors.Ashdi
{
    /// <summary>Що шукаємо: усе, що знає BruteForcer про тайтл.</summary>
    public class AshdiQuery
    {
        public string Query;
        public bool IsImdbSearch;
        public string ImdbId;
        public long TmdbId;
        public string Title;
        public string OrigTitle;
        public string CleanTitle;
        public int Year;
        public bool IsTv;
    }

    /// <summary>
    /// Відповідь сайту, який віддає плеєр Ashdi через свій API, а не через сторінки DLE.
    /// Заповнюється одне з двох: адреса плеєра ashdi.vip або готовий плейлист (озвучки з мітками [ASHDI_VOD]).
    /// </summary>
    public class AshdiDirectResult
    {
        /// <summary>Сторінка плеєра ashdi.vip (/vod/ або /serial/).</summary>
        public string PlayerUrl;
        /// <summary>Готовий плейлист у форматі VoiceTree.</summary>
        public string StreamJson;
        /// <summary>Для журналу: скільки серій або озвучок знайдено.</summary>
        public string Summary;
    }
}
