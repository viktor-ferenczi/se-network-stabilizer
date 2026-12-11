using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Stabilizer;

namespace StabilizerTests;

// One direction of a simulated link
public class LinkModel
{
    public double BaseMs = 20;

    // Extra delay: exponential with this mean
    public double JitterMs;

    // Probability of a delay spike, and the spike's extra delay
    public double SpikeChance;
    public double SpikeMs;

    // Independent loss, or bursts when BurstLength > 1 (Gilbert-Elliott)
    public double Loss;
    public double BurstLength = 1;

    public double Duplicate;

    // Step changes of the jitter over time: (from time ms, jitter mean ms)
    public List<(double At, double JitterMs)> JitterSteps;

    private bool inBurst;

    public bool Drop(Random r)
    {
        if (Loss <= 0)
            return false;
        if (BurstLength <= 1)
            return r.NextDouble() < Loss;

        // Stay in the bad state for BurstLength packets on average, entered so that
        // the long run loss rate equals Loss
        var leave = 1 / BurstLength;
        var enter = Loss * leave / (1 - Loss);
        inBurst = inBurst ? r.NextDouble() >= leave : r.NextDouble() < enter;
        return inBurst;
    }

    public double Delay(Random r, double now)
    {
        var jitter = JitterMs;
        if (JitterSteps != null)
            foreach (var step in JitterSteps)
                if (now >= step.At)
                    jitter = step.JitterMs;

        var d = BaseMs;
        if (jitter > 0)
            d += -jitter * Math.Log(1 - r.NextDouble());
        if (SpikeChance > 0 && r.NextDouble() < SpikeChance)
            d += SpikeMs * r.NextDouble();
        return d;
    }
}

public class Endpoint : IStabilizerTransport
{
    public readonly ulong Id;
    public readonly Simulation Sim;
    public StabilizerEngine Engine;
    public Endpoint Peer;
    public LinkModel Out = new LinkModel();

    public readonly List<(uint Counter, double SendTime, double ReceiveTime)> Received = new();
    public long BytesOnWire;
    public long PacketsOnWire;
    public long WrappedSent;
    public readonly List<double> SentTimes = new();

    // Reliable game packets: the delays seen, and the ones out of order or repeated
    public readonly List<(double Sent, double Delay)> ReliableDelays = new();
    public long ReliableSentCount;
    public long ReliableOutOfOrder;
    private uint reliableExpected;
    private uint reliableCounter;
    private uint counter;
    private double lastReliable;

    // Size of the n-th reliable game packet; lost transport packets (the
    // transport never loses one, but a reader bypassing the plugin can take it)
    public Func<long, int> ReliableSize;
    public Func<byte[], int, bool> LoseReliable;

    public Endpoint(Simulation sim, ulong id)
    {
        Sim = sim;
        Id = id;
    }

    // The game sends a packet
    public void GameSend(int size, bool reliable)
    {
        var data = new byte[Math.Max(size, 20)];
        data[0] = Wire.GamePacketMagic;
        data[1] = (byte)(reliable ? 1 : 0);
        var c = reliable ? reliableCounter++ : counter++;
        if (!reliable)
            SentTimes.Add(Sim.Now);
        else
            ReliableSentCount++;
        BitConverter.GetBytes(c).CopyTo(data, 8);
        BitConverter.GetBytes(Sim.Now).CopyTo(data, 12);
        if (Engine != null && Engine.TrySend(Peer.Id, data, data.Length, !reliable, 2, Sim.Now))
        {
            WrappedSent++;
            return;
        }

        Transmit(data, data.Length, reliable);
    }

    public void Send(ulong peer, byte[] data, int length, bool reliable, int channel)
    {
        var copy = new byte[length];
        Array.Copy(data, copy, length);
        Transmit(copy, length, reliable);
    }

    private void Transmit(byte[] data, int length, bool reliable)
    {
        BytesOnWire += length;
        PacketsOnWire++;
        var r = Sim.Random;
        if (reliable && LoseReliable != null && LoseReliable(data, length))
            return;
        if (reliable)
        {
            // Reliable: never lost, kept in order, each loss costs a resend after
            // a timeout that doubles, as in real transports
            var t = Sim.Now + Out.Delay(r, Sim.Now);
            var timeout = 2 * Out.BaseMs + 50;
            while (Out.Drop(r))
            {
                t += timeout;
                timeout *= 2;
            }
            lastReliable = Math.Max(lastReliable, t);
            Sim.At(lastReliable, () => Peer.WireReceive(data, length));
            return;
        }

        if (Out.Drop(r))
            return;

        Sim.At(Sim.Now + Out.Delay(r, Sim.Now), () => Peer.WireReceive(data, length));
        if (Out.Duplicate > 0 && r.NextDouble() < Out.Duplicate)
            Sim.At(Sim.Now + Out.Delay(r, Sim.Now), () => Peer.WireReceive(data, length));
    }

