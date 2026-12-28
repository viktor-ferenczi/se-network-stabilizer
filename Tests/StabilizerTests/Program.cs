using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Network;
using Shared.Stabilizer;
using StabilizerTests;

// Unit tests of the stabilizer core, and a simulated lossy link comparing the
// game traffic with and without the plugin. Prints PASS/FAIL lines and exits
// with the number of failures.
//
//   dotnet run --project Tests/StabilizerTests            all tests
//   dotnet run --project Tests/StabilizerTests -- kalman   Kalman ratio sweep only
//   dotnet run --project Tests/StabilizerTests -- trace    delay estimates over time
//   dotnet run --project Tests/StabilizerTests -- load     a world load per setup and rate
//   dotnet run --project Tests/StabilizerTests -- udp ...  real UDP traffic, see UdpHarness

var failures = 0;

void Check(bool ok, string what)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {what}");
    if (!ok)
        failures++;
}

void CheckQueues()
{
    var ready = new ReadyQueue();
    var failed = new HashSet<ulong>();
    var frame = new byte[24];
    var state = new ReadyQueue.Packet(1, frame, frame.Length, 0, false);
    var reliable = new ReadyQueue.Packet(2, frame, frame.Length, 0, true);
    ready.TryAdd(state);
    ready.TryAdd(reliable);
    ready.Expire(499, failed);
    Check(ready.Count == 2, "an input younger than 500 ms survives");
    ready.Expire(500, failed);
    Check(
        ready.Count == 1 && ready.Peek().Peer == 2 && failed.Count == 0,
        "500 ms drops only stale state"
    );
    ready.Expire(10000, failed);
    Check(
        ready.Count == 0 && failed.SetEquals(new ulong[] { 2 }),
        "10 s in the ready queue requires a reconnect"
    );
    ready.TryAdd(new ReadyQueue.Packet(3, frame, frame.Length, 0, true, stabilized: false));
    failed.Clear();
    ready.TryAdd(state);
    ready.TryAdd(reliable);
    ready.Expire(500, failed);
    Check(
        ready.Count == 2 && failed.Count == 0,
        "vanilla traffic cannot hide expired state behind it"
    );
    ready.Expire(60000, failed);
    Check(
        failed.SetEquals(new ulong[] { 2 }),
        "only the stalled stabilized peer fails on a mixed channel"
    );
    Check(
        ready.Count == 1 && ready.Dequeue().Peer == 3 && !failed.Contains(3),
        "a long game read pause does not disconnect a vanilla peer"
    );
    for (int i = 0; i < 1800; i++)
        ready.TryAdd(state);
    ready.TryAdd(reliable);
    ready.RemovePeer(1);
    Check(
        ready.Count == 1 && ready.Dequeue().Peer == 2 && ready.Bytes == 0,
        "closing one peer removes only its unread packets"
    );
    for (int i = 0; i < QueueLimits.Packets; i++)
        ready.TryAdd(reliable);
    Check(
        ready.Count == QueueLimits.Packets && !ready.TryAdd(reliable),
        "ready queue has a packet cap"
    );
    ready.RemovePeer(2);
    var large = new byte[1024 * 1024];
    var big = new ReadyQueue.Packet(1, large, large.Length, 0, true);
    for (int i = 0; i < QueueLimits.Bytes / large.Length; i++)
        ready.TryAdd(big);
    Check(ready.Bytes == QueueLimits.Bytes && !ready.TryAdd(state), "ready queue has a byte cap");

    var sim = new Simulation(1);
    var endpoint = new Endpoint(sim, 1) { Peer = new Endpoint(sim, 2) };
    var engine = new StabilizerEngine(true, endpoint);
    Session Fresh() => new Session(engine, 2, 1, new StabilizerSettings(), 0);
    foreach (var first in new uint[] { 8, 0 })
    {
        var sync = Fresh();
        var raced = new ReliableReceiver(sync, 2);
        raced.OnCopy(unchecked(first - 1), frame, 0, frame.Length);
        sync.Tick(58000);
        raced.OnCopy(first + 2, frame, 0, frame.Length);
        raced.OnTransport(first, frame, 0, frame.Length);
        raced.Tick(60001);
        Check(!sync.NeedsReconnect && raced.Held == 1, $"sync at {first} drops only older copies");
        sync.Tick(60002);
        raced.OnTransport(first + 1, frame, 0, frame.Length);
        raced.Tick(80000);
        Check(
            !sync.NeedsReconnect && raced.Held == 0 && sync.Stats.ReliableDelivered == 3,
            $"sync at {first} retains future copies without a phantom gap"
        );
    }
    var copies = Fresh();
    for (var i = 0; i < QueueLimits.Packets; i++)
        copies.Schedule(0, 5, frame, frame.Length, 2);
    Check(!copies.Schedule(0, 5, frame, frame.Length, 2), "scheduled duplicates have a packet cap");
    copies.Tick(500);
    Check(
        copies.Stats.CopiesSent == 0 && copies.Schedule(500, 5, frame, frame.Length, 2),
        "a paused sender discards stale duplicates"
    );
    var delayed = Fresh();
    void Original(byte seq, double at)
    {
        var packet = new byte[Wire.ReliableHeader + 24];
        packet[0] = Wire.Magic;
        packet[1] = Wire.Reliable;
        packet[2] = seq;
        packet[Wire.ReliableHeader] = Wire.GamePacketMagic;
        delayed.OnPacket(packet, packet.Length, 2, at);
    }
    Original(0, 0);
    Original(2, 1);
    Original(1, 60001);
    Check(
        delayed.NeedsReconnect && delayed.Stats.ReliableDelivered == 1,
        "a late original cannot release an expired gap between ticks"
    );
    var session = Fresh();
    var receiver = new ReliableReceiver(session, 2);
    receiver.OnTransport(0, frame, 0, frame.Length);
    receiver.OnTransport(2, frame, 0, frame.Length);
    receiver.Tick(0);
    receiver.Tick(59999);
    Check(!session.NeedsReconnect && receiver.Held == 1, "reliable gap can recover before 60 s");
    receiver.Tick(60000);
    Check(session.NeedsReconnect, "60 s reliable gap requires a reconnect");
    session = Fresh();
    receiver = new ReliableReceiver(session, 2);
    receiver.OnTransport(0, frame, 0, frame.Length);
    for (uint i = 2; i < QueueLimits.Packets + 3; i++)
        receiver.OnTransport(i, frame, 0, frame.Length);
    Check(
        session.NeedsReconnect && receiver.Held == QueueLimits.Packets,
        "transport originals cannot bypass the reliable packet cap"
    );
    session = Fresh();
    receiver = new ReliableReceiver(session, 2);
    receiver.OnTransport(0, frame, 0, frame.Length);
    for (uint i = 2; i < 19; i++)
        receiver.OnTransport(i, large, 0, large.Length);
    Check(
        session.NeedsReconnect && receiver.Held == 16,
        "a reliable gap cannot hold more than 16 MiB"
    );

    // SE-3301: a slow transport is still on its way to a packet that has no copy
    session = Fresh();
    receiver = new ReliableReceiver(session, 2);
    receiver.OnTransport(0, frame, 0, frame.Length);
    for (uint i = 1; i < 100; i++)
        receiver.OnCopy(i, frame, 0, frame.Length);
    for (uint i = 101; i < QueueLimits.Packets + 200; i++)
        receiver.OnCopy(i, frame, 0, frame.Length);
    Check(
        !session.NeedsReconnect && receiver.Held == QueueLimits.Packets,
        "copies over the packet cap are dropped while the transport still brings the packets"
    );
    for (uint i = 1; i < 100; i++)
    {
        session.Tick(i * 1000);
        receiver.Tick(i * 1000);
        receiver.OnTransport(i, frame, 0, frame.Length);
    }
    Check(!session.NeedsReconnect, "a gap can outlast 60 s while the transport delivers");
    Check(session.Stats.ResendsAsked < 50, "a gap left to the transport isn't asked for again");
    receiver.OnTransport(100, large, 0, large.Length);
    Check(
        !session.NeedsReconnect && receiver.Held == 0,
        "the packet in turn is taken with the queue full"
    );

    // SE-3301: packets that waited behind a gap for over 10 s, then got released
    var unread = new ReadyQueueTransport();
    session = new Session(new StabilizerEngine(false, unread), 2, 1, new StabilizerSettings(), 0);
    void Released(byte seq, double at)
    {
        var packet = new byte[Wire.ReliableHeader + 24];
        packet[0] = Wire.Magic;
        packet[1] = Wire.Reliable;
        packet[2] = seq;
        packet[Wire.ReliableHeader] = Wire.GamePacketMagic;
        session.OnPacket(packet, packet.Length, 2, at);
        unread.Ready.Expire(at, unread.Failed);
    }
    Released(0, 0);
    unread.Ready.Dequeue();
    Released(2, 1);
    Released(1, 20000);
    Check(
        unread.Failed.Count == 0 && unread.Ready.Count == 2,
        "packets held behind a 20 s gap can still be read once it closes"
    );
    unread.Ready.Expire(29999, unread.Failed);
    Check(unread.Failed.Count == 0, "the game has 10 s to read them from their release");
    unread.Ready.Expire(30000, unread.Failed);
    Check(unread.Failed.Contains(2), "released packets unread for 10 s require a reconnect");
}

