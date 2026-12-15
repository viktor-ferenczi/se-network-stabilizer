using System;
using System.Collections.Generic;

namespace Shared.Stabilizer;

// Receives the stabilized packets of one channel from one peer. Drops duplicates,
// rebuilds lost packets from parity, and hands the packets to the game in
// sequence order, each at its playout time when the jitter buffer is on.
internal class StreamReceiver
{
    private const int Ring = 2048;

    private class Slot
    {
        public uint Seq;
        public bool Used;
        public bool Present;
        public bool Recovered;
        public int Copies;
        public int Arrivals;
        public int MissingCounted;
        public int CountedInterval;
        public uint SendMs;
        public double SendLocal;
        public double Arrival;
        public byte[] Data;
        public int Length;
    }

    private class Group
    {
        public int N;
        public int M;
        public int ShardLength;
        public byte[][] Parity;
    }

    private readonly Session session;
    private readonly int channel;
    private readonly Slot[] slots = new Slot[Ring];
    private readonly Dictionary<uint, Group> groups = new Dictionary<uint, Group>();
    private readonly List<uint> expiredGroups = new List<uint>();
    private bool started;
    private uint next;
    private uint highest;
    private int lastCopies = 1;
    private int lossRun;

    public double LastParity = double.NegativeInfinity;

    public StreamReceiver(Session session, int channel)
    {
        this.session = session;
        this.channel = channel;
        for (var i = 0; i < Ring; i++)
            slots[i] = new Slot();
    }

    public void OnData(
        uint seq,
        uint sendMs,
        int copies,
        byte[] buffer,
        int offset,
        int length,
        double now
    )
    {
        var stats = session.Stats;
        stats.DataReceived++;
        if (copies > 0)
            lastCopies = copies;

        if (!started)
        {
            started = true;
            next = seq;
            highest = seq;
        }

        var sendLocal = session.MapSendTime(sendMs, now);
        var ahead = (int)(seq - next);
        if (ahead < 0)
        {
            var old = slots[seq % Ring];
            if (old.Used && old.Seq == seq)
            {
                // The playout passed it as lost or rebuilt, but it did arrive:
                // not lost on the wire
                if (old.MissingCounted > 0)
                {
                    old.MissingCounted--;
                    session.CorrectMissing(old.CountedInterval);
                    stats.Corrections++;
                }

                if (old.Present)
                {
                    stats.Duplicates++;
                    return;
                }
            }

            // Late packets belong to the delay distribution too, leaving them out
            // would hide the tail the jitter buffer has to cover
            if (session.ReceiveTimingValid)
                session.Delay.Add(now - sendLocal, now);

            if (!session.ReorderOn)
            {
                // Without reordering a late packet is still worth delivering
                Store(old, seq, sendMs, sendLocal, now, buffer, offset, length, false);
                session.Deliver(old.Data, old.Length, channel, old.Arrival);
                return;
            }

            stats.Late++;
            return;
        }

        if (ahead >= Ring)
            Resync(seq);

        var slot = slots[seq % Ring];
        if (slot.Used && slot.Seq == seq && slot.Present)
        {
            // A copy, or the original of a packet rebuilt already
            slot.Arrivals++;
            stats.Duplicates++;
            return;
        }

        if (session.ReceiveTimingValid)
            session.Delay.Add(now - sendLocal, now);
        Store(slot, seq, sendMs, sendLocal, now, buffer, offset, length, false);
        slot.Copies = copies;
        slot.Arrivals = 1;

        if ((int)(seq - highest) > 0)
            highest = seq;
        else if (seq != highest)
            stats.OutOfOrder++;

        TryRecoverAll(now);
        Pump(now);
    }

    public void OnParity(
        uint first,
        int n,
        int m,
        int j,
        byte[] buffer,
        int offset,
        int length,
        double now
    )
    {
        LastParity = now;

        if (
            !started
            || n < 1
            || n > ReedSolomon.MaxData
            || m < 1
            || m > ReedSolomon.MaxParity
            || j >= m
        )
            return;

        // Every packet of the group was handed over or given up on already
        if ((int)(first + (uint)n - next) <= 0)
            return;

        if (!groups.TryGetValue(first, out var group))
        {
            group = new Group
            {
                N = n,
                M = m,
                ShardLength = length,
                Parity = new byte[m][],
            };
            groups[first] = group;
        }

        if (group.N != n || group.M != m || group.ShardLength != length || group.Parity[j] != null)
            return;

        var shard = new byte[length];
        Array.Copy(buffer, offset, shard, 0, length);
        group.Parity[j] = shard;

        TryRecover(first, group, now);
        Pump(now);
    }

