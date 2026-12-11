using ClientPlugin.Settings;
using ClientPlugin.Settings.Elements;
using Shared.Config;
using Shared.Stabilizer;

namespace ClientPlugin;

public class Config : PluginConfig
{
    #region Options

    private FeatureMode reorder = FeatureMode.Auto;
    private FeatureMode jitter = FeatureMode.Off;
    private FeatureMode fec = FeatureMode.Auto;
    private FeatureMode duplicate = FeatureMode.Auto;
    private FeatureMode reliable = FeatureMode.Auto;
    private int jitterThresholdMs = 10;
    private int maxDelayMs = 400;
    private int lateMarginPercent = 10;
    private float fecMinLossPercent = 0.5f;
    private float targetLossPercent = 0.5f;
    private int fecWindowMs = 30;
    private int maxHoldMs = 20;
    private int maxFecOverheadPercent = 100;
    private float duplicateLossPercent = 50f;
    private int maxCopies = 3;
    private float kalmanRatio = 7.07f;
    private bool logStatistics = true;

    #endregion

    #region User interface

    public readonly string Title = "Network Stabilizer";

    [Separator("Features (Auto: decided from the measured network)")]
    [Checkbox(
        description: "Turns the plugin on. It acts only on servers running the Network Stabilizer server plugin."
    )]
    public override bool Enabled
    {
        get => base.Enabled;
        set => base.Enabled = value;
    }

    [Dropdown(description: "Drops duplicate packets and puts reordered packets back in order")]
    public FeatureMode Reorder
    {
        get => reorder;
        set => SetValue(ref reorder, value);
    }

    [Dropdown(
        description: "Delays every packet to the P99 of the measured delay, smoothing out the jitter at the cost of latency. Off by default: the game copes with jitter, and in tests the buffer only added lag."
    )]
    public FeatureMode Jitter
    {
        get => jitter;
        set => SetValue(ref jitter, value);
    }

    [Dropdown(
        label: "Error correction",
        description: "Sends Reed-Solomon parity packets, so lost packets can be rebuilt from the rest"
    )]
    public FeatureMode Fec
    {
        get => fec;
        set => SetValue(ref fec, value);
    }

    [Dropdown(
        description: "Sends every packet more than once, used instead of error correction at very high loss"
    )]
    public FeatureMode Duplicate
    {
        get => duplicate;
        set => SetValue(ref duplicate, value);
    }

    [Dropdown(
        label: "Reliable racing",
        description: "Sends a copy of reliable packets up to 64 KB (block changes, actions, chat) along the error corrected stream, so a lost packet doesn't hold back the ones after it until it is resent. Needs a server plugin that supports it, older ones keep the reliable packets as they are."
    )]
    public FeatureMode Reliable
    {
        get => reliable;
        set => SetValue(ref reliable, value);
    }

    [Separator("Jitter buffer")]
    [Slider(
        0f,
        100f,
        1f,
        SliderAttribute.SliderType.Integer,
        description: "Auto turns the jitter buffer on above this P99 delay variation",
        unit: "ms"
    )]
    public int JitterThresholdMs
    {
        get => jitterThresholdMs;
        set => SetValue(ref jitterThresholdMs, value);
    }

    [Slider(
        0f,
        1000f,
        10f,
        SliderAttribute.SliderType.Integer,
        description: "Upper limit of the delay added by the jitter buffer",
        unit: "ms"
    )]
    public int MaxDelayMs
    {
        get => maxDelayMs;
        set => SetValue(ref maxDelayMs, value);
    }

    [Slider(
        0f,
        100f,
        1f,
        SliderAttribute.SliderType.Integer,
        description: "Packets arriving this much later than the P99 delay are dropped as lost",
        unit: "%"
    )]
    public int LateMarginPercent
    {
        get => lateMarginPercent;
        set => SetValue(ref lateMarginPercent, value);
    }

