using System;
using System.Collections.Generic;
using Shared.Network;
using Shared.Stabilizer;

namespace StabilizerTests;

// Puts what a session releases into a ready queue, as StabilizingPeer2Peer does
internal class ReadyQueueTransport : IStabilizerTransport, ITimedDelivery
{
    public readonly ReadyQueue Ready = new ReadyQueue();
    public readonly HashSet<ulong> Failed = new HashSet<ulong>();

    public void Send(ulong peer, byte[] data, int length, bool reliable, int channel) { }

    public void Deliver(ulong peer, byte[] data, int length, int channel) =>
        throw new NotSupportedException();

    public void Deliver(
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
        if (!Ready.TryAdd(new ReadyQueue.Packet(peer, copy, length, arrival, reliable)) && reliable)
            Failed.Add(peer);
    }
}
