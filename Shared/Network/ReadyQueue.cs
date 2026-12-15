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
        public readonly double Deadline;
        public readonly bool Reliable;

        public Packet(
            ulong peer,
            byte[] data,
            int length,
            double arrival,
            bool reliable,
            bool stabilized = true
        )
        {
            Peer = peer;
            Data = data;
            Length = length;
            Deadline =
                !reliable ? arrival + QueueLimits.StateMs
                : stabilized ? arrival + QueueLimits.ReliableMs
                : double.PositiveInfinity;
            Reliable = reliable;
        }
    }

    private readonly Queue<Packet> packets = new Queue<Packet>();
    private double earliest = double.PositiveInfinity;
    internal int Count => packets.Count;
    internal int Bytes { get; private set; }

    internal bool TryAdd(Packet packet)
    {
        if (Count >= QueueLimits.Packets || packet.Data.Length > QueueLimits.Bytes - Bytes)
            return false;
        packets.Enqueue(packet);
        if (packet.Deadline < earliest)
            earliest = packet.Deadline;
        Bytes += packet.Data.Length;
        return true;
    }

    internal Packet Peek() => packets.Peek();

    internal Packet Dequeue()
    {
        var packet = packets.Dequeue();
        Bytes -= packet.Data.Length;
        if (Count == 0)
            earliest = double.PositiveInfinity;
        return packet;
    }

    internal void Expire(double now, HashSet<ulong> failed)
    {
        // A vanilla packet can wait through a load at the head of a mixed channel.
        if (now >= earliest)
        {
            earliest = double.PositiveInfinity;
            for (var i = Count; i > 0; i--)
            {
                var packet = Dequeue();
                if (now < packet.Deadline)
                    TryAdd(packet);
                else if (packet.Reliable)
                    failed.Add(packet.Peer);
            }
        }
        while (Count > 0 && failed.Contains(Peek().Peer))
            Dequeue();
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