if (args.Length == 0)
{
    CheckQueues();
    var load = WorldLoad.Run(new StabilizerSettings { Reliable = FeatureMode.On }, 100, 1);
    Check(load.Closed == null && load.Read == load.Total, $"a world load over a slow link: {load}");
    var plain = WorldLoad.Run(null, 50, 1);
    load = WorldLoad.Run(new StabilizerSettings(), 50, 1);
    Check(
        load.Closed == null && load.Read == load.Total && load.EndMs < plain.EndMs * 1.1,
        $"a slower link does as well as without the plugin: {load} (without: {plain})"
    );
}

// SE-3301: a player's setups on a long lossy link, per rate of the transport
if (args.Length > 0 && args[0] == "load")
{
    foreach (var rate in new double[] { 50, 100, 200, 400, 1000 })
    foreach (
        var (name, setup) in new (string, StabilizerSettings)[]
        {
            ("no plugin", null),
            ("auto", new StabilizerSettings()),
            (
                "on, no duplicates",
                new StabilizerSettings
                {
                    Fec = FeatureMode.On,
                    Reliable = FeatureMode.On,
                    Duplicate = FeatureMode.Off,
                }
            ),
            ("no racing", new StabilizerSettings { Reliable = FeatureMode.Off }),
        }
    )
        Console.WriteLine($"{rate, 5} KB/s  {name, -18} {WorldLoad.Run(setup, rate, 1)}");
    return 0;
}

