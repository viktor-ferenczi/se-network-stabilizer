using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.Stabilizer;

public class StabilizerStats
{
    public long DataSent;
    public long ParitySent;
    public long CopiesSent;
    public long DataReceived;
    public long Duplicates;
    public long OutOfOrder;
    public long Late;
    public long Lost;
    public long Recovered;
    public long Delivered;
    public long Corrections;
    public long LostInPause;

    // Reliable game packets: wrapped and sent, of them sent as a copy too,
    // handed to the game, of them from the copy, copies that came second
    public long ReliableSent;
    public long ReliableCopies;
    public long ReliableDelivered;
    public long ReliableRaced;
    public long ReliableDuplicates;
    public long ResendsAsked;
    public long ResendsSent;

    public StabilizerStats Clone() => (StabilizerStats)MemberwiseClone();
}

// What the client learned about the link to a server, to start from next time
public class NetworkProfile
{
    public bool ServerHasPlugin;

    // Our receiving direction: measured here
    public double ReceiveP99;
    public double ReceiveLoss;

    // Our sending direction: reported by the peer
    public double SendP99;
    public double SendLoss;
}

// The stabilized link with one peer
public class Session
{
    private const double UpdateIntervalMs = 250;
    private const double HelloIntervalMs = 1000;
    private const int HelloAttempts = 10;

    private readonly StabilizerEngine engine;
    private readonly Dictionary<int, StreamSender> senders = new Dictionary<int, StreamSender>();
    private readonly Dictionary<int, StreamReceiver> receivers =
        new Dictionary<int, StreamReceiver>();
    private readonly List<(double Time, double Created, byte[] Data, int Channel)> scheduled =
        new List<(double, double, byte[], int)>();
    private readonly byte[] control = new byte[64];

    private const double TraceMs = 60_000;
    private readonly double created;
    private bool clockSet;
    private uint firstSendMs;
    private double firstReceive;
    private double nextUpdate;
    private double lastUpdate;
    private double lastData = double.NegativeInfinity;
    private int helloAttempts;
    private double nextHello;

    public readonly ulong Peer;
    public bool NeedsReconnect { get; internal set; }
    public readonly uint Nonce;
    public StabilizerSettings Settings;
    public readonly StabilizerStats Stats = new StabilizerStats();
    public readonly DelayEstimator Delay = new DelayEstimator();
    public readonly LossEstimator Loss = new LossEstimator();
    public readonly RateEstimator SendRate = new RateEstimator();
    public readonly ProbeStats Probes = new ProbeStats();
    private double nextProbe;
    private uint probeSeq;
    private readonly Dictionary<int, uint> reliableSeq = new Dictionary<int, uint>();

    // Recent reliable packets, for the peer to ask for again. Their copies go
    // again on the unreliable stream, in fragments at most every 250 ms. A packet
    // too large to race goes again through the transport, which never loses one
    // by itself, so only once it is long overdue.
    private const int KeptPackets = 8192;
    private const int KeptBytes = 16 << 20;
    private const double TransportResendMs = 5000;

    // Larger packets are raced in fragments up to this size, and their fragments
    // are sent again at most this often
    private const int MaxRacedBytes = 64 << 10;
    private const double FragmentResendMs = 250;

    private class KeptPacket
    {
        public byte[] Wrapped;
        public double Sent;
        public double Raced = double.NegativeInfinity;
    }

    private readonly Dictionary<(int, uint), KeptPacket> kept =
        new Dictionary<(int, uint), KeptPacket>();
    private readonly Queue<(int, uint)> keptOrder = new Queue<(int, uint)>();
    private int keptBytes;
    private readonly Dictionary<int, ReliableReceiver> reliableReceivers =
        new Dictionary<int, ReliableReceiver>();

    // Time of the packet or tick being handled
    private double now;
    internal double Now => now;
    public readonly Random Random;

    // We send stabilized packets to the peer
    public bool Active { get; internal set; }

    // The client got the server's HelloAck
    public bool Confirmed { get; internal set; }

    public double LastHeard;

    // The peer's view of our sending direction, from its reports
    public double RemoteLoss;
    public double RemoteP99;
    public double RemoteResidual;
    public double RemoteBurst;

    // Typical length of the loss bursts we see, in packets
    public readonly Kalman Burst = new Kalman();

