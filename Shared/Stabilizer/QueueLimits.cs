namespace Shared.Stabilizer;

internal static class QueueLimits
{
    public const int Packets = 4096;
    public const int Bytes = 16 * 1024 * 1024;
    public const int StateMs = 500;
    public const int HoldMs = StateMs - 50;
    public const int ReliableMs = 10000;
}
