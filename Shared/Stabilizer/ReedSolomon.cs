using System;
using System.Collections.Generic;

namespace Shared.Stabilizer;

// Arithmetic in GF(2^8) with the polynomial x^8 + x^4 + x^3 + x^2 + 1 (0x11D)
public static class Gf256
{
    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];

    // Full multiplication table, indexed by (a << 8) | b
    private static readonly byte[] Mul = new byte[256 * 256];

    static Gf256()
    {
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0)
                x ^= 0x11D;
        }

        for (var i = 255; i < 512; i++)
            Exp[i] = Exp[i - 255];

        for (var a = 1; a < 256; a++)
        for (var b = 1; b < 256; b++)
            Mul[(a << 8) | b] = Exp[Log[a] + Log[b]];
    }

    public static byte Multiply(byte a, byte b) => Mul[(a << 8) | b];

    public static byte Inverse(byte a)
    {
        if (a == 0)
            throw new DivideByZeroException();
        return Exp[255 - Log[a]];
    }

    // dst[dstOffset..] ^= c * src[srcOffset..] over count bytes
    public static void MultiplyAdd(
        byte[] dst,
        int dstOffset,
        byte[] src,
        int srcOffset,
        int count,
        byte c
    )
    {
        if (c == 0)
            return;

        if (c == 1)
        {
            for (var i = 0; i < count; i++)
                dst[dstOffset + i] ^= src[srcOffset + i];
            return;
        }

        var row = c << 8;
        for (var i = 0; i < count; i++)
            dst[dstOffset + i] ^= Mul[row | src[srcOffset + i]];
    }
}

// Systematic Reed-Solomon erasure code over GF(2^8) with a Cauchy matrix.
// A group of n equal length data shards gets m parity shards. Any n of the
// n + m shards rebuild the data. Every square submatrix of a Cauchy matrix
// is invertible, so any set of available parity rows works.
public static class ReedSolomon
{
    public const int MaxData = 192;
    public const int MaxParity = 64;

    // Parity row j uses x_j = j, data column i uses y_i = MaxParity + i.
    // The two sets are disjoint, so x_j ^ y_i is never zero.
    public static byte Coefficient(int parityIndex, int dataIndex) =>
        Gf256.Inverse((byte)(parityIndex ^ (MaxParity + dataIndex)));

    // Computes parity shard j over data[0..n) of shardLength bytes each
    public static void Encode(
        byte[][] data,
        int n,
        int shardLength,
        byte[] parity,
        int parityOffset,
        int j
    )
    {
        Array.Clear(parity, parityOffset, shardLength);
        for (var i = 0; i < n; i++)
            Gf256.MultiplyAdd(parity, parityOffset, data[i], 0, shardLength, Coefficient(j, i));
    }

    // Rebuilds the missing data shards in place.
    // data: n shards, null where missing; parity: m shards, null where missing.
    // Returns false if fewer than n shards are available.
    public static bool Reconstruct(byte[][] data, int n, byte[][] parity, int m, int shardLength)
    {
        var missing = new List<int>();
        for (var i = 0; i < n; i++)
            if (data[i] == null)
                missing.Add(i);

        if (missing.Count == 0)
            return true;

        var rows = new List<int>();
        for (var j = 0; j < m && rows.Count < missing.Count; j++)
            if (parity[j] != null)
                rows.Add(j);

        if (rows.Count < missing.Count)
            return false;

        var e = missing.Count;

        // Syndromes: parity minus the contribution of the data we have
        var syndromes = new byte[e][];
        for (var r = 0; r < e; r++)
        {
            var s = (byte[])parity[rows[r]].Clone();
            for (var i = 0; i < n; i++)
                if (data[i] != null)
                    Gf256.MultiplyAdd(s, 0, data[i], 0, shardLength, Coefficient(rows[r], i));
            syndromes[r] = s;
        }

        // Invert the e x e submatrix of the missing columns and chosen rows
        var a = new byte[e, e];
        for (var r = 0; r < e; r++)
        for (var c = 0; c < e; c++)
            a[r, c] = Coefficient(rows[r], missing[c]);

        var inv = Invert(a, e);

        for (var c = 0; c < e; c++)
        {
            var shard = new byte[shardLength];
            for (var r = 0; r < e; r++)
                Gf256.MultiplyAdd(shard, 0, syndromes[r], 0, shardLength, inv[c, r]);
            data[missing[c]] = shard;
        }

        return true;
    }

    // Gauss-Jordan elimination in GF(2^8)
    private static byte[,] Invert(byte[,] a, int n)
    {
        var inv = new byte[n, n];
        for (var i = 0; i < n; i++)
            inv[i, i] = 1;

        for (var col = 0; col < n; col++)
        {
            var pivot = col;
            while (a[pivot, col] == 0)
                pivot++; // Cauchy submatrices are invertible, a pivot always exists

            if (pivot != col)
            {
                for (var k = 0; k < n; k++)
                {
                    (a[col, k], a[pivot, k]) = (a[pivot, k], a[col, k]);
                    (inv[col, k], inv[pivot, k]) = (inv[pivot, k], inv[col, k]);
                }
            }

            var scale = Gf256.Inverse(a[col, col]);
            for (var k = 0; k < n; k++)
            {
                a[col, k] = Gf256.Multiply(a[col, k], scale);
                inv[col, k] = Gf256.Multiply(inv[col, k], scale);
            }

            for (var row = 0; row < n; row++)
            {
                if (row == col || a[row, col] == 0)
                    continue;

                var f = a[row, col];
                for (var k = 0; k < n; k++)
                {
                    a[row, k] ^= Gf256.Multiply(f, a[col, k]);
                    inv[row, k] ^= Gf256.Multiply(f, inv[col, k]);
                }
            }
        }

        return inv;
    }
}