    public bool ReorderOn { get; private set; }
    public bool JitterOn { get; private set; }
    public bool FecOn { get; private set; }
    public bool DuplicateOn { get; private set; }

    // Both ends race reliable packets, agreed in the handshake: every reliable
    // game packet is numbered and wrapped, see ReliableReceiver
    public bool ReliableWrap { get; internal set; }

    // Reliable packets up to 64 KB go out as an unreliable copy too
    public bool RacingOn { get; private set; }
    public double PlayoutDelay { get; private set; }
    public double LateLimit { get; private set; }

    // Loss counts of the current report interval. They go into the loss estimate one
    // interval later, so that packets arriving after the playout gave up on them
    // can still be taken back.
    internal int IntervalIndex;
    internal int IntervalExpected;
    internal int IntervalMissing;
    internal int IntervalBurst;
    private int pendingExpected;
    private int pendingMissing;
    private int pendingBurst;

    internal Session(
        StabilizerEngine engine,
        ulong peer,
        uint nonce,
        StabilizerSettings settings,
        double now
    )
    {
        this.engine = engine;
        Peer = peer;
        Nonce = nonce;
        Settings = settings;
        Random = new Random(unchecked((int)(peer ^ nonce)));
        LastHeard = now;
        created = now;
        lastUpdate = now;
        nextUpdate = now + UpdateIntervalMs;

        // A new link counts as perfect until measured otherwise, so one bad first
        // interval moves the loss estimate only part of the way
        Loss.Seed(0);
        Decide();
    }

    internal void ApplyProfile(NetworkProfile profile)
    {
        if (profile == null)
            return;

        Delay.Seed(profile.ReceiveP99);
        Loss.Seed(profile.ReceiveLoss);
        RemoteP99 = profile.SendP99;
        RemoteLoss = profile.SendLoss;
        Decide();
    }

    public NetworkProfile ToProfile() =>
        new NetworkProfile
        {
            ServerHasPlugin = Confirmed,
            ReceiveP99 = Delay.P99,
            ReceiveLoss = Loss.Loss,
            SendP99 = RemoteP99,
            SendLoss = RemoteLoss,
        };

    // A packet counted as missing in the given interval arrived after all
    internal void CorrectMissing(int interval)
    {
        if (interval == IntervalIndex)
            IntervalMissing--;
        else if (interval == IntervalIndex - 1)
            pendingMissing--;
    }

    // Feature switches, with some hysteresis in auto mode
    // Duplicates cost two to four times the bandwidth, so they start only after
    // the loss stayed high for this many updates (2 seconds)
    private const int DuplicateConfirmUpdates = 8;
    private int highLossUpdates;

    // measured: called with a new measurement, not with a remembered profile
    private void Decide(bool measured = false)
    {
        var s = Settings;
        var p99 = Delay.P99;
        var lossPercent = RemoteLoss * 100;
        var wasJitter = JitterOn;
        var wasFec = FecOn;
        var wasDuplicate = DuplicateOn;
        var wasRacing = RacingOn;

        if (measured)
            highLossUpdates = lossPercent >= s.DuplicateLossPercent ? highLossUpdates + 1 : 0;
        var sustained = !measured || highLossUpdates >= DuplicateConfirmUpdates;

        ReorderOn = s.Reorder != FeatureMode.Off;
        JitterOn = Switch(
            s.Jitter,
            JitterOn,
            p99 > s.JitterThresholdMs,
            p99 < s.JitterThresholdMs * 0.5
        );
        DuplicateOn = Switch(
            s.Duplicate,
            DuplicateOn,
            lossPercent >= s.DuplicateLossPercent && sustained,
            lossPercent < s.DuplicateLossPercent * 0.8
        );
        FecOn =
            !DuplicateOn
            && Switch(
                s.Fec,
                FecOn,
                lossPercent > s.FecMinLossPercent,
                lossPercent < s.FecMinLossPercent * 0.5
            );

        RacingOn =
            ReliableWrap
            && Switch(
                s.Reliable,
                RacingOn,
                lossPercent > s.FecMinLossPercent,
                lossPercent < s.FecMinLossPercent * 0.5
            );

        var limited = Math.Min(p99, s.MaxDelayMs);
        PlayoutDelay = limited;
        LateLimit = limited * (1 + s.LateMarginPercent / 100.0);

        if (
            measured
            && (
                JitterOn != wasJitter
                || FecOn != wasFec
                || DuplicateOn != wasDuplicate
                || RacingOn != wasRacing
            )
        )
            engine.OnModeChanged(this);
    }

