using System;
using System.Collections.Generic;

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
    private readonly List<(double Time, byte[] Data, int Channel)> scheduled =
        new List<(double, byte[], int)>();
    private readonly byte[] control = new byte[64];

    private const double TraceMs = 30_000;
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
    public readonly uint Nonce;
    public StabilizerSettings Settings;
    public readonly StabilizerStats Stats = new StabilizerStats();
    public readonly DelayEstimator Delay = new DelayEstimator();
    public readonly LossEstimator Loss = new LossEstimator();
    public readonly RateEstimator SendRate = new RateEstimator();
    public readonly ProbeStats Probes = new ProbeStats();
    private double nextProbe;
    private uint probeSeq;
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

        var limited = Math.Min(p99, s.MaxDelayMs);
        PlayoutDelay = limited;
        LateLimit = limited * (1 + s.LateMarginPercent / 100.0);

        if (measured && (JitterOn != wasJitter || FecOn != wasFec || DuplicateOn != wasDuplicate))
            engine.OnModeChanged(this);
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

    internal void Schedule(double time, byte[] data, int channel) =>
        scheduled.Add((time, data, channel));

    internal void Deliver(byte[] data, int length, int channel) =>
        engine.Transport.Deliver(Peer, data, length, channel);

    internal void SendData(byte[] data, int length, int channel, double now)
    {
        if (!senders.TryGetValue(channel, out var sender))
            senders[channel] = sender = new StreamSender(this, channel);

        SendRate.Add(length);
        sender.Send(data, length, now, StabilizerEngine.WireTime(now), CopyCount(), FecOn);
    }

    internal void OnPacket(byte[] buffer, int length, int channel, double now)
    {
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
            engine.Transport.Send(Peer, item.Data, item.Data.Length, false, item.Channel);
            Stats.CopiesSent++;
        }

        foreach (var sender in senders.Values)
            sender.Tick(now);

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
        engine.Transport.Send(Peer, control, w.Position, true, Wire.ControlChannel);
    }
}
