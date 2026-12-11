using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Shared.Stabilizer;

namespace StabilizerTests;

// The same game traffic as the simulation, but over real UDP sockets on the
// loopback interface, so the kernel's netem can shape it. Both ends run in this
// process on one clock, so the latency of every packet is measured exactly.
//
//   dotnet StabilizerTests.dll udp <seconds> <plain|stabilized> <label>
//
// Prints one RESULT line for scripts to compare.
public static class UdpHarness
{
    private class UdpEndpoint : IStabilizerTransport
    {
        private readonly Socket socket;
        private readonly EndPoint peerAddress;
        private readonly byte[] buffer = new byte[65536];
        private readonly Func<double> clock;
        private uint counter;

        public readonly ulong Id;
        public ulong PeerId;
        public StabilizerEngine Engine;
        public readonly List<(uint Counter, double SendTime, double ReceiveTime)> Received = new();
        public readonly List<double> SentTimes = new();

        public UdpEndpoint(ulong id, int port, int peerPort, Func<double> clock)
        {
            Id = id;
            this.clock = clock;
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.ReceiveBufferSize = 4 << 20;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
            peerAddress = new IPEndPoint(IPAddress.Loopback, peerPort);
        }

        public void GameSend(int size)
        {
            var data = new byte[Math.Max(size, 20)];
            data[0] = Wire.GamePacketMagic;
            var now = clock();
            BitConverter.GetBytes(counter++).CopyTo(data, 8);
            BitConverter.GetBytes(now).CopyTo(data, 12);
            SentTimes.Add(now);
            if (Engine == null || !Engine.TrySend(PeerId, data, data.Length, true, 2, now))
                socket.SendTo(data, 0, data.Length, SocketFlags.None, peerAddress);
        }

        public void Send(ulong peer, byte[] data, int length, bool reliable, int channel) =>
            socket.SendTo(data, 0, length, SocketFlags.None, peerAddress);

        public void Poll()
        {
            while (socket.Available > 0)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                var length = socket.ReceiveFrom(buffer, ref from);
                var now = clock();
                if (length >= 2 && buffer[0] == Wire.Magic)
                {
                    Engine?.OnPacket(PeerId, buffer, length, 2, now);
                    continue;
                }

                Engine?.OnGamePacket(PeerId, now);
                Deliver(PeerId, buffer, length, 2);
            }
        }

        public void Deliver(ulong peer, byte[] data, int length, int channel) =>
            Received.Add(
                (BitConverter.ToUInt32(data, 8), BitConverter.ToDouble(data, 12), clock())
            );
    }

    public static int Run(string[] args)
    {
        var seconds = double.Parse(args[1]);
        var stabilized = args[2] == "stabilized";
        var label = args.Length > 3 ? args[3] : "udp";

        var watch = Stopwatch.StartNew();
        double Now() => watch.Elapsed.TotalMilliseconds;

        var client = new UdpEndpoint(1, 27411, 27412, Now) { PeerId = 100 };
        var server = new UdpEndpoint(100, 27412, 27411, Now) { PeerId = 1 };
        if (stabilized)
        {
            client.Engine = new StabilizerEngine(false, client) { ServerPeer = 100 };
            server.Engine = new StabilizerEngine(true, server);
        }

        var random = new Random(1);
        var nextFrame = 0.0;
        var end = seconds * 1000;
        while (Now() < end)
        {
            var now = Now();
            if (now >= nextFrame)
            {
                nextFrame += 1000.0 / 60;
                client.GameSend(100 + random.Next(60));
                for (var i = 0; i < 3; i++)
                    server.GameSend(300 + random.Next(800));
            }

            client.Poll();
            server.Poll();
            client.Engine?.Tick(now);
            server.Engine?.Tick(now);
            Thread.Sleep(1);
        }

        var from = Math.Min(10_000, end / 3);
        var to = end - 3000;
        var down = Quality.Measure(client.Received, server.SentTimes, from, to);
        var up = Quality.Measure(server.Received, client.SentTimes, from, to);
        var session = client.Engine?.GetSession(100);
        var serverSession = server.Engine?.GetSession(1);

        Console.WriteLine($"  down: {down}");
        Console.WriteLine($"  up:   {up}");
        if (session != null)
            Console.WriteLine(
                $"  client: confirmed {session.Confirmed}, p99 {session.Delay.P99:F1} ms, loss {session.Loss.Loss * 100:F1}%, jitter buffer {session.JitterOn}; "
                    + $"server FEC {serverSession?.FecOn}, duplicates {serverSession?.DuplicateOn}, rebuilt {session.Stats.Recovered}"
            );

        FormattableString line =
            $"RESULT {label} {(stabilized ? "stabilized" : "plain")} down_delivered={down.Delivered:F5} down_p50={down.P50:F1} down_p99={down.P99:F1} down_sd={down.StdDev:F2} down_ooo={down.OutOfOrder} down_dup={down.Duplicates} up_delivered={up.Delivered:F5} up_p50={up.P50:F1} up_p99={up.P99:F1} up_sd={up.StdDev:F2} up_ooo={up.OutOfOrder} up_dup={up.Duplicates} confirmed={(session?.Confirmed ?? false)}";
        Console.WriteLine(FormattableString.Invariant(line));
        return 0;
    }
}