    // The handshake decided whether reliable packets are raced
    internal void SetReliableWrap(bool on)
    {
        ReliableWrap = on;
        Decide();
    }

    private static bool Switch(FeatureMode mode, bool current, bool turnOn, bool turnOff) =>
        mode switch
        {
            FeatureMode.On => true,
            FeatureMode.Off => false,
            _ => current ? !turnOff : turnOn,
        };

    internal int ParityCount(int n)
    {
        if (!FecOn)
            return 0;

        var maxParity = Math.Min(
            ReedSolomon.MaxParity,
            (int)Math.Ceiling(n * Settings.MaxFecOverheadPercent / 100.0)
        );
        if (maxParity < 1)
            return 0;

        // Losses in bursts hit one group together, so the parity covers a typical burst
        var m = Policy.ParityCount(n, RemoteLoss, Settings.TargetLossPercent / 100.0, maxParity);
        m = Math.Max(m, (int)Math.Min(Math.Ceiling(RemoteBurst), maxParity));
        return Math.Max(1, m);
    }

    private int CopyCount() =>
        DuplicateOn
            ? Policy.CopyCount(RemoteLoss, Settings.TargetLossPercent / 100.0, Settings.MaxCopies)
            : 1;

    // Maps the peer's send time onto our clock, offset by the first packet's delay
    internal double MapSendTime(uint sendMs, double now)
    {
        if (!clockSet)
        {
            clockSet = true;
            firstSendMs = sendMs;
            firstReceive = now;
        }

        return firstReceive + (int)(sendMs - firstSendMs);
    }

    internal bool ReceiveTimingValid => engine.ReceiveTimingValid;

    // Losses found before this time happened during a pause of the receiver
    internal double IgnoreLossUntil = double.NegativeInfinity;

    internal void SendUnreliable(byte[] data, int length, int channel) =>
        engine.Transport.Send(Peer, data, length, false, channel);

    internal bool Schedule(double now, double delay, byte[] data, int length, int channel)
    {
        if (scheduled.Count >= QueueLimits.Packets || delay >= QueueLimits.StateMs)
            return false;
        var copy = new byte[length];
        Array.Copy(data, copy, length);
        scheduled.Add((now + delay, now, copy, channel));
        return true;
    }

    internal void Deliver(byte[] data, int length, int channel, double arrival)
    {
        // A raced copy of a reliable packet, it goes in order with the transport's copies
        if (length >= Wire.ReliableHeader && data[0] == Wire.Magic && data[1] == Wire.ReliableCopy)
        {
            ReliableReceiverOf(channel)
                .OnCopy(
                    new Reader(data, 2).UInt(),
                    data,
                    Wire.ReliableHeader,
                    length - Wire.ReliableHeader
                );
            return;
        }

        if (length > Wire.FragmentHeader && data[0] == Wire.Magic && data[1] == Wire.Fragment)
        {
            var r = new Reader(data, 2);
            var seq = r.UInt();
            var index = r.Byte();
            var count = r.Byte();
            ReliableReceiverOf(channel)
                .OnFragment(
                    seq,
                    index,
                    count,
                    data,
                    Wire.FragmentHeader,
                    length - Wire.FragmentHeader
                );
            return;
        }

        DeliverGame(data, length, channel, false, arrival);
    }

    private void DeliverGame(byte[] data, int length, int channel, bool reliable, double arrival)
    {
        if (engine.Transport is ITimedDelivery timed)
            timed.Deliver(Peer, data, length, channel, reliable, arrival);
        else
            engine.Transport.Deliver(Peer, data, length, channel);
    }

    // A reliable packet's turn came: ours (a probe) or the game's
    internal void DeliverReliable(byte[] data, int channel, double arrival)
    {
        if (data.Length >= 2 && data[0] == Wire.Magic)
            OnPacket(data, data.Length, channel, now);
        else
            DeliverGame(data, data.Length, channel, true, arrival);
    }

