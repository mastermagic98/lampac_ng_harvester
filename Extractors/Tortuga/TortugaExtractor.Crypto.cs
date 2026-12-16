using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using KMM.Harvester.Extractors.Common;

namespace KMM.Harvester.Extractors
{
    // Розшифрування даних плеєра Tortuga (data-tag1, file:). Однакове для всіх сайтів.
    public partial class TortugaExtractor
    {
        internal static string HtmlDecode(string text) {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
        }

        private static string RestoreStandardBase64(string customB64) {
            if (string.IsNullOrEmpty(customB64)) return customB64;
            const string customAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789+/";
            const string stdAlphabet    = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
            var sb = new StringBuilder(customB64.Length);
            foreach (char ch in customB64) {
                int idx = customAlphabet.IndexOf(ch);
                sb.Append(idx >= 0 ? stdAlphabet[idx] : ch);
            }
            return sb.ToString();
        }

        private static string TorDecrypt(string encoded) {
            try {
                string cleaned = Regex.Replace(encoded, @"[^A-Za-z0-9\+/]", "");
                int pad = cleaned.Length % 4;
                if (pad > 0) cleaned += new string('=', 4 - pad);

                byte[] decoded = Convert.FromBase64String(cleaned);
                if (decoded.Length < 2) return "";

                int saltChar = decoded[0] & 0xFF;
                byte[] decryptedBytes = new byte[decoded.Length - 1];

                for (int i = 1; i < decoded.Length; i++) {
                    int key = (saltChar + 7 * (i - 1) + 13) % 256;
                    decryptedBytes[i - 1] = (byte)((decoded[i] & 0xFF) ^ key);
                }

                return Encoding.UTF8.GetString(decryptedBytes);
            } catch { return ""; }
        }

        private static string ResolveGet2Fun(string encryptedFile) {
            try {
                if (string.IsNullOrEmpty(encryptedFile) || encryptedFile.StartsWith("http") || encryptedFile.StartsWith("[")) return "";
                string b1 = Convert.ToBase64String(Encoding.UTF8.GetBytes(encryptedFile));
                string xl = Convert.ToBase64String(Encoding.UTF8.GetBytes(b1));
                string apiUrl = "https://get2.fun/point/?method=video_link2&xl=" + xl;

                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                var res = client.Send(req);
                if (res.IsSuccessStatusCode) {
                    using var reader = new StreamReader(res.Content.ReadAsStream());
                    string responseText = reader.ReadToEnd().Trim();
                    string d1 = Encoding.UTF8.GetString(Convert.FromBase64String(responseText));
                    return Encoding.UTF8.GetString(Convert.FromBase64String(d1));
                }
            } catch {}
            return "";
        }

        internal static string DecryptUaserials(string encryptedText, string password = "297796CCB81D255125")
        {
            try {
                if (string.IsNullOrEmpty(encryptedText)) return encryptedText;

                if (encryptedText.TrimStart().StartsWith("{") && encryptedText.Contains("ciphertext") && encryptedText.Contains("salt")) {
                    var d = JObject.Parse(encryptedText);
                    string saltHex = d["salt"]?.ToString() ?? d["s"]?.ToString();
                    string ivHex = d["iv"]?.ToString();
                    string ctBase64 = d["ciphertext"]?.ToString();

                    if (!string.IsNullOrEmpty(saltHex) && !string.IsNullOrEmpty(ivHex) && !string.IsNullOrEmpty(ctBase64)) {
                        byte[] salt = Enumerable.Range(0, saltHex.Length / 2).Select(x => Convert.ToByte(saltHex.Substring(x * 2, 2), 16)).ToArray();
                        byte[] iv = Enumerable.Range(0, ivHex.Length / 2).Select(x => Convert.ToByte(ivHex.Substring(x * 2, 2), 16)).ToArray();
                        byte[] ct = Convert.FromBase64String(ctBase64);
                        byte[] passBytes = Encoding.UTF8.GetBytes(password);

                        byte[] key;
                        using (var rfc2898 = new Rfc2898DeriveBytes(passBytes, salt, 999, HashAlgorithmName.SHA512)) { key = rfc2898.GetBytes(32); }
                        using (var aes = Aes.Create()) {
                            aes.KeySize = 256; aes.BlockSize = 128; aes.Key = key; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                            using (var ms = new MemoryStream(ct))
                            using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                            using (var sr = new StreamReader(cs)) { return sr.ReadToEnd().Trim(); }
                        }
                    }
                }

                string stdBase64 = RestoreStandardBase64(encryptedText);
                byte[] cipherData = Convert.FromBase64String(stdBase64);
                if (cipherData.Length >= 16 && Encoding.UTF8.GetString(cipherData, 0, 8) == "Salted__") {
                    byte[] salt = new byte[8];
                    Array.Copy(cipherData, 8, salt, 0, 8);
                    byte[] passBytes = Encoding.UTF8.GetBytes(password);
                    byte[] key = new byte[32]; byte[] iv = new byte[16];

                    byte[] currentHash = new byte[0]; List<byte> keyIvBytes = new List<byte>();
                    using (var md5 = MD5.Create()) {
                        while (keyIvBytes.Count < 48) {
                            byte[] input = new byte[currentHash.Length + passBytes.Length + salt.Length];
                            Buffer.BlockCopy(currentHash, 0, input, 0, currentHash.Length);
                            Buffer.BlockCopy(passBytes, 0, input, currentHash.Length, passBytes.Length);
                            Buffer.BlockCopy(salt, 0, input, currentHash.Length + passBytes.Length, salt.Length);
                            currentHash = md5.ComputeHash(input); keyIvBytes.AddRange(currentHash);
                        }
                    }
                    keyIvBytes.CopyTo(0, key, 0, 32); keyIvBytes.CopyTo(32, iv, 0, 16);

                    using (var aes = Aes.Create()) {
                        aes.KeySize = 256; aes.BlockSize = 128; aes.Key = key; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                        using (var ms = new MemoryStream(cipherData, 16, cipherData.Length - 16))
                        using (var cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                        using (var sr = new StreamReader(cs)) { return sr.ReadToEnd().Trim(); }
                    }
                }
            } catch { }

            string torResult = TorDecrypt(encryptedText);
            if (!string.IsNullOrEmpty(torResult) && (torResult.StartsWith("http") || torResult.StartsWith("["))) {
                return TextUtil.CleanUrl(torResult);
            }

            string g2 = ResolveGet2Fun(encryptedText);
            if (!string.IsNullOrEmpty(g2)) return TextUtil.CleanUrl(g2);

            return encryptedText;
        }
    }
}
