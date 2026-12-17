using System;
using System.Collections.Generic;
using System.Diagnostics;
using Shared.Plugin;
using Shared.Stabilizer;
using VRage.GameServices;

namespace Shared.Network;

// Sits between the game and its real peer-to-peer transport (Steam, EOS or
// Direct Transport). Packets of peers without a stabilizer session pass through
// unchanged, apart from being read one step ahead.
//
// The game sends and receives on its network thread (MyNetworkMonitor), the
// plugin touches the engine from the game thread, so every call takes the lock.
public class StabilizingPeer2Peer : IMyPeer2Peer, IStabilizerTransport, ITimedDelivery
{
    private readonly Dictionary<int, ReadyQueue> ready = new Dictionary<int, ReadyQueue>();
    private readonly HashSet<ulong> failed = new HashSet<ulong>();
    private event Action<ulong, string> QueueFailed;
    private readonly object sync = new object();
    private readonly VRage.Crc32 crc = new VRage.Crc32();

    // Channels the game reads, read on every network tick even while the game
    // doesn't (for example while it loads the world), so that the arrival times
    // stay accurate
    private readonly HashSet<int> polled = new HashSet<int> { 0, Wire.ControlChannel };
    private readonly List<int> polledCopy = new List<int>();
    private const double ReadPauseMs = 30;
    private readonly Dictionary<int, double> lastRead = new Dictionary<int, double>();

    public readonly IMyPeer2Peer Inner;
    public readonly StabilizerEngine Engine;

    public StabilizingPeer2Peer(IMyPeer2Peer inner, bool isServer)
    {
        Inner = inner;
        Engine = new StabilizerEngine(isServer, this);
        if (Environment.GetEnvironmentVariable("NETWORK_STABILIZER_TRACE") == "1")
            Engine.Trace = line => Common.Logger?.Info($"Trace {line}");
        if (
            double.TryParse(
                Environment.GetEnvironmentVariable("NETWORK_STABILIZER_PROBE_MS"),
                out var probeMs
            )
        )
            Engine.ProbeIntervalMs = probeMs;
    }

    public static double Now => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    // Runs an action on the engine under the lock, from the game thread
    public void Access(Action<StabilizerEngine> action)
    {
        lock (sync)
            action(Engine);
    }

    #region IStabilizerTransport

    void IStabilizerTransport.Send(ulong peer, byte[] data, int length, bool reliable, int channel)
    {
        if (
            !Inner.SendPacket(
                peer,
                data,
                length,
                reliable ? MyP2PMessageEnum.Reliable : MyP2PMessageEnum.Unreliable,
                channel
            )
        )
            Engine.OnSendRefused(data, length, reliable);
    }

    void IStabilizerTransport.Deliver(ulong peer, byte[] data, int length, int channel) =>
        ((ITimedDelivery)this).Deliver(peer, data, length, channel, true, Now);

    void ITimedDelivery.Deliver(
        ulong peer,
        byte[] data,
        int length,
        int channel,
        bool reliable,
        double arrival
    )
    {
        var copy = new byte[length];
        Array.Copy(data, copy, length);
        Enqueue(peer, copy, length, channel, reliable, arrival);
    }

    #endregion

    private void Enqueue(
        ulong peer,
        byte[] data,
        int length,
        int channel,
        bool reliable,
        double arrival,
        bool stabilized = true
    )
    {
        if (failed.Contains(peer))
            return;
        if (!ready.TryGetValue(channel, out var queue))
            ready[channel] = queue = new ReadyQueue();
        if (
            !queue.TryAdd(new ReadyQueue.Packet(peer, data, length, arrival, reliable, stabilized))
            && reliable
        )
            failed.Add(peer);
    }

    private bool IsPlainUnreliable(byte[] buffer, int length, int channel)
    {
        if (
            (channel != 0 && channel != 2)
            || length < 10
            || buffer[0] != Wire.GamePacketMagic
            || buffer[6] != 0
            || buffer[7] != 1
        )
            return false;
        // The gateway recognizes vanilla CLIENT_UPDATE even without a CRC.
        if (channel == 2 && buffer[8] == 9 && buffer[1] == 0)
            return true;
        if (buffer[1] != 1)
            return false;
        crc.Initialize();
        crc.ComputeHash(buffer, 6, length - 6);
        return new Reader(buffer, 2).UInt() == crc.CrcValue;
    }

    // Reads from the real transport until a packet is ready for the game, or until
    // the transport is empty
    private ReadyQueue Pump(int channel, bool all = false)
    {
        polled.Add(channel);
        var now = Now;

        // Packets read after a pause waited in the transport's queue for an unknown
        // time: their delay says nothing about the network
        var known = lastRead.TryGetValue(channel, out var last);
        Engine.ReceiveTimingValid = known && now - last < ReadPauseMs;
        if (known && now - last > Engine.LongestReadPause)
            Engine.LongestReadPause = now - last;
        if (known)
            Engine.OnReadPause(now - last, now);
        lastRead[channel] = now;

        ready.TryGetValue(channel, out var queue);
        queue?.Expire(now, failed);
        while (
            (all || queue == null || queue.Count == 0)
            && Inner.IsPacketAvailable(out var size, channel)
        )
        {
            var buffer = new byte[Math.Max(size, 1)];
            var length = size;
            if (!Inner.ReadPacket(buffer, ref length, out var peer, channel))
                break;

            now = Now;
            if (!Engine.ReceiveTimingValid)
                Engine.StaleReads++;
            if (length >= 2 && buffer[0] == Wire.Magic)
            {
                Engine.OnPacket(peer, buffer, (int)length, channel, now);
            }
            else
            {
                Engine.OnGamePacket(peer, now);
                var reliable = !IsPlainUnreliable(buffer, (int)length, channel);
                var stabilized = Engine.GetSession(peer)?.Confirmed == true;
                Enqueue(peer, buffer, (int)length, channel, reliable, now, stabilized);
            }

            ready.TryGetValue(channel, out queue);
        }

        queue?.Expire(Now, failed);
        Engine.ReceiveTimingValid = true;
        return queue;
    }