    // Anything off with the reliable numbering, for the logs; empty when all is well
    public string ReliableState()
    {
        var notes = reliableReceivers
            .Where(kv => kv.Value.Held > 0 || kv.Value.Jumps > 0)
            .Select(kv => $"ch{kv.Key} {kv.Value.Describe()}")
            .ToList();
        if (engine.RefusedSends > 0)
            notes.Add(
                $"the transport refused {engine.RefusedSends} sends, the last {engine.LastRefused}"
            );
        return notes.Count == 0 ? "" : $" ({string.Join("; ", notes)})";
    }

    private ReliableReceiver ReliableReceiverOf(int channel)
    {
        if (!reliableReceivers.TryGetValue(channel, out var receiver))
            reliableReceivers[channel] = receiver = new ReliableReceiver(this, channel);
        return receiver;
    }

    // Numbers and wraps a reliable packet, sends it through the transport and,
    // while racing, a copy of it on the unreliable stream
    internal void SendReliable(byte[] data, int length, int channel, double now)
    {
        reliableSeq.TryGetValue(channel, out var seq);
        reliableSeq[channel] = seq + 1;

        var wrapped = new byte[length + Wire.ReliableHeader];
        var w = new Writer(wrapped, 0);
        w.Byte(Wire.Magic);
        w.Byte(Wire.Reliable);
        w.UInt(seq);
        Array.Copy(data, 0, wrapped, Wire.ReliableHeader, length);
        engine.Transport.Send(Peer, wrapped, wrapped.Length, true, channel);
        Stats.ReliableSent++;

        var packet = Keep(channel, seq, wrapped, now);
        if (RacingOn && Race(packet, channel, seq, now))
            Stats.ReliableCopies++;
    }

    // Sends the copy of a kept packet, in fragments when it doesn't fit into one
    private bool Race(KeptPacket packet, int channel, uint seq, double now)
    {
        var wrapped = packet.Wrapped;
        if (wrapped.Length <= engine.MaxPayload)
        {
            SendData(CopyOf(wrapped), wrapped.Length, channel, now);
            return true;
        }

        var part = engine.MaxPayload - Wire.FragmentHeader;
        var payload = wrapped.Length - Wire.ReliableHeader;
        var count = (payload + part - 1) / part;
        if (payload > MaxRacedBytes || count > 255)
            return false;

        packet.Raced = now;
        for (var i = 0; i < count; i++)
        {
            var offset = i * part;
            var length = Math.Min(part, payload - offset);
            var fragment = new byte[Wire.FragmentHeader + length];
            var w = new Writer(fragment, 0);
            w.Byte(Wire.Magic);
            w.Byte(Wire.Fragment);
            w.UInt(seq);
            w.Byte((byte)i);
            w.Byte((byte)count);
            Array.Copy(
                wrapped,
                Wire.ReliableHeader + offset,
                fragment,
                Wire.FragmentHeader,
                length
            );
            SendData(fragment, fragment.Length, channel, now);
        }
        return true;
    }

    private static byte[] CopyOf(byte[] wrapped)
    {
        var copy = (byte[])wrapped.Clone();
        copy[1] = Wire.ReliableCopy;
        return copy;
    }

    private KeptPacket Keep(int channel, uint seq, byte[] wrapped, double now)
    {
        var packet = new KeptPacket { Wrapped = wrapped, Sent = now };
        kept[(channel, seq)] = packet;
        keptOrder.Enqueue((channel, seq));
        keptBytes += wrapped.Length;
        while (keptOrder.Count > KeptPackets || keptBytes > KeptBytes)
        {
            var key = keptOrder.Dequeue();
            if (kept.TryGetValue(key, out var old))
            {
                keptBytes -= old.Wrapped.Length;
                kept.Remove(key);
            }
        }
        return packet;
    }

    internal void SendResend(int channel, uint seq, int count)
    {
        var message = new byte[Wire.ResendLength];
        var w = new Writer(message, 0);
        w.Byte(Wire.Magic);
        w.Byte(Wire.Resend);
        w.UInt(seq);
        w.UShort(count);
        engine.Transport.Send(Peer, message, message.Length, false, channel);
        Stats.ResendsAsked++;
    }

    private void OnResend(uint seq, int count, int channel)
    {
        for (var i = 0; i < count; i++)
        {
            var key = seq + (uint)i;
            if (!kept.TryGetValue((channel, key), out var packet))
                continue;
            var resent = false;
            if (
                packet.Wrapped.Length <= engine.MaxPayload
                || now - packet.Raced >= FragmentResendMs
            )
                resent = Race(packet, channel, key, now);

            // The transport never loses a packet by itself, this is the last resort
            if (packet.Wrapped.Length > engine.MaxPayload && now - packet.Sent >= TransportResendMs)
            {
                packet.Sent = now;
                engine.Transport.Send(Peer, packet.Wrapped, packet.Wrapped.Length, true, channel);
                resent = true;
            }
            if (resent)
                Stats.ResendsSent++;
        }
    }