if (args.Length > 0 && args[0] == "udp")
    return UdpHarness.Run(args);

// Prints the delay estimates of a jittery link every 2 seconds
if (args.Length > 0 && args[0] == "trace")
{
    var sim = new Simulation(1);
    var c = new Endpoint(sim, 1)
    {
        Out = new LinkModel { BaseMs = 30, JitterMs = 20 },
    };
    var sv = new Endpoint(sim, 100)
    {
        Out = new LinkModel { BaseMs = 30, JitterMs = 20 },
    };
    c.Peer = sv;
    sv.Peer = c;
    c.Engine = new StabilizerEngine(false, c) { ServerPeer = 100 };
    sv.Engine = new StabilizerEngine(true, sv);
    var nf = 0.0;
    var nextPrint = 0.0;
    var rnd = new Random(5);
    sim.RunUntil(
        60_000,
        2,
        () =>
        {
            if (sim.Now >= nf)
            {
                nf += 1000.0 / 60;
                for (var i = 0; i < 3; i++)
                    sv.GameSend(300 + rnd.Next(800), false);
                c.GameSend(100, false);
            }
            if (sim.Now < 1)
            {
                sv.GameSend(100, true);
            }
            c.Engine.Tick(sim.Now);
            sv.Engine.Tick(sim.Now);
            if (sim.Now >= nextPrint && c.Engine.GetSession(100) is { } ss)
            {
                nextPrint += 2000;
                var recent = c
                    .Received.Where(x => x.ReceiveTime > sim.Now - 2000)
                    .Select(x => x.ReceiveTime - x.SendTime)
                    .ToList();
                Console.WriteLine(
                    $"t {sim.Now / 1000, 4:F0}s base {ss.Delay.Base, 7:F1} raw {ss.Delay.RawP99, 6:F1} p99 {ss.Delay.P99, 6:F1} D {ss.PlayoutDelay, 6:F1} jit {ss.JitterOn} loss {ss.Loss.Loss * 100:F2} fec {sv.Engine.GetSession(1)?.FecOn} lat {(recent.Count > 0 ? recent.Average() : 0), 6:F1} min {(recent.Count > 0 ? recent.Min() : 0), 6:F1} max {(recent.Count > 0 ? recent.Max() : 0), 6:F1}"
                );
            }
        }
    );
    return 0;
}

if (args.Length > 0 && args[0] == "kalman")
{
    KalmanSweep();
    return 0;
}

TestReedSolomon();
TestPolicy();
TestSettings();
TestScenarios();
KalmanSweep();

Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
return failures;

void TestReedSolomon()
{
    var r = new Random(7);
    var ok = true;
    var rejected = true;
    for (var round = 0; round < 2000; round++)
    {
        var n = r.Next(1, 49);
        var m = r.Next(1, 17);
        var len = r.Next(1, 1300);
        var data = new byte[n][];
        for (var i = 0; i < n; i++)
        {
            data[i] = new byte[len];
            r.NextBytes(data[i]);
        }

        var parity = new byte[m][];
        for (var j = 0; j < m; j++)
        {
            parity[j] = new byte[len];
            ReedSolomon.Encode(data, n, len, parity[j], 0, j);
        }

        // Erase up to m shards in total, any mix of data and parity
        var erase = r.Next(0, m + 1);
        var received = (byte[][])data.Clone();
        var receivedParity = (byte[][])parity.Clone();
        foreach (var k in Enumerable.Range(0, n + m).OrderBy(_ => r.Next()).Take(erase))
        {
            if (k < n)
                received[k] = null;
            else
                receivedParity[k - n] = null;
        }

        if (!ReedSolomon.Reconstruct(received, n, receivedParity, m, len))
        {
            ok = false;
            continue;
        }

        for (var i = 0; i < n; i++)
            ok &= received[i].AsSpan().SequenceEqual(data[i]);

        // One erasure more than the parity count can't be rebuilt
        var tooMany = (byte[][])data.Clone();
        for (var i = 0; i < Math.Min(n, m + 1); i++)
            tooMany[i] = null;
        if (Math.Min(n, m + 1) == m + 1)
            rejected &= !ReedSolomon.Reconstruct(tooMany, n, parity, m, len);
    }

    Check(ok, "Reed-Solomon rebuilds any n of n + m shards (2000 random groups)");
    Check(rejected, "Reed-Solomon refuses more erasures than parity shards");
}

