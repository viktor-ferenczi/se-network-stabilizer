using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.Stabilizer;

// Reliable game packets of one channel while the link races them. The sender
// numbers each one and sends it through the transport, which delivers it for
// sure and in order, but holds back every later packet while it resends a lost
// one. Packets up to 64 KB also go out as a copy on the unreliable stream, with
// its parity, the larger ones in fragments. This hands each packet to the game
// once, in order, from whichever of the two copies arrives first. A copy lost even so would hold back every later
// packet until the transport resends it, which takes seconds on a bad link, so
// a gap that outlives the parity window gets its copies asked for again.
internal class ReliableReceiver
{
    private int heldBytes;

    // How often a gap is asked for, and the most asked for at once
    private const double ResendIntervalMs = 60;
    private const int MaxResend = 64;

    // A gap the copies didn't fill in this time is left to the transport, asking on
    // would only add to its queue. Asked again once the transport is silent this long.
    private const double AskMs = 2000;
    private const double SilentMs = 5000;

    private double oldest = double.NaN;
    private double gapSince = double.NaN;
    private double nextResend;

    private readonly Session session;
    private readonly int channel;

    // Larger packets' copies being put together from their fragments
    private const int MaxAssemblies = 64;
    private readonly Dictionary<uint, byte[][]> assemblies = new Dictionary<uint, byte[][]>();

    private readonly Dictionary<uint, (byte[] Data, bool Raced, double Arrival)> held =
        new Dictionary<uint, (byte[], bool, double)>();

    // The numbering starts at the first packet the transport brings: copies can
    // overtake reliable packets sent before the link started racing, the
    // transport's copies can't
    private bool synced;
    private uint next;

    // The transport delivers in order: a jump in its numbering is a packet it lost
    private uint lastTransport;
    private double lastTransportAt = double.NegativeInfinity;

    // The packet in turn, and since when it is
    private uint turn;
    private double turnSince;
    private int jumps;
    private string firstJump = "";

    public ReliableReceiver(Session session, int channel)
    {
        this.session = session;
        this.channel = channel;
    }

    public int Held => held.Count;
    public int Jumps => jumps;

    public string Describe()
    {
        var lowest = held.Count == 0 ? "-" : held.Keys.Min().ToString();
        var skips = jumps == 0 ? "" : $", the transport skipped {jumps} times, first {firstJump}";
        return $"waiting for #{(synced ? next.ToString() : "the first")}, holding {held.Count} from #{lowest}{skips}";
    }

    // The transport hasn't passed the packet in turn: it brings it now or later
    private bool Coming => synced && (int)(lastTransport - next) <= 0;

    // Waited too long: the time counts from the transport's last packet while it is
    // still on its way to the one in turn, as a slow link without the plugin would wait
    private bool Expired(double now) =>
        now - (Coming ? Math.Max(oldest, lastTransportAt) : oldest) >= QueueLimits.ReliableGapMs;

    public void Tick(double now)
    {
        if (Expired(now))
            session.NeedsReconnect = true;
        if (!synced || held.Count == 0 || held.ContainsKey(next))
        {
            gapSince = double.NaN;
            return;
        }

        // A later packet is here, the one in turn isn't: once its copy had the
        // time to be rebuilt from parity, ask for it again
        if (double.IsNaN(gapSince))
        {
            gapSince = now;
            nextResend = now + session.Settings.FecWindowMs + 10;
            turnSince = now;
        }
        if (turn != next)
        {
            turn = next;
            turnSince = now;
        }
        if (Coming && now - turnSince >= AskMs && now - lastTransportAt < SilentMs)
            return;
        if (session.NeedsReconnect || now < nextResend)
            return;
        nextResend = now + ResendIntervalMs;

        var count = 1;
        while (count < MaxResend && !held.ContainsKey(next + (uint)count))
            count++;
        session.SendResend(channel, next, count);
    }

