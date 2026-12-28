using System;
using System.Collections.Generic;
using Shared.Network;
using Shared.Stabilizer;

namespace StabilizerTests;

// SE-3301: the server sends a world load, many small reliable packets with a few
// too large to race among them. The transport sends its reliable packets in order
// at a limited rate, the racing copies overtake them. The client reads through
// the ready queue, as the game does.
internal class WorldLoad
{
    private const int Small = 2500;
    private const int SmallBytes = 1000;
    private const int Large = 7;
    private const int LargeBytes = 150_000;
    private const double LoadMs = 10_000;

    public string Closed;
    public double EndMs;
    public int Read;
    public int Total;
    public double LongestWaitMs;

    private class Side : IStabilizerTransport, ITimedDelivery
    {
        public Simulation Sim;
        public LinkModel Out;
        public double ReliableBytesPerMs;
        public StabilizerEngine Engine;
        public Side Other;
        public readonly ReadyQueue Ready = new ReadyQueue();
        public readonly HashSet<ulong> Failed = new HashSet<ulong>();
        private double reliableFree;
        private double lastReliable;

        public void Send(ulong peer, byte[] data, int length, bool reliable, int channel)
        {
            var copy = new byte[length];
            Array.Copy(data, copy, length);
            double at;
            if (reliable)
            {
                reliableFree = Math.Max(reliableFree, Sim.Now) + length / ReliableBytesPerMs;
                at = reliableFree + Out.Delay(Sim.Random, Sim.Now);
                if (Out.Drop(Sim.Random))
                    at += 2 * Out.BaseMs + 50;
                at = lastReliable = Math.Max(lastReliable, at);
            }
            else if (Out.Drop(Sim.Random))
                return;
            else
                at = Sim.Now + Out.Delay(Sim.Random, Sim.Now);
            Sim.At(at, () => Other.Receive(copy, channel));
        }

        private void Receive(byte[] data, int channel)
        {
            if (data[0] == Wire.Magic)
                Engine.OnPacket(1, data, data.Length, channel, Sim.Now);
            else
            {
                Engine.OnGamePacket(1, Sim.Now);
                Deliver(1, data, data.Length, channel, true, Sim.Now);
            }
            Ready.Expire(Sim.Now, Failed);
        }

        public void Deliver(ulong peer, byte[] data, int length, int channel) =>
            throw new NotSupportedException();

        public void Deliver(ulong p, byte[] data, int length, int channel, bool rel, double arrival)
        {
            var copy = new byte[length];
            Array.Copy(data, copy, length);
            if (!Ready.TryAdd(new ReadyQueue.Packet(p, copy, length, arrival, rel)) && rel)
                Failed.Add(p);
        }
    }

    // settings null: without the plugin
    public static WorldLoad Run(StabilizerSettings settings, double reliableKBps, int seed)
    {
        var sim = new Simulation(seed);
        // China to the US host: 250 ms, 50 ms of jitter, 3% loss in short bursts
        LinkModel Link() =>
            new LinkModel
            {
                BaseMs = 125,
                JitterMs = 25,
                Loss = 0.03,
                BurstLength = 3,
            };
        Side NewSide() =>
            new Side
            {
                Sim = sim,
                Out = Link(),
                ReliableBytesPerMs = reliableKBps,
            };
        var client = NewSide();
        var server = NewSide();
        client.Other = server;
        server.Other = client;
        server.Engine = new StabilizerEngine(true, server);
        client.Engine = new StabilizerEngine(false, client)
        {
            ServerPeer = settings == null ? 0UL : 1UL,
            Settings = settings ?? new StabilizerSettings(),
        };

        var load = new WorldLoad { Total = Small + Large };
        void Send(int size)
        {
            var packet = new byte[size];
            packet[0] = Wire.GamePacketMagic;
            BitConverter.GetBytes(sim.Now).CopyTo(packet, 8);
            if (!server.Engine.TrySend(1, packet, size, false, 2, sim.Now))
                server.Send(1, packet, size, true, 2);
        }
        // One packet before the load starts the link
        sim.At(1, () => server.Send(1, new byte[] { Wire.GamePacketMagic, 0 }, 2, true, 2));
        for (var i = 0; i < Small; i++)
        {
            var large = i % (Small / Large) == Small / Large / 2 && i / (Small / Large) < Large;
            sim.At(
                5000 + i * LoadMs / Small,
                () =>
                {
                    if (large)
                        Send(LargeBytes);
                    Send(SmallBytes);
                }
            );
        }
        // The game's state updates, the loss is measured on them
        for (var t = 1000.0; t < 120_000; t += 1000.0 / 60)
            sim.At(
                t,
                () =>
                {
                    var state = new byte[19];
                    state[0] = Wire.GamePacketMagic;
                    server.Engine.TrySend(1, state, state.Length, true, 2, sim.Now);
                }
            );
        sim.RunUntil(
            120_000,
            8,
            () =>
            {
                if (load.Closed != null || load.Read == load.Total)
                    return;
                client.Engine.Tick(sim.Now);
                server.Engine.Tick(sim.Now);
                client.Ready.Expire(sim.Now, client.Failed);
                var session = client.Engine.GetSession(1);
                if (session?.NeedsReconnect == true)
                    load.Closed = "the gap's limits";
                else if (client.Failed.Count > 0)
                    load.Closed = "the ready queue's limits";
                while (load.Closed == null && client.Ready.Count > 0)
                {
                    var packet = client.Ready.Dequeue();
                    if (packet.Length < 20)
                        continue;
                    load.Read++;
                    load.LongestWaitMs = Math.Max(
                        load.LongestWaitMs,
                        sim.Now - BitConverter.ToDouble(packet.Data, 8)
                    );
                }
                load.EndMs = sim.Now - 5000;
            }
        );
        return load;
    }

    public override string ToString() =>
        Closed != null
            ? $"CLOSED by {Closed} after {EndMs / 1000:F1} s, {Read} of {Total} read"
            : $"loaded in {EndMs / 1000:F1} s, {Read} of {Total} read, longest wait {LongestWaitMs / 1000:F1} s";
}