void TestPolicy()
{
    Check(Policy.ParityCount(10, 0, 0.005, 10) == 0, "no parity without loss");
    var m = Policy.ParityCount(10, 0.05, 0.005, 10);
    Check(
        m >= 1 && Policy.ResidualLoss(10, m, 0.05) <= 0.005,
        $"5% loss on 10 packets needs {m} parity for 0.5%"
    );
    var m20 = Policy.ParityCount(10, 0.2, 0.005, 10);
    Check(m20 > m, $"20% loss needs more parity ({m20})");
    Check(
        Policy.CopyCount(0.6, 0.005, 3) == 3 && Policy.CopyCount(0.5, 0.5, 4) == 2,
        "copy count follows the loss and the limit"
    );
}

void TestSettings()
{
    var s = new StabilizerSettings
    {
        Jitter = FeatureMode.On,
        Fec = FeatureMode.Off,
        MaxDelayMs = 321,
        TargetLossPercent = 0.25f,
        MaxCopies = 4,
        KalmanRatio = 7.1f,
    };
    var buffer = new byte[64];
    s.Write(buffer, 3);
    var t = StabilizerSettings.Read(buffer, 3);
    Check(
        t.Jitter == FeatureMode.On
            && t.Fec == FeatureMode.Off
            && t.MaxDelayMs == 321
            && Math.Abs(t.TargetLossPercent - 0.25f) < 1e-4
            && t.MaxCopies == 4
            && Math.Abs(t.KalmanRatio - 7.1f) < 1e-3,
        "settings survive the Hello"
    );

    t.Clamp(
        new ServerLimits
        {
            MaxCopies = 2,
            AllowFec = false,
            MaxDelayMs = 100,
        }
    );
    Check(
        t.MaxCopies == 2 && t.MaxDelayMs == 100 && t.Fec == FeatureMode.Off,
        "server limits clamp the settings"
    );
}

Result Run(
    LinkModel up,
    LinkModel down,
    bool clientPlugin,
    bool serverPlugin,
    StabilizerSettings settings = null,
    double seconds = 60,
    int seed = 1,
    Action<Endpoint, Endpoint> setup = null,
    double reliableHz = 2
)
{
    var sim = new Simulation(seed);
    var client = new Endpoint(sim, 1) { Out = up };
    var server = new Endpoint(sim, 100) { Out = down };
    client.Peer = server;
    server.Peer = client;
    if (clientPlugin)
        client.Engine = new StabilizerEngine(false, client)
        {
            ServerPeer = server.Id,
            Settings = settings ?? new StabilizerSettings(),
        };
    if (serverPlugin)
        server.Engine = new StabilizerEngine(true, server);
    setup?.Invoke(client, server);

    // Game traffic: the client sends its state at 60 Hz, the server sends three
    // state packets per tick and a reliable event twice a second
    var nextFrame = 0.0;
    var nextEvent = 0.0;
    var r = new Random(seed + 1000);
    sim.RunUntil(
        seconds * 1000,
        2,
        () =>
        {
            var now = sim.Now;
            if (now >= nextFrame)
            {
                nextFrame += 1000.0 / 60;
                client.GameSend(100 + r.Next(60), false);
                for (var i = 0; i < 3; i++)
                    server.GameSend(300 + r.Next(800), false);
            }

            if (now >= nextEvent)
            {
                nextEvent += 1000 / reliableHz;
                server.GameSend(server.ReliableSize?.Invoke(server.ReliableSentCount) ?? 200, true);
                client.GameSend(60, true);
            }

            client.Engine?.Tick(now);
            server.Engine?.Tick(now);
        }
    );

    var from = 10_000;
    var to = seconds * 1000 - 3000;
    return new Result
    {
        Up = Quality.Measure(server, from, to),
        Down = Quality.Measure(client, from, to),
        Client = client,
        Server = server,
    };
}

