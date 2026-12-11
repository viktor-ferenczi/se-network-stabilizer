using System;

namespace Shared.Stabilizer;

// Chooses the redundancy for a measured loss rate
public static class Policy
{
    // Fraction of the data packets still lost after decoding a group of n data and
    // m parity packets with independent loss p. A data packet stays lost if it is
    // lost and at least m of the other n + m - 1 packets are lost too.
    public static double ResidualLoss(int n, int m, double p)
    {
        if (p <= 0)
            return 0;
        if (m == 0 || p >= 1)
            return p;
        return p * BinomialTail(n + m - 1, m, p);
    }

    // Smallest parity count reaching the target, at most maxParity
    public static int ParityCount(int n, double p, double target, int maxParity)
    {
        for (var m = 0; m < maxParity; m++)
            if (ResidualLoss(n, m, p) <= target)
                return m;
        return maxParity;
    }

    // Copies of each packet, the original included, so that all of them are lost
    // with at most the target probability
    public static int CopyCount(double p, double target, int maxCopies)
    {
        if (maxCopies < 2)
            return 1;
        if (p <= 0 || p >= 1)
            return p >= 1 ? maxCopies : 2;
        var c = (int)Math.Ceiling(Math.Log(target) / Math.Log(p));
        return c < 2 ? 2
            : c > maxCopies ? maxCopies
            : c;
    }

    // P(X >= k) for X ~ Binomial(n, p)
    private static double BinomialTail(int n, int k, double p)
    {
        if (k <= 0)
            return 1;
        if (k > n)
            return 0;

        var q = 1 - p;
        var term = Math.Pow(q, n); // P(X = 0)
        var below = 0.0;
        for (var i = 0; i < k; i++)
        {
            below += term;
            term *= (double)(n - i) / (i + 1) * p / q;
        }

        return Math.Max(0, 1 - below);
    }
}