    public void Tick(double now) => Pump(now);

    private void Store(
        Slot slot,
        uint seq,
        uint sendMs,
        double sendLocal,
        double now,
        byte[] buffer,
        int offset,
        int length,
        bool recovered
    )
    {
        slot.Seq = seq;
        slot.Used = true;
        slot.Present = true;
        slot.Recovered = recovered;
        slot.SendMs = sendMs;
        slot.SendLocal = sendLocal;
        slot.Arrival = now;
        slot.Copies = 0;
        slot.Arrivals = 0;
        slot.MissingCounted = 0;
        if (slot.Data == null || slot.Data.Length < length)
            slot.Data = new byte[Math.Max(length, 256)];
        Array.Copy(buffer, offset, slot.Data, 0, length);
        slot.Length = length;
    }

    private void Resync(uint seq)
    {
        // Too far ahead: everything still missing in between is lost
        var target = seq - Ring / 2;
        session.Stats.Lost += (long)(int)(target - next);
        next = target;
        groups.Clear();
    }

    private void TryRecoverAll(double now)
    {
        if (groups.Count == 0)
            return;

        foreach (var pair in groups)
        {
            if ((int)(pair.Key + (uint)pair.Value.N - next) <= 0)
                expiredGroups.Add(pair.Key);
        }

        foreach (var key in expiredGroups)
            groups.Remove(key);
        expiredGroups.Clear();

        // Recovery removes groups, so iterate over a copy of the keys
        if (groups.Count == 0)
            return;
        var keys = new uint[groups.Count];
        groups.Keys.CopyTo(keys, 0);
        foreach (var key in keys)
            if (groups.TryGetValue(key, out var group))
                TryRecover(key, group, now);
    }

    private void TryRecover(uint first, Group group, double now)
    {
        var n = group.N;
        var missing = 0;
        for (var i = 0; i < n; i++)
            if (!Has(first + (uint)i))
                missing++;

        if (missing == 0)
        {
            groups.Remove(first);
            return;
        }

        var available = 0;
        for (var j = 0; j < group.M; j++)
            if (group.Parity[j] != null)
                available++;

        if (available < missing)
            return;

        var length = group.ShardLength;
        var data = new byte[n][];
        for (var i = 0; i < n; i++)
        {
            var seq = first + (uint)i;
            if (!Has(seq))
                continue;

            var slot = slots[seq % Ring];
            if (slot.Length + Wire.ShardHeader > length)
            {
                // Inconsistent with the parity, give up on this group
                groups.Remove(first);
                return;
            }

            var shard = new byte[length];
            var w = new Writer(shard, 0);
            w.UInt(slot.SendMs);
            w.UShort(slot.Length);
            Array.Copy(slot.Data, 0, shard, Wire.ShardHeader, slot.Length);
            data[i] = shard;
        }

        var wasMissing = new bool[n];
        for (var i = 0; i < n; i++)
            wasMissing[i] = data[i] == null;

        groups.Remove(first);
        if (!ReedSolomon.Reconstruct(data, n, group.Parity, group.M, length))
            return;

        for (var i = 0; i < n; i++)
        {
            if (!wasMissing[i])
                continue;

            var seq = first + (uint)i;
            var passed = (int)(seq - next) < 0;
            if (passed && session.ReorderOn)
                continue; // given up on already

            var r = new Reader(data[i], 0);
            var sendMs = r.UInt();
            var len = r.UShort();
            if (len > length - Wire.ShardHeader)
                continue;

            var slot = slots[seq % Ring];
            if (passed)
            {
                // Without reordering the playout went on without it, but a rebuilt
                // packet is still worth delivering, like a late one
                if (slot.Used && slot.Seq == seq && slot.Present)
                    continue;
                Store(
                    slot,
                    seq,
                    sendMs,
                    session.MapSendTime(sendMs, now),
                    now,
                    data[i],
                    Wire.ShardHeader,
                    len,
                    true
                );
                session.Stats.Recovered++;
                session.Deliver(slot.Data, slot.Length, channel, slot.Arrival);
                continue;
            }

            Store(
                slot,
                seq,
                sendMs,
                session.MapSendTime(sendMs, now),
                now,
                data[i],
                Wire.ShardHeader,
                len,
                true
            );
            session.Stats.Recovered++;
            if ((int)(seq - highest) > 0)
                highest = seq;
        }
    }