    public bool IsPacketAvailable(out uint msgSize, int channel)
    {
        lock (sync)
        {
            var queue = Pump(channel);
            if (queue == null || queue.Count == 0)
            {
                msgSize = 0;
                return false;
            }

            msgSize = (uint)queue.Peek().Length;
            return true;
        }
    }

    public bool ReadPacket(byte[] buffer, ref uint dataSize, out ulong remoteUser, int channel)
    {
        lock (sync)
        {
            var queue = Pump(channel);
            if (queue == null || queue.Count == 0)
            {
                remoteUser = 0;
                return false;
            }

            if (queue.Peek().Length > buffer.Length)
            {
                dataSize = (uint)queue.Peek().Length;
                remoteUser = 0;
                return false;
            }
            var packet = queue.Dequeue();
            var length = packet.Length;
            Array.Copy(packet.Data, buffer, length);
            dataSize = (uint)length;
            remoteUser = packet.Peer;
            return true;
        }
    }

    public bool SendPacket(
        ulong remoteUser,
        byte[] data,
        int byteCount,
        MyP2PMessageEnum msgType,
        int channel
    )
    {
        lock (sync)
        {
            var unreliable =
                msgType == MyP2PMessageEnum.Unreliable
                || msgType == MyP2PMessageEnum.UnreliableNoDelay;
            if (Engine.TrySend(remoteUser, data, byteCount, unreliable, channel, Now))
                return true;
        }

        return Inner.SendPacket(remoteUser, data, byteCount, msgType, channel);
    }

    public void BeginFrameProcessing()
    {
        Inner.BeginFrameProcessing();
        lock (sync)
        {
            Engine.MaxPayload = DatagramSize - Wire.Overhead;

            polledCopy.Clear();
            polledCopy.AddRange(polled);
            foreach (var channel in polledCopy)
                Pump(channel, true);

            Engine.Tick(Now);
            foreach (var session in Engine.Sessions)
                if (session.NeedsReconnect)
                    failed.Add(session.Peer);
        }
        DrainFailures();
    }

    private void DrainFailures()
    {
        ulong[] peers;
        lock (sync)
        {
            if (failed.Count == 0)
                return;
            peers = new ulong[failed.Count];
            failed.CopyTo(peers);
        }
        foreach (var peer in peers)
        {
            const string reason = "Network Stabilizer reliable queue overflow or timeout";
            Common.Logger?.Warning($"{reason} for {peer}, closing session");
            CloseSession(peer);
            RaiseQueueFailed(peer, reason);
        }
    }

    // The game unloads the session in its handler, so it has to run on the game
    // thread like the Steam callbacks do, not on the network thread we are on
    private void RaiseQueueFailed(ulong peer, string reason)
    {
        var game = Sandbox.MySandboxGame.Static;
        if (game == null)
            QueueFailed?.Invoke(peer, reason);
        else
            game.Invoke(() => QueueFailed?.Invoke(peer, reason), "NetworkStabilizer");
    }

    public void EndFrameProcessing() => Inner.EndFrameProcessing();

    public bool CloseSession(ulong remotePeerId)
    {
        lock (sync)
        {
            failed.Remove(remotePeerId);
            foreach (var queue in ready.Values)
                queue.RemovePeer(remotePeerId);
            Engine.Close(remotePeerId);
        }
        return Inner.CloseSession(remotePeerId);
    }

    // The largest packet the transport sends as a single unreliable datagram.
    // Direct Transport reports 1200 but leaves LiteNetLib at its 508 byte starting
    // MTU, and sends anything larger as a reliable packet: ours would queue
    // behind its resends for seconds on a lossy link.
    private int DatagramSize =>
        Inner.GetType().Name == "UdpPeer2Peer" ? Math.Min(500, Inner.MTUSize) : Inner.MTUSize;

    // The game sizes its packets to this, leaving room for our header
    public int MTUSize => Inner.MTUSize - Wire.Overhead;

    public int NetworkUpdateLatency => Inner.NetworkUpdateLatency;
    public string DetailedStats => Inner.DetailedStats;
    public IEnumerable<(string Name, double Value)> Stats => Inner.Stats;
    public IEnumerable<(
        string Client,
        IEnumerable<(string Stat, double Value)> Stats
    )> ClientStats => Inner.ClientStats;

    public event Action<ulong> SessionRequest
    {
        add => Inner.SessionRequest += value;
        remove => Inner.SessionRequest -= value;
    }

    public event Action<ulong, string> ConnectionFailed
    {
        add
        {
            Inner.ConnectionFailed += value;
            QueueFailed += value;
        }
        remove
        {
            Inner.ConnectionFailed -= value;
            QueueFailed -= value;
        }
    }

    public bool AcceptSession(ulong remotePeerId) => Inner.AcceptSession(remotePeerId);

    public bool GetSessionState(ulong remoteUser, ref MyP2PSessionState state) =>
        Inner.GetSessionState(remoteUser, ref state);

    public void SetServer(bool server) => Inner.SetServer(server);

    public void SignalServerJoined() => Inner.SignalServerJoined();
}
