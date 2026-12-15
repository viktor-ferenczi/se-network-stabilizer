using System.Collections.Generic;
using Shared.Stabilizer;

namespace Shared.Network;

internal sealed class ReadyQueue
{
    internal readonly struct Packet
    {
        public readonly ulong Peer;
        public readonly byte[] Data;
        public readonly int Length;
        public readonly double Arrival;
        public readonly bool Reliable;

        public Packet(ulong peer, byte[] data, int length, double arrival, bool reliable)
        {
            Peer = peer;
            Data = data;
            Length = length;
            Arrival = arrival;
            Reliable = reliable;
        }
    }

    private readonly Queue<Packet> packets = new Queue<Packet>();
    internal int Count => packets.Count;
    internal int Bytes { get; private set; }

    internal bool TryAdd(Packet packet)
    {
        if (Count >= QueueLimits.Packets || packet.Data.Length > QueueLimits.Bytes - Bytes)
            return false;
        packets.Enqueue(packet);
        Bytes += packet.Data.Length;
        return true;
    }

    internal Packet Peek() => packets.Peek();

    internal Packet Dequeue()
    {
        var packet = packets.Dequeue();
        Bytes -= packet.Data.Length;
        return packet;
    }

    internal void Expire(double now, HashSet<ulong> failed)
    {
        while (Count > 0)
        {
            var packet = Peek();
            if (
                !failed.Contains(packet.Peer)
                && now - packet.Arrival
                    < (packet.Reliable ? QueueLimits.ReliableMs : QueueLimits.StateMs)
            )
                break;
            Dequeue();
            if (packet.Reliable)
                failed.Add(packet.Peer);
        }
    }

    internal void RemovePeer(ulong peer)
    {
        for (var i = Count; i > 0; i--)
        {
            var packet = Dequeue();
            if (packet.Peer != peer)
                TryAdd(packet);
        }
    }
}
