using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using Newtonsoft.Json.Linq;

namespace KMM.Harvester.Core
{
    public static class UaUtils {
        public static string SafeDecodeUaserials(string jsonInput) {
            try {
                if (string.IsNullOrWhiteSpace(jsonInput)) return null;
                jsonInput = HttpUtility.HtmlDecode(jsonInput).Trim();
                if (!jsonInput.StartsWith("{")) return null;

                var data = JObject.Parse(jsonInput);
                string ciphertext = data["ciphertext"]?.ToString(), saltHex = data["salt"]?.ToString(), ivHex = data["iv"]?.ToString(), passphrase = "297796CCB81D25512";

                using (var deriveBytes = new Rfc2898DeriveBytes(passphrase, Enumerable.Range(0, saltHex.Length / 2).Select(x => Convert.ToByte(saltHex.Substring(x * 2, 2), 16)).ToArray(), 999, HashAlgorithmName.SHA512)) {
                    using (var aes = Aes.Create()) {
                        aes.Key = deriveBytes.GetBytes(32); aes.IV = Enumerable.Range(0, ivHex.Length / 2).Select(x => Convert.ToByte(ivHex.Substring(x * 2, 2), 16)).ToArray();
                        aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;

                        using (var decryptor = aes.CreateDecryptor()) {
                            byte[] encryptedBytes = Convert.FromBase64String(ciphertext);
                            string decrypted = Encoding.UTF8.GetString(decryptor.TransformFinalBlock(encryptedBytes, 0, encryptedBytes.Length)).Trim();
                            int startIdx = decrypted.IndexOf('['), endIdx = decrypted.LastIndexOf(']');
                            if (startIdx >= 0 && endIdx > startIdx) decrypted = decrypted.Substring(startIdx, endIdx - startIdx + 1);
                            return decrypted.Replace("\\/", "/");
                        }
                    }
                }
            } catch { return null; }
        }

        public static string SafeDecodeTortuga(string base64) { try { string clean = base64.Replace("=", "").Replace(" ", "").Replace("\n", "").Replace("\r", ""); int mod = clean.Length % 4; if (mod > 0) clean += new string('=', 4 - mod); char[] arr = Encoding.UTF8.GetString(Convert.FromBase64String(clean)).ToCharArray(); Array.Reverse(arr); return new string(arr); } catch { return ""; } }

        public static string TryGenerateSubtitle(string videoUrl) { var match = Regex.Match(videoUrl ?? "", @"_([0-9]{5,7})/"); return match.Success ? $"[Українські]https://tortuga.tw/player/subtitle/{match.Groups[1].Value}_ua.vtt" : null; }

        public static string GetFavicon(string provider) {
            var custom = CustomBalancers.Find(provider);
            if (custom != null) return custom.GetIcon();
            if (provider.Contains("Tortuga", StringComparison.OrdinalIgnoreCase)) return "https://tortuga.tw/favicon.ico";
            if (provider.Contains("ASHDI", StringComparison.OrdinalIgnoreCase)) return "https://ilovekino.online/favicon.ico";
            if (provider.Contains("UAflix", StringComparison.OrdinalIgnoreCase)) return "https://uafix.net/favicon-32x32.png";
            if (provider.Contains("Hdvbua", StringComparison.OrdinalIgnoreCase)) return "https://hdvbua.pro/favicon.png";
            if (provider.Contains("Uafilm", StringComparison.OrdinalIgnoreCase)) return "https://uafilm.me/favicon/icon-144x144.png";
            if (provider.Contains("Franko", StringComparison.OrdinalIgnoreCase)) return "https://franko.uacdn.online/favicon.ico";
            if (provider.Contains("MoviesTape", StringComparison.OrdinalIgnoreCase)) return "https://moviestape.lat/favicon.ico";
            if (provider.Contains("DTube", StringComparison.OrdinalIgnoreCase)) return "https://d.tube/favicon.svg";
            if (provider.Contains("VidLink", StringComparison.OrdinalIgnoreCase)) return "https://icons.duckduckgo.com/ip3/vidlink.pro.ico";
            if (provider.Contains("Liveam", StringComparison.OrdinalIgnoreCase)) return "https://liveam.tv/redicon.ico";
            if (provider.Contains("Teleportal", StringComparison.OrdinalIgnoreCase)) return "https://teleportal.ua/favicon.ico";
            if (provider.Contains("1plus1", StringComparison.OrdinalIgnoreCase)) return "https://1plus1.video/static/img/favicon_48x48.ico";
            if (provider.Contains("AnimeON", StringComparison.OrdinalIgnoreCase)) return "https://animeon.club/favicon.ico";
            if (provider.Contains("Mikai", StringComparison.OrdinalIgnoreCase)) return "https://mikai.me/favicon.ico";
            if (provider.Contains("BamBoo", StringComparison.OrdinalIgnoreCase)) return "https://bambooua.com/templates/Bamboo/images/favicon.ico";
            if (provider.Contains("UFDub", StringComparison.OrdinalIgnoreCase)) return "https://ufdub.com/templates/anime-light/images/favicon.png";
            return "";
        }
    }
}