    internal void SendData(byte[] data, int length, int channel, double now)
    {
        if (!senders.TryGetValue(channel, out var sender))
            senders[channel] = sender = new StreamSender(this, channel);

        SendRate.Add(length);
        sender.Send(data, length, now, StabilizerEngine.WireTime(now), CopyCount(), FecOn);
    }

    internal void OnPacket(byte[] buffer, int length, int channel, double now)
    {
        this.now = now;
        LastHeard = now;
        var r = new Reader(buffer, 1);
        switch (r.Byte())
        {
            case Wire.Data:
                if (length < Wire.DataHeader)
                    return;
                lastData = now;
                var seq = r.UInt();
                var sendMs = r.UInt();
                var copies = r.Byte();
                Receiver(channel)
                    .OnData(
                        seq,
                        sendMs,
                        copies,
                        buffer,
                        Wire.DataHeader,
                        length - Wire.DataHeader,
                        now
                    );
                break;

            case Wire.Parity:
                if (length <= Wire.ParityHeader + Wire.ShardHeader)
                    return;
                lastData = now;
                var first = r.UInt();
                var n = r.Byte();
                var m = r.Byte();
                var j = r.Byte();
                Receiver(channel)
                    .OnParity(
                        first,
                        n,
                        m,
                        j,
                        buffer,
                        Wire.ParityHeader,
                        length - Wire.ParityHeader,
                        now
                    );
                break;

            case Wire.Report:
                if (length < Wire.ReportLength)
                    return;
                RemoteLoss = r.UShort() / 65535.0;
                RemoteP99 = r.UShort();
                RemoteResidual = r.UShort() / 65535.0;
                RemoteBurst = r.Byte();
                break;

            case Wire.Reliable:
                if (length < Wire.ReliableHeader)
                    return;
                ReliableReceiverOf(channel)
                    .OnTransport(
                        r.UInt(),
                        buffer,
                        Wire.ReliableHeader,
                        length - Wire.ReliableHeader
                    );
                break;

            case Wire.Resend:
                if (length < Wire.ResendLength)
                    return;
                var resendFrom = r.UInt();
                OnResend(resendFrom, Math.Min(r.UShort(), 64), channel);
                break;

            case Wire.Probe:
                // Probes read after a pause waited in the transport for an unknown time
                if (length < Wire.ProbeLength || !engine.ReceiveTimingValid)
                    return;
                var isReliable = r.Byte() != 0;
                var probeSeq = r.UInt();
                var probeSent = r.UInt();
                Probes.Add(
                    isReliable,
                    probeSeq,
                    unchecked((int)(StabilizerEngine.WireTime(now) - probeSent))
                );
                break;
        }
    }

    private StreamReceiver Receiver(int channel)
    {
        if (!receivers.TryGetValue(channel, out var receiver))
            receivers[channel] = receiver = new StreamReceiver(this, channel);
        return receiver;
    }

    internal void StartHello(double now)
    {
        helloAttempts = 0;
        nextHello = now;
    }

    internal void Tick(double now)
    {
        this.now = now;
        if (!Confirmed && helloAttempts < HelloAttempts && now >= nextHello && !engine.IsServer)
        {
            helloAttempts++;
            nextHello = now + HelloIntervalMs;
            SendHello();
        }

        for (var i = scheduled.Count - 1; i >= 0; i--)
        {
            var item = scheduled[i];
            if (now < item.Time)
                continue;
            scheduled.RemoveAt(i);
            if (now - item.Created >= QueueLimits.StateMs)
                continue;
            engine.Transport.Send(Peer, item.Data, item.Data.Length, false, item.Channel);
            Stats.CopiesSent++;
        }

        foreach (var sender in senders.Values)
            sender.Tick(now);
        foreach (var receiver in reliableReceivers.Values)
            receiver.Tick(now);

        if (engine.ProbeIntervalMs > 0 && Active && now >= nextProbe)
        {
            nextProbe = now + engine.ProbeIntervalMs;
            probeSeq++;
            SendProbe(true, now);
            SendProbe(false, now);
        }

        foreach (var receiver in receivers.Values)
            receiver.Tick(now);

        if (now < nextUpdate)
            return;

        nextUpdate = now + UpdateIntervalMs;
        Update(now);
    }