    public void OnTransport(uint seq, byte[] buffer, int offset, int length)
    {
        if (!synced)
        {
            synced = true;
            next = seq;
            // A raced copy may predate the first transport packet, including across wrap.
            foreach (var key in held.Keys.Where(key => unchecked((int)(key - seq)) < 0).ToArray())
            {
                heldBytes -= held[key].Data.Length;
                held.Remove(key);
            }
            foreach (
                var key in assemblies.Keys.Where(key => unchecked((int)(key - seq)) < 0).ToArray()
            )
                assemblies.Remove(key);
            RefreshOldest();
        }
        else if ((int)(seq - lastTransport) > 1)
        {
            if (jumps++ == 0)
                firstJump = $"({lastTransport} -> {seq})";
        }
        // Checked before this packet counts as the transport's progress
        if (Expired(session.Now))
            session.NeedsReconnect = true;
        if ((int)(seq - lastTransport) > 0)
            lastTransport = seq;
        lastTransportAt = session.Now;

        Accept(seq, buffer, offset, length, false);
    }

    public void OnCopy(uint seq, byte[] buffer, int offset, int length) =>
        Accept(seq, buffer, offset, length, true);

    // A part of a larger packet's copy; parts of earlier rounds count too
    public void OnFragment(uint seq, int index, int count, byte[] buffer, int offset, int length)
    {
        if (index >= count || (synced && (int)(seq - next) < 0) || held.ContainsKey(seq))
            return;

        if (!assemblies.TryGetValue(seq, out var parts) || parts.Length != count)
        {
            if (assemblies.Count >= MaxAssemblies)
                assemblies.Remove(assemblies.Keys.Min());
            assemblies[seq] = parts = new byte[count][];
        }
        if (parts[index] != null)
            return;
        parts[index] = new byte[length];
        Array.Copy(buffer, offset, parts[index], 0, length);
        if (parts.Any(p => p == null))
            return;

        assemblies.Remove(seq);
        var data = new byte[parts.Sum(p => p.Length)];
        var at = 0;
        foreach (var p in parts)
        {
            Array.Copy(p, 0, data, at, p.Length);
            at += p.Length;
        }
        Accept(seq, data, 0, data.Length, true);
    }

    private void Accept(uint seq, byte[] buffer, int offset, int length, bool raced)
    {
        if (Expired(session.Now))
            session.NeedsReconnect = true;
        if (session.NeedsReconnect)
            return;
        var stats = session.Stats;
        if ((synced && (int)(seq - next) < 0) || held.ContainsKey(seq))
            stats.ReliableDuplicates++;
        else
        {
            // The packet in turn always fits, it doesn't stay
            if (
                (!synced || seq != next)
                && (held.Count >= QueueLimits.Packets || length > QueueLimits.Bytes - heldBytes)
            )
            {
                // No room for a copy: the transport still brings the packet
                if (!raced || !Coming)
                    session.NeedsReconnect = true;
                return;
            }
            heldBytes += length;
            var data = new byte[length];
            Array.Copy(buffer, offset, data, 0, length);
            held[seq] = (data, raced, session.Now);
            if (double.IsNaN(oldest))
                oldest = session.Now;
        }

        if (!synced)
            return;

        var start = next;
        while (held.TryGetValue(next, out var packet))
        {
            held.Remove(next);
            heldBytes -= packet.Data.Length;
            assemblies.Remove(next);
            next++;
            stats.ReliableDelivered++;
            if (packet.Raced)
                stats.ReliableRaced++;
            // Its time to be read starts now: the wait behind the gap wasn't the
            // game's, and it has its own limit
            session.DeliverReliable(packet.Data, channel, session.Now);
        }
        if (start != next)
            RefreshOldest();
    }

    private void RefreshOldest() =>
        oldest = held.Count == 0 ? double.NaN : held.Values.Min(packet => packet.Arrival);
}