    // The game stops reading the network (for example while loading the world)
    // between these times, then reads everything that piled up
    public double StallFrom = double.MaxValue;
    public double StallTo;
    private readonly List<(byte[] Data, int Length)> backlog = new();

    // drop: the packets arriving during the stall are lost, as when the whole
    // process freezes and its transport drops them
    public void StartStall(double from, double to, bool drop = false)
    {
        StallFrom = from;
        StallTo = to;
        Sim.At(
            to,
            () =>
            {
                if (drop)
                    backlog.Clear();
                Engine?.OnReadPause(to - from, to);
                if (Engine != null)
                    Engine.ReceiveTimingValid = false;
                foreach (var (data, length) in backlog)
                    Process(data, length);
                backlog.Clear();
                if (Engine != null)
                    Engine.ReceiveTimingValid = true;
            }
        );
    }

    private void WireReceive(byte[] data, int length)
    {
        if (Sim.Now >= StallFrom && Sim.Now < StallTo)
        {
            backlog.Add((data, length));
            return;
        }

        Process(data, length);
    }

    private void Process(byte[] data, int length)
    {
        if (data[0] == Wire.Magic)
        {
            // A receiver without the plugin drops it as a tampered packet
            Engine?.OnPacket(Peer.Id, data, length, 2, Sim.Now);
            return;
        }

        Engine?.OnGamePacket(Peer.Id, Sim.Now);
        Deliver(Peer.Id, data, length, 2);
    }

    public void Deliver(ulong peer, byte[] data, int length, int channel)
    {
        if (data[1] != 0)
        {
            // The peer's reliable packets: each once, in order
            if (BitConverter.ToUInt32(data, 8) != reliableExpected++)
                ReliableOutOfOrder++;
            var sent = BitConverter.ToDouble(data, 12);
            ReliableDelays.Add((sent, Sim.Now - sent));
            return;
        }
        Received.Add((BitConverter.ToUInt32(data, 8), BitConverter.ToDouble(data, 12), Sim.Now));
    }
}

public class Simulation
{
    private readonly PriorityQueue<Action, (double, long)> events = new();
    private long order;
    public readonly Random Random;
    public double Now;

    public Simulation(int seed) => Random = new Random(seed);

    public void At(double time, Action action) => events.Enqueue(action, (time, order++));

    public void RunUntil(double end, double tickMs, Action onTick)
    {
        var nextTick = Now;
        while (true)
        {
            var hasEvent = events.TryPeek(out _, out var key);
            var t = hasEvent ? Math.Min(key.Item1, nextTick) : nextTick;
            if (t > end)
                break;
            Now = t;
            if (hasEvent && key.Item1 <= nextTick)
            {
                events.Dequeue()();
                continue;
            }

            onTick();
            nextTick += tickMs;
        }

        Now = end;
    }
}

// Delivery quality of one direction
public class Quality
{
    public int Sent;
    public int Unique;
    public int Duplicates;
    public int OutOfOrder;
    public double P50;
    public double P99;
    public double StdDev;

    public double Delivered => Sent == 0 ? 0 : (double)Unique / Sent;

    // Spread of the latency, the stutter the game sees
    public double Jitter => P99 - P50;

    public static Quality Measure(Endpoint receiver, double fromTime, double toTime) =>
        Measure(receiver.Received, receiver.Peer.SentTimes, fromTime, toTime);

    public static Quality Measure(
        List<(uint Counter, double SendTime, double ReceiveTime)> received,
        List<double> sentTimes,
        double fromTime,
        double toTime
    )
    {
        var sent = sentTimes.Count(t => t >= fromTime && t < toTime);
        var q = new Quality { Sent = 0 };
        var seen = new HashSet<uint>();
        uint last = 0;
        var any = false;
        var latencies = new List<double>();
        foreach (var (counter, sendTime, receiveTime) in received)
        {
            if (sendTime < fromTime || sendTime >= toTime)
                continue;
            if (!seen.Add(counter))
            {
                q.Duplicates++;
                continue;
            }

            if (any && counter < last)
                q.OutOfOrder++;
            last = Math.Max(last, counter);
            any = true;
            latencies.Add(receiveTime - sendTime);
        }

        q.Sent = sent;
        q.Unique = seen.Count;
        latencies.Sort();
        if (latencies.Count > 0)
        {
            q.P50 = latencies[latencies.Count / 2];
            q.P99 = latencies[Math.Min(latencies.Count - 1, (int)(latencies.Count * 0.99))];
            var mean = latencies.Average();
            q.StdDev = Math.Sqrt(latencies.Sum(x => (x - mean) * (x - mean)) / latencies.Count);
        }

        return q;
    }

    public override string ToString() =>
        $"delivered {Delivered * 100, 6:F2}%  dup {Duplicates, 4}  ooo {OutOfOrder, 5}  p50 {P50, 6:F1}  p99 {P99, 6:F1}  jitter {Jitter, 6:F1}  sd {StdDev, 5:F1} ms";
}