void TestScenarios()
{
    var scenarios = new (string Name, Func<LinkModel> Link, Func<Result, Result, string> Verdict)[]
    {
        (
            "perfect",
            () => new LinkModel { BaseMs = 20 },
            (b, s) =>
                s.Down.Delivered == 1
                && s.Up.Delivered == 1
                && s.Down.P99 < b.Down.P99 + 3
                && s.Server.Engine.GetSession(1).Stats.ParitySent == 0
                    ? null
                    : "expected full delivery, no added latency and no parity"
        ),
        (
            "jitter 20 ms",
            () => new LinkModel { BaseMs = 30, JitterMs = 20 },
            (b, s) =>
                s.Down.Jitter < b.Down.Jitter * 0.35
                && s.Down.Delivered > 0.98
                && s.Down.OutOfOrder == 0
                    ? null
                    : "expected the latency spread to drop below 35% of the baseline's"
        ),
        (
            "loss 5%",
            () =>
                new LinkModel
                {
                    BaseMs = 30,
                    JitterMs = 3,
                    Loss = 0.05,
                },
            (b, s) =>
                s.Down.Delivered > 0.993 && s.Up.Delivered > 0.993 && b.Down.Delivered < 0.96
                    ? null
                    : "expected FEC to deliver over 99.3% both ways"
        ),
        (
            "loss 20%",
            () =>
                new LinkModel
                {
                    BaseMs = 30,
                    JitterMs = 3,
                    Loss = 0.2,
                },
            (b, s) =>
                s.Down.Delivered > 0.99 && s.Up.Delivered > 0.97
                    ? null
                    : "expected FEC to deliver over 99% down and 97% up"
        ),
        (
            "burst loss 5%",
            () =>
                new LinkModel
                {
                    BaseMs = 30,
                    JitterMs = 3,
                    Loss = 0.05,
                    BurstLength = 3,
                },
            (b, s) =>
                s.Down.Delivered > b.Down.Delivered + 0.02 && s.Up.Delivered > b.Up.Delivered + 0.01
                    ? null
                    : "expected FEC to recover 2% of the packets down and 1% up"
        ),
        (
            "loss 60%",
            () =>
                new LinkModel
                {
                    BaseMs = 30,
                    JitterMs = 3,
                    Loss = 0.6,
                },
            (b, s) =>
                s.Down.Delivered > 0.7
                && s.Down.Delivered > b.Down.Delivered + 0.25
                && s.Server.Engine.GetSession(1).Stats.CopiesSent > 0
                    ? null
                    : "expected duplicates to more than double the delivery"
        ),
        (
            "reorder + dup",
            () =>
                new LinkModel
                {
                    BaseMs = 10,
                    JitterMs = 15,
                    Duplicate = 0.1,
                },
            (b, s) =>
                s.Down.OutOfOrder == 0
                && s.Down.Duplicates == 0
                && s.Up.OutOfOrder == 0
                && s.Up.Duplicates == 0
                && b.Down.OutOfOrder > 0
                    ? null
                    : "expected no reordered or duplicate packets"
        ),
        (
            "spikes",
            () =>
                new LinkModel
                {
                    BaseMs = 40,
                    JitterMs = 2,
                    SpikeChance = 0.02,
                    SpikeMs = 150,
                },
            (b, s) =>
                s.Down.Delivered > 0.97 && s.Down.OutOfOrder == 0
                    ? null
                    : "expected rare delay spikes to cost at most 3% as late packets"
        ),
    };

    Console.WriteLine();
    // The mechanisms at full strength: the jitter buffer on Auto and reordering
    // waiting until the late limit, as 1.0.0 did. The defaults are tested below.
    var mechanisms = new StabilizerSettings { Jitter = FeatureMode.Auto, MaxHoldMs = -1 };
    Console.WriteLine("Simulated link, server to client (down) and client to server (up):");
    foreach (var (name, link, verdict) in scenarios)
    {
        var baseline = Run(link(), link(), false, false);
        var stabilized = Run(link(), link(), true, true, mechanisms);
        var session = stabilized.Client.Engine.GetSession(100);
        Console.WriteLine($"  {name}");
        Console.WriteLine($"    down without: {baseline.Down}");
        Console.WriteLine($"    down with:    {stabilized.Down}");
        Console.WriteLine($"    up without:   {baseline.Up}");
        Console.WriteLine($"    up with:      {stabilized.Up}");
        var overhead = (double)stabilized.Server.BytesOnWire / baseline.Server.BytesOnWire - 1;
        Console.WriteLine(
            $"    client sees: p99 {session.Delay.P99:F1} ms, loss {session.Loss.Loss * 100:F1}%, jitter buffer {session.JitterOn}, "
                + $"server FEC/dup: {stabilized.Server.Engine.GetSession(1).FecOn}/{stabilized.Server.Engine.GetSession(1).DuplicateOn}, "
                + $"downlink bytes +{overhead * 100:F0}%"
        );

        var failure = session.Confirmed
            ? verdict(baseline, stabilized)
            : "the session was not confirmed";
        Check(failure == null, $"{name}: {failure ?? "ok"}");
    }

    // The defaults never add more latency than the hold limit, and the game gets
    // at least as many packets in order as without the plugin. A packet that
    // comes later than the hold allows is dropped: the game would see it out of
    // order, and the late state packets made the character jump in game tests.
    Console.WriteLine("Defaults, compared with no plugin:");
    foreach (var (name, link, _) in scenarios)
    {
        var baseline = Run(link(), link(), false, false);
        var stabilized = Run(link(), link(), true, true);
        var hold = new StabilizerSettings().MaxHoldMs;
        string Compare(Quality b, Quality q) =>
            q.P50 <= b.P50 + hold
            && q.P99 <= b.P99 + hold + 5
            && q.Delivered >= InOrder(b) - 0.01
            && q.OutOfOrder == 0
                ? null
                : $"p50 {b.P50:F0} -> {q.P50:F0}, p99 {b.P99:F0} -> {q.P99:F0} ms, delivered in order {InOrder(b):P1} -> {q.Delivered:P1}, out of order {q.OutOfOrder}";
        double InOrder(Quality b) => b.Sent == 0 ? 0 : (double)(b.Unique - b.OutOfOrder) / b.Sent;
        var failure =
            Compare(baseline.Down, stabilized.Down) ?? Compare(baseline.Up, stabilized.Up);
        Check(
            failure == null,
            $"defaults, {name}: "
                + (
                    failure
                    ?? $"down p99 {baseline.Down.P99:F0} -> {stabilized.Down.P99:F0} ms, in order {InOrder(baseline.Down):P1} -> {stabilized.Down.Delivered:P1}; "
                        + $"up in order {InOrder(baseline.Up):P1} -> {stabilized.Up.Delivered:P1}"
                )
        );
    }

    // A server without the plugin: the client keeps sending plain packets
    var stock = Run(
        new LinkModel { BaseMs = 20, Loss = 0.05 },
        new LinkModel { BaseMs = 20, Loss = 0.05 },
        true,
        false
    );
    var plain = stock.Client.Engine.GetSession(100);
    Check(
        plain is { Confirmed: false } && stock.Client.WrappedSent == 0 && stock.Up.Delivered > 0.9,
        "a server without the plugin gets only plain game packets"
    );

    // A client without the plugin: the server sends plain packets
    var oldClient = Run(new LinkModel { BaseMs = 20 }, new LinkModel { BaseMs = 20 }, false, true);
    Check(
        oldClient.Server.WrappedSent == 0 && oldClient.Down.Delivered == 1,
        "a client without the plugin gets only plain game packets"
    );

    // The client stops reading for 3 seconds (the game loads the world): the
    // packets that waited must not count as network delay or loss
    var stall = Run(
        new LinkModel { BaseMs = 20, JitterMs = 2 },
        new LinkModel { BaseMs = 20, JitterMs = 2 },
        true,
        true,
        seconds: 12,
        setup: (c, _) => c.StartStall(5_000, 8_000)
    );
    var stalled = stall.Client.Engine.GetSession(100);
    var stallServer = stall.Server.Engine.GetSession(1);
    Check(
        stalled.Delay.P99 < 30 && stalled.Loss.Loss < 0.01 && stallServer.Stats.CopiesSent == 0,
        $"a pause in reading is not measured as delay or loss (p99 {stalled.Delay.P99:F1} ms, "
            + $"loss {stalled.Loss.Loss * 100:F1}%, copies {stallServer.Stats.CopiesSent})"
    );

    // The client process freezes for 8 seconds and the packets sent meanwhile are
    // lost locally: that is not network loss, so no parity or copies follow
    var freeze = Run(
        new LinkModel { BaseMs = 20, JitterMs = 2 },
        new LinkModel { BaseMs = 20, JitterMs = 2 },
        true,
        true,
        seconds: 14,
        setup: (c, _) => c.StartStall(5_000, 13_000, drop: true)
    );
    var frozen = freeze.Client.Engine.GetSession(100);
    var freezeServer = freeze.Server.Engine.GetSession(1);
    Check(
        frozen.Loss.Loss < 0.01
            && freezeServer.Stats.ParitySent == 0
            && frozen.Stats.LostInPause > 0,
        $"packets lost while the receiver was frozen are not network loss (loss {frozen.Loss.Loss * 100:F1}%, "
            + $"lost in pause {frozen.Stats.LostInPause}, parity {freezeServer.Stats.ParitySent})"
    );

    // One report of total loss (a stall at the receiver) must not switch to
    // duplicates, a loss that lasts must
    {
        var sim = new Simulation(1);
        var serverEnd = new Endpoint(sim, 100);
        serverEnd.Peer = new Endpoint(sim, 1);
        var engine = new StabilizerEngine(true, serverEnd);
        var hello = new byte[Wire.HelloLength];
        hello[0] = Wire.Magic;
        hello[1] = Wire.Hello;
        hello[2] = Wire.Version;
        hello[3] = 1;
        new StabilizerSettings().Write(hello, 7);
        engine.OnPacket(1, hello, hello.Length, 2, 0);
        var session = engine.GetSession(1);

        byte[] Report(int loss) =>
            new byte[] { Wire.Magic, Wire.Report, (byte)loss, (byte)(loss >> 8), 10, 0, 0, 0, 0 };

        var brief = false;
        for (var t = 0; t < 4000; t += 250)
        {
            session.OnPacket(Report(t < 500 ? 65535 : 0), Wire.ReportLength, 2, t);
            engine.Tick(t);
            brief |= session.DuplicateOn;
        }

        var sustained = false;
        for (var t = 4000; t < 8000; t += 250)
        {
            session.OnPacket(Report(65535), Wire.ReportLength, 2, t);
            engine.Tick(t);
            sustained |= session.DuplicateOn;
        }

        Check(!brief && sustained, "duplicates start only on a lasting high loss");
    }

    // Probes: the reliable one waits for retransmissions, the unreliable one doesn't
    {
        Endpoint probeClient = null;
        var lossy = new LinkModel
        {
            BaseMs = 30,
            JitterMs = 5,
            Loss = 0.2,
        };
        Run(
            lossy,
            lossy,
            true,
            true,
            new StabilizerSettings { Reliable = FeatureMode.Off },
            seconds: 30,
            setup: (c, s) =>
            {
                probeClient = c;
                c.Engine.ProbeIntervalMs = 100;
                s.Engine.ProbeIntervalMs = 100;
            }
        );
        var probes = probeClient.Engine.GetSession(100).Probes;
        var reliableP99 = probes.Extra(true, 0.99);
        var unreliableP99 = probes.Extra(false, 0.99);
        Check(
            probes.ReliableCount > 250 && reliableP99 > 100 && unreliableP99 < 30,
            $"probes measure the reliable retransmission delay at 20% loss: {probes.Describe()}"
        );
        Check(
            probeClient.Engine.DescribeSends(30_000).Contains("reliable ch2"),
            "the game's sends are counted by reliability and channel"
        );
    }

    // Racing reliable packets: every one reaches the game once and in order, and
    // much sooner than through the transport alone
    {
        var lossy = new LinkModel
        {
            BaseMs = 30,
            JitterMs = 5,
            Loss = 0.2,
        };
        Result Racing(FeatureMode mode) =>
            Run(
                lossy,
                lossy,
                true,
                true,
                new StabilizerSettings { Reliable = mode },
                seconds: 30,
                reliableHz: 90,
                // Every tenth packet of the server is larger than a datagram
                setup: (_, server) => server.ReliableSize = n => n % 10 == 0 ? 20_000 : 200
            );
        // After the first 10 s, like the other scenarios: the numbering of a new
        // link starts only with the transport's first raced packet
        double P99(List<(double Sent, double Delay)> d)
        {
            var late = d.Where(x => x.Sent > 10_000).Select(x => x.Delay).OrderBy(x => x).ToList();
            return late[(int)(late.Count * 0.99)];
        }
        var raced = Racing(FeatureMode.Auto);
        var unraced = Racing(FeatureMode.Off);
        var rc = raced.Client;
        var rs = raced.Server;
        var stats = rc.Engine.GetSession(100).Stats;
        Check(
            rc.ReliableOutOfOrder == 0
                && rs.ReliableOutOfOrder == 0
                && rc.ReliableDelays.Count >= rs.ReliableSentCount - 200
                && rs.ReliableDelays.Count >= rc.ReliableSentCount - 200,
            $"raced reliable packets arrive once and in order: down {rc.ReliableDelays.Count}/{rs.ReliableSentCount}, "
                + $"up {rs.ReliableDelays.Count}/{rc.ReliableSentCount}, out of order {rc.ReliableOutOfOrder}/{rs.ReliableOutOfOrder}"
        );
        Check(
            unraced.Client.ReliableOutOfOrder == 0 && unraced.Server.ReliableOutOfOrder == 0,
            "reliable packets stay in order with racing off"
        );
        var racedUp = P99(rs.ReliableDelays);
        var plainUp = P99(unraced.Server.ReliableDelays);
        Check(
            racedUp < plainUp / 2
                && P99(rc.ReliableDelays) < P99(unraced.Client.ReliableDelays) / 2,
            $"racing cuts the reliable p99 at 20% loss: up {plainUp:F0} -> {racedUp:F0} ms, "
                + $"down {P99(unraced.Client.ReliableDelays):F0} -> {P99(rc.ReliableDelays):F0} ms; "
                + $"client delivered {stats.ReliableDelivered}, raced {stats.ReliableRaced}, duplicates {stats.ReliableDuplicates}"
        );
    }

    // A numbered packet that never reaches the receiver must not hold back the
    // rest for good: the game once read the bare transport for seconds while it
    // loaded the world, and every packet behind the lost ones waited forever
    {
        uint? lostSmall = null,
            lostMedium = null,
            lostLarge = null;
        var result = Run(
            new LinkModel { BaseMs = 20 },
            new LinkModel { BaseMs = 20 },
            true,
            true,
            seconds: 30,
            reliableHz: 20,
            setup: (client, server) =>
            {
                // Above the size raced in fragments: only the transport carries it
                server.ReliableSize = n =>
                    n % 25 == 0 ? 100_000
                    : n % 25 == 5 ? 5000
                    : 200;
                server.LoseReliable = (data, length) =>
                {
                    if (data[0] != Wire.Magic || data[1] != Wire.Reliable)
                        return false;
                    var seq = new Reader(data, 2).UInt();
                    if (seq < 100)
                        return false;
                    if (lostLarge == null && length > 70_000)
                        lostLarge = seq;
                    else if (lostMedium == null && length > 1200 && length < 70_000)
                        lostMedium = seq;
                    else if (lostSmall == null && length <= 1200)
                        lostSmall = seq;
                    else
                        return false;
                    return true;
                };
            }
        );
        var c = result.Client;
        var stats = c.Engine.GetSession(100).Stats;
        var worst = c.ReliableDelays.Max(x => x.Delay);
        Check(
            lostSmall != null
                && lostMedium != null
                && lostLarge != null
                && c.ReliableOutOfOrder == 0
                && c.ReliableDelays.Count >= result.Server.ReliableSentCount - 5
                && worst < 6000,
            $"lost numbered packets are sent again: small #{lostSmall}, fragmented #{lostMedium}, large #{lostLarge}, "
                + $"delivered {c.ReliableDelays.Count}/{result.Server.ReliableSentCount}, out of order {c.ReliableOutOfOrder}, "
                + $"worst delay {worst:F0} ms, resends asked {stats.ResendsAsked}"
        );
    }

    // Peers of 1.0.0 know nothing of racing: their Hello has 0 in its place, and
    // their HelloAck ends before the flags
    {
        var end = new Endpoint(new Simulation(1), 100)
        {
            Peer = new Endpoint(new Simulation(1), 1),
        };
        var server = new StabilizerEngine(true, end);
        var hello = new byte[Wire.HelloLength];
        hello[0] = Wire.Magic;
        hello[1] = Wire.Hello;
        hello[2] = Wire.Version;
        hello[3] = 1;
        new StabilizerSettings().Write(hello, 7);
        hello[7 + StabilizerSettings.SerializedLength - 2] = 0;
        server.OnPacket(1, hello, hello.Length, 2, 0);
        var legacyClient = server.GetSession(1);
        Check(
            !legacyClient.ReliableWrap
                && !server.TrySend(1, new byte[] { Wire.GamePacketMagic, 1 }, 2, false, 2, 0),
            "a 1.0.0 client's reliable packets are not raced"
        );

        var client = new StabilizerEngine(false, new Endpoint(new Simulation(1), 1))
        {
            ServerPeer = 5,
        };
        client.OnGamePacket(5, 0);
        var session = client.GetSession(5);
        var ack = new byte[Wire.HelloAckLength];
        ack[0] = Wire.Magic;
        ack[1] = Wire.HelloAck;
        ack[2] = Wire.Version;
        new Writer(ack, 3).UInt(session.Nonce);
        client.OnPacket(5, ack, ack.Length, 2, 0);
        Check(
            session.Confirmed
                && !session.ReliableWrap
                && !client.TrySend(5, new byte[] { Wire.GamePacketMagic, 1 }, 2, false, 2, 0),
            "with a 1.0.0 server reliable packets are not raced"
        );
    }

    // A player who joined a server and then hosts a game: the client plugin takes
    // the server's role, which closes the old session and answers Hellos
    {
        var end = new Endpoint(new Simulation(1), 1) { Peer = new Endpoint(new Simulation(1), 7) };
        var engine = new StabilizerEngine(false, end) { ServerPeer = 5 };
        var closed = 0;
        engine.SessionClosed += _ => closed++;
        engine.OnGamePacket(5, 0);
        var joined = engine.GetSession(5) != null;
        engine.ServerPeer = 0;
        engine.SetRole(true);
        var hello = new byte[Wire.HelloLength];
        hello[0] = Wire.Magic;
        hello[1] = Wire.Hello;
        hello[2] = Wire.Version;
        hello[3] = 1;
        new StabilizerSettings().Write(hello, 7);
        engine.OnPacket(7, hello, hello.Length, 2, 0);
        var hosted = engine.GetSession(7) is { Active: true };
        engine.OnGamePacket(9, 0);
        var noOffer = engine.GetSession(9) == null;
        engine.SetRole(false);
        Check(
            joined && closed == 2 && hosted && noOffer && !engine.Sessions.Any(),
            "switching between joining and hosting closes the other role's sessions, the host answers Hellos"
        );
    }

    // The profile of the last connection is applied before the first measurement
    var profiled = new StabilizerEngine(false, new Endpoint(new Simulation(1), 1))
    {
        ServerPeer = 5,
        Settings = new StabilizerSettings { Jitter = FeatureMode.Auto },
        Profile = new NetworkProfile
        {
            ServerHasPlugin = true,
            ReceiveP99 = 80,
            SendLoss = 0.1,
        },
    };
    profiled.OnGamePacket(5, 0);
    var seeded = profiled.GetSession(5);
    Check(
        seeded.JitterOn && seeded.FecOn && Math.Abs(seeded.PlayoutDelay - 80) < 1e-6,
        "a stored profile applies at once"
    );
}

