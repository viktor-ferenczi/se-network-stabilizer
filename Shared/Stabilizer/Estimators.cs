using System;

namespace Shared.Stabilizer;

// Scalar Kalman filter for a slowly drifting value (random walk model).
// Only the ratio of the measurement noise (r) to the process noise (q) sets
// the steady state gain: r/q = 50 settles at a gain of 0.13 per update.
public class Kalman
{
    public double Value { get; private set; }
    public double Variance { get; private set; }
    public bool HasValue { get; private set; }

    public void Reset(double value, double variance)
    {
        Value = value;
        Variance = variance;
        HasValue = true;
    }

    public double Update(double measurement, double q, double r)
    {
        if (!HasValue)
        {
            Reset(measurement, r);
            return Value;
        }

        var p = Variance + q;
        var k = p / (p + r);
        Value += k * (measurement - Value);
        Variance = (1 - k) * p;
        return Value;
    }
}

// Estimates the delay variation of the received packets. The clocks of the two
// ends are not synchronized, so it works with the relative delay of each packet
// (receive time minus send time) and takes the smallest one in the last
// 10 seconds as the base. A packet's jitter is its delay over the base.
public class DelayEstimator
{
    private const int BaseBuckets = 10;
    private const double BaseBucketMs = 1000;
    private const int SampleCount = 4096;
    private const double SampleWindowMs = 10_000;
    private const int MinSamples = 20;

    private readonly double[] bucketMin = new double[BaseBuckets];
    private readonly long[] bucketId = new long[BaseBuckets];
    private readonly float[] samples = new float[SampleCount];
    private readonly double[] sampleTimes = new double[SampleCount];
    private readonly float[] sorted = new float[SampleCount];
    private readonly Kalman filter = new Kalman();
    private int sampleNext;
    private int sampleFill;
    private int newSamples;

    public double Base { get; private set; } = double.NaN;

    // Smoothed P99 of the jitter in milliseconds
    public double P99 => filter.HasValue ? Math.Max(0, filter.Value) : 0;

    // P99 of the last window, before smoothing
    public double RawP99 { get; private set; }

    public DelayEstimator()
    {
        for (var i = 0; i < BaseBuckets; i++)
            bucketId[i] = -1;
    }

    // Starts from a remembered value, for example from a network profile
    public void Seed(double p99) => filter.Reset(p99, 1);

    public void Add(double delayMs, double nowMs)
    {
        var id = (long)Math.Floor(nowMs / BaseBucketMs);
        var slot = (int)(id % BaseBuckets);
        if (bucketId[slot] != id)
        {
            bucketId[slot] = id;
            bucketMin[slot] = delayMs;
        }
        else if (delayMs < bucketMin[slot])
        {
            bucketMin[slot] = delayMs;
        }

        var b = double.PositiveInfinity;
        for (var i = 0; i < BaseBuckets; i++)
            if (bucketId[i] > id - BaseBuckets && bucketMin[i] < b)
                b = bucketMin[i];
        Base = b;

        samples[sampleNext] = (float)(delayMs - b);
        sampleTimes[sampleNext] = nowMs;
        sampleNext = (sampleNext + 1) % SampleCount;
        if (sampleFill < SampleCount)
            sampleFill++;
        newSamples++;
    }

    // Called a few times a second: measures the P99 of the last 10 seconds and filters it
    public void Update(double kalmanRatio, double nowMs, double percentile = 99)
    {
        if (newSamples == 0)
            return;
        newSamples = 0;

        var count = 0;
        for (var i = 0; i < sampleFill; i++)
            if (nowMs - sampleTimes[i] <= SampleWindowMs)
                sorted[count++] = samples[i];

        if (count < MinSamples)
            return;

        Array.Sort(sorted, 0, count);
        var index = (int)Math.Ceiling(percentile / 100.0 * count) - 1;
        if (index < 0)
            index = 0;
        if (index >= count)
            index = count - 1;
        RawP99 = Math.Max(0, sorted[index]);

        // Rising delay is followed 10 times faster than falling delay:
        // underestimating it loses packets, overestimating it only adds latency.
        var r = RawP99 > filter.Value ? kalmanRatio / 10 : kalmanRatio;
        filter.Update(RawP99, 1, r);
    }
}

// Smooths the loss rate measured in each report interval. The measurement noise
// of a loss rate from n packets is p(1 - p) / n, so short intervals with few
// packets move the estimate less.
public class LossEstimator
{
    private const double ProcessNoise = 0.005 * 0.005;
    private readonly Kalman filter = new Kalman();

    public double Loss => filter.HasValue ? Math.Min(1, Math.Max(0, filter.Value)) : 0;

    public void Seed(double loss) => filter.Reset(loss, ProcessNoise);

    public void Add(int expected, int missing)
    {
        if (expected <= 0)
            return;

        var p = (double)missing / expected;
        var guess = filter.HasValue ? Loss : p;
        var variance = Math.Max(guess * (1 - guess), 0.01) / expected;
        filter.Update(p, ProcessNoise, variance);
    }
}

// Smooths a rate, like bytes per second, measured per interval
public class RateEstimator
{
    private readonly Kalman filter = new Kalman();
    private double sum;

    public double Rate => filter.HasValue ? filter.Value : 0;

    public void Add(double amount) => sum += amount;

    public void Update(double intervalSeconds, double kalmanRatio)
    {
        if (intervalSeconds <= 0)
            return;
        filter.Update(sum / intervalSeconds, 1, kalmanRatio);
        sum = 0;
    }
}
