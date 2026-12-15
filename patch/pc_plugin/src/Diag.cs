using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GGXRuPatch;

/// <summary>
/// Diagnostics: slow-call and call-rate tracing for hooks and runners. Enabled by [Debug] Trace in the plugin config.
/// </summary>
internal static class Diag
{
    internal static bool On;
    static readonly Dictionary<string, int> counts = new();
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static long windowStart;

    internal static long Start() => On ? clock.ElapsedTicks : 0;

    internal static void End(string what, long t0, string detail = null)
    {
        if (!On) return;
        long now = clock.ElapsedTicks;
        double ms = (now - t0) * 1000.0 / Stopwatch.Frequency;
        lock (counts)
        {
            counts[what] = counts.TryGetValue(what, out var c) ? c + 1 : 1;
            if (now - windowStart > Stopwatch.Frequency)
            {
                foreach (var kv in counts)
                    if (kv.Value >= 200) Plugin.Logger.LogInfo($"DIAG rate: {kv.Key} x{kv.Value}/s");
                counts.Clear();
                windowStart = now;
            }
        }
        if (ms >= 25) Plugin.Logger.LogInfo($"DIAG slow: {what} {ms:0}ms {Short(detail)}");
    }

    internal static void Mark(string what)
    {
        if (On) Plugin.Logger.LogInfo("DIAG " + what);
    }

    internal static string Short(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace("\n", "\\n");
        return s.Length > 80 ? "'" + s.Substring(0, 80) + "…' len=" + s.Length : "'" + s + "'";
    }
}
