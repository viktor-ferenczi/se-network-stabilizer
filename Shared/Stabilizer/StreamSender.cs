using System;

namespace Shared.Stabilizer;

// Sends the unreliable game packets of one channel to one peer: numbers them,
// collects them into FEC groups and sends the parity when a group closes.
internal class StreamSender
{
    private const int MaxGroup = 48;

    private readonly Session session;
    private readonly int channel;
    private readonly byte[][] shards = new byte[MaxGroup][];
    private readonly int[] shardLengths = new int[MaxGroup];
    private byte[] packet = new byte[1500];
    private uint nextSeq;
    private int groupCount;
    private uint groupFirst;
    private double groupStart;
    private int groupMaxLength;

    public StreamSender(Session session, int channel)
    {
        this.session = session;
        this.channel = channel;
    }

    public void Send(byte[] data, int length, double now, uint sendMs, int copies, bool fec)
    {
        var size = Wire.DataHeader + length;
        if (packet.Length < size)
            packet = new byte[size * 2];

        var seq = nextSeq++;
        var w = new Writer(packet, 0);
        w.Byte(Wire.Magic);
        w.Byte(Wire.Data);
        w.UInt(seq);
        w.UInt(sendMs);
        w.Byte(copies);
        Array.Copy(data, 0, packet, Wire.DataHeader, length);

        session.SendUnreliable(packet, size, channel);
        session.Stats.DataSent++;

        // Copies follow by about 10% of the delay variation each, so a burst of
        // loss or a delay spike is less likely to take all of them. All of them
        // within the receiver's hold limit, later ones it would drop. That also
        // keeps late copies from raising the delay that spaces them.
        var spacing = Math.Max(2.0, 0.1 * session.RemoteP99);
        var hold = session.Settings.MaxHoldMs;
        if (hold >= 0)
            spacing = Math.Min(spacing, Math.Max(2.0, hold / (copies + 0.5)));
        for (var c = 1; c < copies; c++)
        {
            var delay = spacing * (c - 0.5 + session.Random.NextDouble());
            var copy = new byte[size];
            Array.Copy(packet, copy, size);
            session.Schedule(now + delay, copy, channel);
        }

        if (!fec)
        {
            Flush();
            return;
        }

        if (groupCount == 0)
        {
            groupFirst = seq;
            groupStart = now;
            groupMaxLength = 0;
        }

        var shardSize = Wire.ShardHeader + length;
        var shard = shards[groupCount];
        if (shard == null || shard.Length < shardSize)
            shards[groupCount] = shard = new byte[Math.Max(shardSize, 1300)];

        w = new Writer(shard, 0);
        w.UInt(sendMs);
        w.UShort(length);
        Array.Copy(data, 0, shard, Wire.ShardHeader, length);
        shardLengths[groupCount] = shardSize;
        if (shardSize > groupMaxLength)
            groupMaxLength = shardSize;

        groupCount++;
        if (groupCount == MaxGroup)
            Flush();
    }

    public void Tick(double now)
    {
        if (groupCount > 0 && now - groupStart >= session.Settings.FecWindowMs)
            Flush();
    }

    // Closes the open FEC group and sends its parity
    public void Flush()
    {
        var n = groupCount;
        if (n == 0)
            return;
        groupCount = 0;

        var m = session.ParityCount(n);
        if (m == 0)
            return;

        var length = groupMaxLength;
        for (var i = 0; i < n; i++)
        {
            if (shards[i].Length < length)
                Array.Resize(ref shards[i], length);
            Array.Clear(shards[i], shardLengths[i], length - shardLengths[i]);
        }

        var size = Wire.ParityHeader + length;
        if (packet.Length < size)
            packet = new byte[size * 2];

        for (var j = 0; j < m; j++)
        {
            var w = new Writer(packet, 0);
            w.Byte(Wire.Magic);
            w.Byte(Wire.Parity);
            w.UInt(groupFirst);
            w.Byte(n);
            w.Byte(m);
            w.Byte(j);
            ReedSolomon.Encode(shards, n, length, packet, Wire.ParityHeader, j);
            session.SendUnreliable(packet, size, channel);
            session.Stats.ParitySent++;
        }
    }
}
