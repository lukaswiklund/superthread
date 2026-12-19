using System;
using System.Collections.Generic;
using UnityEngine;

namespace Superthread
{
    internal static class Log
    {
        private const string Prefix = "[Superthread] ";
        private static readonly Dictionary<string, int> s_counts = new Dictionary<string, int>();

        public static void Info(string message) => Debug.Log(Prefix + message);

        public static void Warning(string message) => Debug.LogWarning(Prefix + message);

        public static void Error(string message) => Debug.LogError(Prefix + message);

        // Called from worker threads; repeated errors from the same place would otherwise flood output_log.txt.
        public static void ErrorOnce(string key, string message, int limit = 5)
        {
            int count;
            lock (s_counts)
            {
                s_counts.TryGetValue(key, out count);
                s_counts[key] = count + 1;
            }
            if (count < limit) Error(message);
            else if (count == limit) Error(message + " (further errors of this kind are not logged)");
        }

        public static void Exception(string context, Exception e) => Error(context + ": " + e);
    }
}
