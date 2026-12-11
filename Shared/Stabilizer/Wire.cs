namespace Shared.Stabilizer;

// Packet layout of the stabilizer. Every packet starts with Magic, which is never
// the first byte of a game packet (206), so a server without the plugin rejects a
// Hello as a tampered packet and nothing else happens.
//
// Hello    [Magic][1][version][nonce:4][settings]
// HelloAck [Magic][2][version][nonce:4][flags], 1.0.0 servers send no flags
// Data     [Magic][3][seq:4][sendMs:4][copies][payload]
// Parity   [Magic][4][firstSeq:4][n][m][j][shard]
// Report   [Magic][5][loss:2][p99Ms:2][residual:2][burst]
// Probe    [Magic][6][reliable][seq:4][sendMs:4], diagnostics, see ProbeStats
// Reliable [Magic][7][seq:4][payload] a reliable game packet, through the transport
// Copy     [Magic][8][seq:4][payload] its copy, carried in a Data packet
// Resend   [Magic][9][seq:4][count:2] asks for the copies of a gap again
// Fragment [Magic][10][seq:4][index][count][part] a part of a larger packet's copy,
//          carried in a Data packet
//
// Reliable game packets are wrapped and raced only when the HelloAck has the
// ReliableFlag, see ReliableReceiver.
//
// A FEC shard is [sendMs:4][length:2][payload][zero padding] of a data packet,
// so a rebuilt packet gets back its send time and length too. Copies is the
// number of times the sender sends the packet, so the receiver can tell the loss
// per packet sent from the loss per game packet.
public static class Wire
{
    public const byte Magic = 0xB7;
    public const byte GamePacketMagic = 206;
    public const byte Version = 1;

    public const byte Hello = 1;
    public const byte HelloAck = 2;
    public const byte Data = 3;
    public const byte Parity = 4;
    public const byte Report = 5;
    public const byte Probe = 6;
    public const byte Reliable = 7;
    public const byte ReliableCopy = 8;
    public const byte Resend = 9;
    public const byte Fragment = 10;

    public const byte ReliableFlag = 1;

    public const int DataHeader = 11;
    public const int ParityHeader = 9;
    public const int ShardHeader = 6;
    public const int ReportLength = 9;
    public const int ProbeLength = 11;
    public const int HelloLength = 7 + StabilizerSettings.SerializedLength;
    public const int HelloAckLength = 7;
    public const int ReliableHeader = 6;
    public const int ResendLength = 8;
    public const int FragmentHeader = 8;

    // The largest overhead added to a game packet, the game sees the MTU smaller by this
    public const int Overhead = ParityHeader + ShardHeader + 1;

    // Game traffic and our control packets share the game's channel
    public const int ControlChannel = 2;
}

public struct Writer
{
    private readonly byte[] buffer;
    public int Position;

    public Writer(byte[] buffer, int offset)
    {
        this.buffer = buffer;
        Position = offset;
    }

    public void Byte(int v) => buffer[Position++] = (byte)v;

    public void UShort(int v)
    {
        if (v < 0)
            v = 0;
        if (v > 65535)
            v = 65535;
        buffer[Position++] = (byte)v;
        buffer[Position++] = (byte)(v >> 8);
    }

    public void UInt(uint v)
    {
        buffer[Position++] = (byte)v;
        buffer[Position++] = (byte)(v >> 8);
        buffer[Position++] = (byte)(v >> 16);
        buffer[Position++] = (byte)(v >> 24);
    }
}

public struct Reader
{
    private readonly byte[] buffer;
    public int Position;

    public Reader(byte[] buffer, int offset)
    {
        this.buffer = buffer;
        Position = offset;
    }

    public byte Byte() => buffer[Position++];

    public int UShort()
    {
        var v = buffer[Position] | (buffer[Position + 1] << 8);
        Position += 2;
        return v;
    }

    public uint UInt()
    {
        var v = (uint)(
            buffer[Position]
            | (buffer[Position + 1] << 8)
            | (buffer[Position + 2] << 16)
            | (buffer[Position + 3] << 24)
        );
        Position += 4;
        return v;
    }
}
