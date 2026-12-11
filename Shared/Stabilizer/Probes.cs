using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.Stabilizer;

// Diagnostics: measures how much later the transport delivers a reliable packet
// than an unreliable one. Each end sends a pair of small probes, one reliable and
// one unreliable, on the game's channel, so the reliable probe waits behind the
// same lost packets as the game's own reliable traffic. Off unless
// StabilizerEngine.ProbeIntervalMs is set.
//
// Probe [Magic][6][reliable][seq:4][sendMs:4]
public class ProbeStats
{
    private const int MaxSamples = 100_000;

    // Arrival minus send time, in milliseconds; the clock offset of the two ends
    // is in it, so only the differences mean anything
    private readonly List<double> reliable = new List<double>();
    private readonly List<double> unreliable = new List<double>();
    private uint unreliableFirst = uint.MaxValue;
    private uint unreliableLast;

    public void Add(bool isReliable, uint seq, double delay)
    {
        var list = isReliable ? reliable : unreliable;
        if (list.Count < MaxSamples)
            list.Add(delay);
        if (!isReliable)
        {
            unreliableFirst = Math.Min(unreliableFirst, seq);
            unreliableLast = Math.Max(unreliableLast, seq);
        }
    }

    public void Reset()
    {
        reliable.Clear();
        unreliable.Clear();
        unreliableFirst = uint.MaxValue;
        unreliableLast = 0;
    }

    public int ReliableCount => reliable.Count;

    // Delays over the fastest unreliable probe, which stands for the bare path delay
    public string Describe()
    {
        if (unreliable.Count == 0 || reliable.Count == 0)
            return "no probes yet";
        var floor = unreliable.Min();
        var span = unreliableLast - unreliableFirst + 1;
        var loss = 1 - unreliable.Count / (double)span;
        return $"reliable {Summary(reliable, floor)}; unreliable {Summary(unreliable, floor)}, loss {loss * 100:F1}%";
    }

    // Quantile q of the delay over the fastest unreliable probe, NaN without probes
    public double Extra(bool isReliable, double q)
    {
        var list = isReliable ? reliable : unreliable;
        if (unreliable.Count == 0 || list.Count == 0)
            return double.NaN;
        var sorted = list.OrderBy(d => d).ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))] - unreliable.Min();
    }

    private static string Summary(List<double> list, double floor)
    {
        var sorted = list.Select(d => d - floor).OrderBy(d => d).ToArray();
        double At(double q) => sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
        return $"n {sorted.Length} p50 {At(0.5):F0} p90 {At(0.9):F0} p99 {At(0.99):F0} p99.9 {At(0.999):F0} max {sorted[sorted.Length - 1]:F0} ms";
    }
}

// Diagnostics: the game's own sends, by reliability and channel
public class SendCounter
{
    public long Packets;
    public long Bytes;
    public long Largest;
    public long OverMtu;

    public static string Describe(
        Dictionary<(bool Reliable, int Channel), SendCounter> counters,
        double seconds
    )
    {
        if (counters.Count == 0)
            return "none";
        return string.Join(
            "; ",
            counters
                .OrderBy(c => c.Key.Reliable)
                .ThenBy(c => c.Key.Channel)
                .Select(c =>
                    $"{(c.Key.Reliable ? "reliable" : "unreliable")} ch{c.Key.Channel}: {c.Value.Packets / seconds:F1}/s, "
                    + $"{c.Value.Bytes / seconds / 1024:F1} KiB/s, largest {c.Value.Largest} B, over MTU {c.Value.OverMtu}"
                )
        );
    }
}