    private bool Has(uint seq)
    {
        var slot = slots[seq % Ring];
        return slot.Used && slot.Seq == seq && slot.Present;
    }

    // How late a packet may arrive over the base delay before it counts as lost
    private double Deadline(double now) => session.LateLimit + FecExtra(now);

    // While the peer sends parity, a packet may be rebuilt only after its group
    // closes, so the playout waits for the FEC window too. It keeps waiting for a
    // while after the parity stops, so the latency doesn't jump back and forth.
    private double FecExtra(double now) =>
        now - LastParity < 10_000 ? session.Settings.FecWindowMs : 0;

    // Hands over every packet that is due, in sequence order
    private void Pump(double now)
    {
        if (!started)
            return;

        var stats = session.Stats;
        var reorder = session.ReorderOn;
        var jitter = session.JitterOn;
        var basis = session.Delay.Base;
        var delay = session.PlayoutDelay + FecExtra(now);
        var deadline = Deadline(now);

        while ((int)(highest - next) >= 0)
        {
            var slot = slots[next % Ring];
            if (slot.Used && slot.Seq == next && slot.Present)
            {
                if (
                    now - slot.Arrival >= QueueLimits.StateMs
                    || (jitter && slot.Arrival > slot.SendLocal + basis + deadline)
                )
                {
                    // Arrived later than the P99 plus the margin: lost for the game,
                    // but not on the wire
                    stats.Late++;
                    Account(slot, slot.Arrivals, now);
                    next++;
                    continue;
                }

                if (
                    jitter
                    && now - slot.Arrival < QueueLimits.HoldMs
                    && now < slot.SendLocal + basis + delay
                )
                    break;

                Account(slot, slot.Arrivals, now);
                stats.Delivered++;
                session.Deliver(slot.Data, slot.Length, channel, slot.Arrival);
                next++;
                continue;
            }

            // A gap: wait for the missing packet until the deadline of the next one
            var following = FindPresentAfter(next);
            if (reorder)
            {
                if (following == null)
                    break;
                var until = Math.Min(
                    following.Arrival + QueueLimits.HoldMs,
                    following.SendLocal + basis + deadline
                );
                var hold = session.Settings.MaxHoldMs;
                if (hold >= 0)
                    until = Math.Min(until, following.Arrival + hold);
                if (now < until)
                    break;
            }

            stats.Lost++;
            slot.Seq = next;
            slot.Used = true;
            slot.Present = false;
            slot.SendLocal = following?.SendLocal ?? now;
            Account(slot, 0, now);
            next++;
        }
    }

    // Counts the copies sent and lost of a packet the playout passed
    private void Account(Slot slot, int arrivals, double now)
    {
        // Packets that went missing while this process was frozen were lost
        // locally, not on the network: they don't count toward the loss rate
        if (arrivals == 0 && now < session.IgnoreLossUntil)
        {
            slot.MissingCounted = 0;
            session.Stats.LostInPause++;
            return;
        }

        var copies = slot.Copies > 0 ? slot.Copies : lastCopies;
        var missing = copies - Math.Min(arrivals, copies);
        slot.MissingCounted = missing;
        slot.CountedInterval = session.IntervalIndex;
        session.IntervalExpected += copies;
        session.IntervalMissing += missing;

        if (arrivals == 0)
        {
            lossRun++;
            if (lossRun > session.IntervalBurst)
                session.IntervalBurst = lossRun;
        }
        else
        {
            lossRun = 0;
        }
    }

    private Slot FindPresentAfter(uint seq)
    {
        for (var s = seq + 1; (int)(highest - s) >= 0; s++)
        {
            var slot = slots[s % Ring];
            if (slot.Used && slot.Seq == s && slot.Present)
                return slot;
        }

        return null;
    }
}
