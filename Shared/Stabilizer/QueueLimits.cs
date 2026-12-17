namespace Shared.Stabilizer;

internal static class QueueLimits
{
    public const int Packets = 4096;
    public const int Bytes = 16 * 1024 * 1024;
    public const int StateMs = 500;
    public const int HoldMs = StateMs - 50;
    public const int ReliableMs = 10000;

    // A gap in the reliable numbering waits on the transport's own resends, which
    // can stall for many seconds on a lossy link that is still alive. The packet
    // and byte caps usually end a long wait first.
    public const int ReliableGapMs = 60000;
}
