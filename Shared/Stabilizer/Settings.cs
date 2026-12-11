using System;

namespace Shared.Stabilizer;

public enum FeatureMode : byte
{
    Auto = 0,
    On = 1,
    Off = 2,
}

// Settings of one stabilized link. The client sends its settings in the Hello,
// so both ends of a link use the same ones. The server clamps them to its limits.
public class StabilizerSettings
{
    // Holds back packets that arrive out of order until the gap fills or times out
    public FeatureMode Reorder = FeatureMode.Auto;

    // Delays every packet to the same latency, the P99 of the measured delay
    public FeatureMode Jitter = FeatureMode.Auto;

    // Sends Reed-Solomon parity packets
    public FeatureMode Fec = FeatureMode.Auto;

    // Sends each packet more than once at very high loss
    public FeatureMode Duplicate = FeatureMode.Auto;

    // Auto turns the jitter buffer on above this P99 delay variation
    public int JitterThresholdMs = 10;

    // Upper limit of the jitter buffer's delay
    public int MaxDelayMs = 400;

    // Packets arriving later than this much over the P99 count as lost
    public int LateMarginPercent = 10;

    // Auto turns FEC on above this loss
    public float FecMinLossPercent = 0.5f;

    // FEC sizes the parity so that a data packet is lost with at most this probability
    public float TargetLossPercent = 0.5f;

    // A FEC group closes after this long, the receiver waits this much longer for recovery
    public int FecWindowMs = 30;

    // Upper limit of the parity sent, relative to the data
    public int MaxFecOverheadPercent = 100;

    // Auto switches from FEC to duplicates above this loss
    public float DuplicateLossPercent = 50f;

    // Copies sent of each packet in duplicate mode, the original included
    public int MaxCopies = 3;

    // Ratio of the measurement noise to the process noise of the delay's Kalman filter
    public float KalmanRatio = 7.07f;

    public const int SerializedLength = 24;

    public StabilizerSettings Clone() => (StabilizerSettings)MemberwiseClone();

    public void Write(byte[] buffer, int offset)
    {
        var w = new Writer(buffer, offset);
        w.Byte((byte)Reorder);
        w.Byte((byte)Jitter);
        w.Byte((byte)Fec);
        w.Byte((byte)Duplicate);
        w.UShort(JitterThresholdMs);
        w.UShort(MaxDelayMs);
        w.Byte(LateMarginPercent);
        w.UShort((int)Math.Round(FecMinLossPercent * 100));
        w.UShort((int)Math.Round(TargetLossPercent * 100));
        w.UShort(FecWindowMs);
        w.UShort(MaxFecOverheadPercent);
        w.UShort((int)Math.Round(DuplicateLossPercent * 100));
        w.Byte(MaxCopies);
        w.UShort((int)Math.Round(KalmanRatio * 10));
        w.UShort(0); // reserved
    }

    public static StabilizerSettings Read(byte[] buffer, int offset)
    {
        var r = new Reader(buffer, offset);
        return new StabilizerSettings
        {
            Reorder = ReadMode(r.Byte()),
            Jitter = ReadMode(r.Byte()),
            Fec = ReadMode(r.Byte()),
            Duplicate = ReadMode(r.Byte()),
            JitterThresholdMs = r.UShort(),
            MaxDelayMs = r.UShort(),
            LateMarginPercent = r.Byte(),
            FecMinLossPercent = r.UShort() / 100f,
            TargetLossPercent = r.UShort() / 100f,
            FecWindowMs = r.UShort(),
            MaxFecOverheadPercent = r.UShort(),
            DuplicateLossPercent = r.UShort() / 100f,
            MaxCopies = r.Byte(),
            KalmanRatio = r.UShort() / 10f,
        };
    }

    private static FeatureMode ReadMode(byte b) => b <= 2 ? (FeatureMode)b : FeatureMode.Auto;

    // Keeps every value in a sane range, then applies the server's limits
    public void Clamp(ServerLimits limits)
    {
        JitterThresholdMs = Clamp(JitterThresholdMs, 0, 1000);
        MaxDelayMs = Clamp(MaxDelayMs, 0, limits?.MaxDelayMs ?? 2000);
        LateMarginPercent = Clamp(LateMarginPercent, 0, 100);
        FecMinLossPercent = Clamp(FecMinLossPercent, 0f, 50f);
        TargetLossPercent = Clamp(TargetLossPercent, 0.01f, 10f);
        FecWindowMs = Clamp(FecWindowMs, 5, 200);
        MaxFecOverheadPercent = Clamp(
            MaxFecOverheadPercent,
            0,
            limits?.MaxFecOverheadPercent ?? 400
        );
        DuplicateLossPercent = Clamp(DuplicateLossPercent, 1f, 100f);
        MaxCopies = Clamp(MaxCopies, 1, limits?.MaxCopies ?? 8);
        KalmanRatio = Clamp(KalmanRatio, 0.1f, 5000f);

        if (limits is { AllowJitter: false })
            Jitter = FeatureMode.Off;
        if (limits is { AllowFec: false })
            Fec = FeatureMode.Off;
        if (limits is { AllowDuplicate: false })
            Duplicate = FeatureMode.Off;
    }

    private static int Clamp(int v, int min, int max) =>
        v < min ? min
        : v > max ? max
        : v;

    private static float Clamp(float v, float min, float max) =>
        float.IsNaN(v) ? min
        : v < min ? min
        : v > max ? max
        : v;
}

// Limits the server puts on the settings its clients ask for
public class ServerLimits
{
    public bool AllowJitter = true;
    public bool AllowFec = true;
    public bool AllowDuplicate = true;
    public int MaxDelayMs = 1000;
    public int MaxFecOverheadPercent = 200;
    public int MaxCopies = 4;
}