// Late packets and latency spread of the jitter buffer per Kalman filter ratio,
// on a steady link and on one whose jitter steps up and down
void KalmanSweep()
{
    var links = new (string Name, Func<LinkModel> Link)[]
    {
        ("steady 20 ms jitter", () => new LinkModel { BaseMs = 30, JitterMs = 20 }),
        (
            "jitter steps 5 -> 40 -> 10 ms",
            () =>
                new LinkModel
                {
                    BaseMs = 30,
                    JitterSteps = new List<(double, double)> { (0, 5), (25_000, 40), (40_000, 10) },
                }
        ),
    };

    foreach (var (name, link) in links)
    {
        Console.WriteLine();
        Console.WriteLine($"Kalman ratio sweep, {name}, 5 seeds of 60 s, downlink:");
        foreach (var ratio in new[] { 1f, 7.07f, 20f, 50f, 200f, 1000f })
        {
            var settings = new StabilizerSettings { KalmanRatio = ratio, Jitter = FeatureMode.On };
            var lost = 0.0;
            var p50 = 0.0;
            var sd = 0.0;
            const int seeds = 5;
            for (var seed = 1; seed <= seeds; seed++)
            {
                var res = Run(link(), link(), true, true, settings, 60, seed);
                lost += (1 - res.Down.Delivered) / seeds;
                p50 += res.Down.P50 / seeds;
                sd += res.Down.StdDev / seeds;
            }

            Console.WriteLine(
                $"  r/q {ratio, 7:F2}: late or lost {lost * 100:F2}%, latency p50 {p50:F1} ms, sd {sd:F1} ms"
            );
        }
    }
}

class Result
{
    public Quality Up;
    public Quality Down;
    public Endpoint Client;
    public Endpoint Server;
}
