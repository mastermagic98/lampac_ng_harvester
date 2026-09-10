using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace KMM.Harvester.Core
{
    public static class AppLogger {
        public static ConcurrentQueue<string> Logs = new ConcurrentQueue<string>();
        private const int MaxLogs = 150; // Зберігаємо тільки останні 150 подій

        public static void Log(string message) {
            string time = DateTime.Now.ToString("HH:mm:ss");
            Logs.Enqueue($"[{time}] {message}");
            while (Logs.Count > MaxLogs) Logs.TryDequeue(out _);
        }

        public static List<string> GetLogs() => Logs.Reverse().ToList();
        public static void Clear() => Logs.Clear();
    }
}
