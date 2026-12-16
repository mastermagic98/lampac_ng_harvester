using System;
using System.Text;

namespace KMM.Harvester.Extractors.Common
{
    public static class TextUtil
    {
        /// <summary>Base64 (і base64url) у рядок; при помилці — "".</summary>
        public static string DecodeBase64Safe(string base64)
        {
            try {
                string b64 = base64.Trim().Replace("-", "+").Replace("_", "/");
                string padded = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
                return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            } catch { return ""; }
        }

        /// <summary>Прибирає лапки, пробіли, екранування "\/" і додає https: до "//...".</summary>
        public static string CleanUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            string clean = url.Trim('\0', '\n', '\r', ' ', '\t', '"', '\'');
            clean = clean.Replace("\\/", "/");
            if (clean.StartsWith("//")) clean = "https:" + clean;
            return clean;
        }
    }
}