    private void Update(double now)
    {
        Delay.Update(Settings.KalmanRatio, now);
        SendRate.Update((now - lastUpdate) / 1000.0, Settings.KalmanRatio);
        lastUpdate = now;

        var expected = pendingExpected;
        var missing = Math.Max(0, Math.Min(expected, pendingMissing));
        Loss.Add(expected, missing);

        if (engine.Trace != null && now - created < TraceMs)
        {
            var t = Stats;
            engine.Trace(
                $"{Peer} t+{now - created:F0} ms: interval expected {expected} missing {pendingMissing} -> loss {Loss.Loss * 100:F1}%, "
                    + $"received {t.DataReceived} delivered {t.Delivered} lost {t.Lost} late {t.Late} rebuilt {t.Recovered} "
                    + $"duplicates {t.Duplicates} reordered {t.OutOfOrder} corrections {t.Corrections} lost in pause {t.LostInPause}, "
                    + $"p99 {Delay.P99:F0} base {Delay.Base:F0} ms, stale reads {engine.StaleReads}, longest read pause {engine.LongestReadPause:F0} ms"
            );
        }

        // Single losses are what the binomial model expects, only longer bursts count
        if (missing > 0)
            Burst.Update(pendingBurst, 1, 10);

        pendingExpected = IntervalExpected;
        pendingMissing = IntervalMissing;
        pendingBurst = IntervalBurst;
        IntervalExpected = 0;
        IntervalMissing = 0;
        IntervalBurst = 0;
        IntervalIndex++;

        var wasFec = FecOn;
        Decide(measured: true);
        if (wasFec && !FecOn)
            foreach (var sender in senders.Values)
                sender.Flush();

        // Report what we receive while the peer sends us stabilized packets
        if (now - lastData < 5000)
            SendReport();
    }

    private void SendProbe(bool reliable, double now)
    {
        var probe = new byte[Wire.ProbeLength];
        var w = new Writer(probe, 0);
        w.Byte(Wire.Magic);
        w.Byte(Wire.Probe);
        w.Byte(reliable ? 1 : 0);
        w.UInt(probeSeq);
        w.UInt(StabilizerEngine.WireTime(now));
        // A reliable probe takes the way of the game's reliable packets
        if (reliable && ReliableWrap)
            SendReliable(probe, probe.Length, Wire.ControlChannel, now);
        else
            engine.Transport.Send(Peer, probe, probe.Length, reliable, Wire.ControlChannel);
    }

    private void SendReport()
    {
        var stats = Stats;
        var passed = stats.Delivered + stats.Lost + stats.Late;
        var w = new Writer(control, 0);
        w.Byte(Wire.Magic);
        w.Byte(Wire.Report);
        w.UShort((int)Math.Round(Loss.Loss * 65535));
        w.UShort((int)Math.Ceiling(Delay.P99));
        w.UShort(
            passed > 0 ? (int)Math.Round((double)(stats.Lost + stats.Late) / passed * 65535) : 0
        );
        var burst = Burst.HasValue ? Math.Ceiling(Burst.Value - 0.25) : 0;
        w.Byte(
            burst < 2 ? 0
            : burst > 255 ? 255
            : (int)burst
        );
        engine.Transport.Send(Peer, control, w.Position, false, Wire.ControlChannel);
    }

    private void SendHello()
    {
        var w = new Writer(control, 0);
        w.Byte(Wire.Magic);
        w.Byte(Wire.Hello);
        w.Byte(Wire.Version);
        w.UInt(Nonce);
        Settings.Write(control, w.Position);
        engine.Transport.Send(Peer, control, Wire.HelloLength, true, Wire.ControlChannel);
    }

    internal void SendHelloAck()
    {
        var w = new Writer(control, 0);
        w.Byte(Wire.Magic);
        w.Byte(Wire.HelloAck);
        w.Byte(Wire.Version);
        w.UInt(Nonce);
        w.Byte(ReliableWrap ? Wire.ReliableFlag : 0);
        engine.Transport.Send(Peer, control, w.Position, true, Wire.ControlChannel);
    }
}