    [Separator("Error correction")]
    [Slider(
        0f,
        10f,
        0.1f,
        SliderAttribute.SliderType.Float,
        description: "Auto turns error correction on above this packet loss",
        unit: "%"
    )]
    public float FecMinLossPercent
    {
        get => fecMinLossPercent;
        set => SetValue(ref fecMinLossPercent, value);
    }

    [Slider(
        0.1f,
        5f,
        0.1f,
        SliderAttribute.SliderType.Float,
        description: "Parity is sized so that at most this many packets stay lost",
        unit: "%"
    )]
    public float TargetLossPercent
    {
        get => targetLossPercent;
        set => SetValue(ref targetLossPercent, value);
    }

    [Slider(
        5f,
        100f,
        5f,
        SliderAttribute.SliderType.Integer,
        description: "Packets sent within this time share their parity. Longer: less overhead, more latency.",
        unit: "ms"
    )]
    public int FecWindowMs
    {
        get => fecWindowMs;
        set => SetValue(ref fecWindowMs, value);
    }

    [Slider(
        0f,
        200f,
        5f,
        SliderAttribute.SliderType.Integer,
        description: "How long a missing packet holds back the later ones before the game gets them without it",
        unit: "ms"
    )]
    public int MaxHoldMs
    {
        get => maxHoldMs;
        set => SetValue(ref maxHoldMs, value);
    }

    [Slider(
        10f,
        200f,
        10f,
        SliderAttribute.SliderType.Integer,
        description: "Upper limit of the parity sent, relative to the game traffic",
        unit: "%"
    )]
    public int MaxFecOverheadPercent
    {
        get => maxFecOverheadPercent;
        set => SetValue(ref maxFecOverheadPercent, value);
    }

    [Separator("Duplicates")]
    [Slider(
        10f,
        100f,
        5f,
        SliderAttribute.SliderType.Float,
        description: "Auto switches from error correction to duplicates above this packet loss",
        unit: "%"
    )]
    public float DuplicateLossPercent
    {
        get => duplicateLossPercent;
        set => SetValue(ref duplicateLossPercent, value);
    }

    [Slider(
        2f,
        4f,
        1f,
        SliderAttribute.SliderType.Integer,
        description: "Copies sent of each packet in duplicate mode, the original included"
    )]
    public int MaxCopies
    {
        get => maxCopies;
        set => SetValue(ref maxCopies, value);
    }

    [Separator("Advanced")]
    [Slider(
        1f,
        200f,
        1f,
        SliderAttribute.SliderType.Float,
        description: "Measurement to process noise ratio of the delay's Kalman filter. Higher: steadier, slower to follow changes."
    )]
    public float KalmanRatio
    {
        get => kalmanRatio;
        set => SetValue(ref kalmanRatio, value);
    }

    [Checkbox(description: "Writes the link statistics to the game log every 30 seconds")]
    public bool LogStatistics
    {
        get => logStatistics;
        set => SetValue(ref logStatistics, value);
    }

    #endregion

    public StabilizerSettings ToSettings() =>
        new StabilizerSettings
        {
            Reorder = Reorder,
            Jitter = Jitter,
            Fec = Fec,
            Duplicate = Duplicate,
            Reliable = Reliable,
            JitterThresholdMs = JitterThresholdMs,
            MaxDelayMs = MaxDelayMs,
            LateMarginPercent = LateMarginPercent,
            FecMinLossPercent = FecMinLossPercent,
            TargetLossPercent = TargetLossPercent,
            FecWindowMs = FecWindowMs,
            MaxHoldMs = MaxHoldMs,
            MaxFecOverheadPercent = MaxFecOverheadPercent,
            DuplicateLossPercent = DuplicateLossPercent,
            MaxCopies = MaxCopies,
            KalmanRatio = KalmanRatio,
        };

    public static readonly Config Default = new Config();
    public static readonly Config Current = ConfigStorage.Load();
}
