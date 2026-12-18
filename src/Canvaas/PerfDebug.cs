using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Canvaas;

// Tiny Stopwatch-based logger, active ONLY in Debug builds (calls vanish in
// Release). Used to measure lasso-drag frames, pan frames and PDF render time.
internal static class PerfDebug
{
#if DEBUG
    private static readonly object s_lock = new();
    private static readonly Dictionary<string, List<double>> s_samples = new(StringComparer.Ordinal);
    private static string? s_dumpPath;

    public static void SetDumpPath(string? path)
    {
        lock (s_lock) s_dumpPath = path;
    }

    public static void Add(string category, double milliseconds)
    {
        if (double.IsNaN(milliseconds) || double.IsInfinity(milliseconds)) return;
        lock (s_lock)
        {
            if (!s_samples.TryGetValue(category, out var list))
                s_samples[category] = list = new List<double>();
            list.Add(milliseconds);
        }
        Debug.WriteLine($"[perf] {category}: {milliseconds.ToString("0.##", CultureInfo.InvariantCulture)} ms");
    }

    public static double Time(string category, Action action)
    {
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        Add(category, sw.Elapsed.TotalMilliseconds);
        return sw.Elapsed.TotalMilliseconds;
    }

    public static void Reset()
    {
        lock (s_lock) s_samples.Clear();
    }

    public static string Summarize()
    {
        lock (s_lock)
        {
            var sb = new StringBuilder();
            foreach (var kv in s_samples.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var values = kv.Value;
                if (values.Count == 0) continue;
                var sorted = values.OrderBy(v => v).ToList();
                double avg = values.Average();
                double median = sorted[sorted.Count / 2];
                double p95 = sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(sorted.Count * 0.95) - 1)];
                double max = sorted[sorted.Count - 1];
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0,-28} n={1,-4} avg={2,8:0.##}  med={3,8:0.##}  p95={4,8:0.##}  max={5,8:0.##} ms",
                    kv.Key, values.Count, avg, median, p95, max));
            }
            return sb.ToString();
        }
    }

    // Writes the summary block to the dump file (appends) and clears samples.
    public static void Dump(string header)
    {
        string summary;
        lock (s_lock)
        {
            summary = Summarize();
            s_samples.Clear();
            if (string.IsNullOrEmpty(s_dumpPath)) { Debug.Write(summary); return; }
            try
            {
                string? dir = Path.GetDirectoryName(s_dumpPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.AppendAllText(s_dumpPath,
                    "=== " + header + " @ " + DateTime.Now.ToString("o") + " ===" + Environment.NewLine +
                    summary + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
        Debug.Write(summary);
    }
#else
    public static void SetDumpPath(string? path) { }
    public static void Add(string category, double milliseconds) { }
    public static double Time(string category, Action action) { action(); return 0; }
    public static void Reset() { }
    public static string Summarize() => "";
    public static void Dump(string header) { }
#endif
}
