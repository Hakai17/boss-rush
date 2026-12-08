// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;

namespace BossRush.Core.Prng;

/// <summary>
/// FIPS 202 SHAKE-256 (Keccak-f[1600], rate 136, domain suffix 0x1F).
/// Managed on purpose: <see cref="System.Security.Cryptography.Shake256"/>
/// only lights up when the OS crypto library exposes cSHAKE, which on
/// Windows means build 25324 or newer. The shop and care-package rolls
/// need the same bytes on Windows 10 and on older Windows 11.
/// </summary>
internal sealed class Shake256Managed
{
    private const int Rate = 136;
    private const int LaneCount = 25;

    // FIPS 202 round constants. Lane (1,0) starts the ρ/π walk; these
    // offsets and the piln indices are that walk in visit order.
    private static readonly ulong[] RoundConstants =
    {
        0x0000000000000001UL, 0x0000000000008082UL, 0x800000000000808AUL,
        0x8000000080008000UL, 0x000000000000808BUL, 0x0000000080000001UL,
        0x8000000080008081UL, 0x8000000000008009UL, 0x000000000000008AUL,
        0x0000000000000088UL, 0x0000000080008009UL, 0x000000008000000AUL,
        0x000000008000808BUL, 0x800000000000008BUL, 0x8000000000008089UL,
        0x8000000000008003UL, 0x8000000000008002UL, 0x8000000000000080UL,
        0x000000000000800AUL, 0x800000008000000AUL, 0x8000000080008081UL,
        0x8000000000008080UL, 0x0000000080000001UL, 0x8000000080008008UL,
    };

    private static readonly int[] RhoOffsets =
    {
        1, 3, 6, 10, 15, 21, 28, 36, 45, 55, 2, 14,
        27, 41, 56, 8, 25, 43, 62, 18, 39, 61, 20, 44,
    };

    private static readonly int[] PiLane =
    {
        10, 7, 11, 17, 18, 3, 5, 16, 8, 21, 24, 4,
        15, 23, 19, 13, 12, 2, 20, 14, 22, 9, 6, 1,
    };

    private readonly byte[] _state = new byte[LaneCount * 8];
    private int _offset;

    public void Append(ReadOnlySpan<byte> data)
    {
        int i = 0;
        while (i < data.Length)
        {
            int take = Math.Min(Rate - _offset, data.Length - i);
            for (int j = 0; j < take; j++)
                _state[_offset + j] ^= data[i + j];
            _offset += take;
            i += take;
            if (_offset == Rate)
            {
                Permute();
                _offset = 0;
            }
        }
    }

    public byte[] Squeeze(int outputLength)
    {
        if (outputLength < 0)
            throw new ArgumentOutOfRangeException(nameof(outputLength));

        // SHAKE padding: suffix 1111, then pad10*1. Both land in the rate.
        _state[_offset] ^= 0x1F;
        _state[Rate - 1] ^= 0x80;
        Permute();

        var output = new byte[outputLength];
        int filled = 0;
        while (filled < outputLength)
        {
            int take = Math.Min(Rate, outputLength - filled);
            Buffer.BlockCopy(_state, 0, output, filled, take);
            filled += take;
            if (filled < outputLength)
                Permute();
        }
        return output;
    }

    private void Permute()
    {
        Span<ulong> lanes = stackalloc ulong[LaneCount];
        for (int i = 0; i < LaneCount; i++)
            lanes[i] = BinaryPrimitives.ReadUInt64LittleEndian(_state.AsSpan(i * 8, 8));

        KeccakF1600(lanes);

        for (int i = 0; i < LaneCount; i++)
            BinaryPrimitives.WriteUInt64LittleEndian(_state.AsSpan(i * 8, 8), lanes[i]);
    }

    private static void KeccakF1600(Span<ulong> a)
    {
        Span<ulong> bc = stackalloc ulong[5];
        for (int round = 0; round < 24; round++)
        {
            for (int i = 0; i < 5; i++)
                bc[i] = a[i] ^ a[i + 5] ^ a[i + 10] ^ a[i + 15] ^ a[i + 20];

            for (int i = 0; i < 5; i++)
            {
                ulong t = bc[(i + 4) % 5] ^ RotateLeft(bc[(i + 1) % 5], 1);
                for (int j = 0; j < 25; j += 5)
                    a[j + i] ^= t;
            }

            ulong current = a[1];
            for (int i = 0; i < 24; i++)
            {
                int j = PiLane[i];
                ulong temp = a[j];
                a[j] = RotateLeft(current, RhoOffsets[i]);
                current = temp;
            }

            for (int j = 0; j < 25; j += 5)
            {
                ulong r0 = a[j];
                ulong r1 = a[j + 1];
                ulong r2 = a[j + 2];
                ulong r3 = a[j + 3];
                ulong r4 = a[j + 4];
                a[j] = r0 ^ ((~r1) & r2);
                a[j + 1] = r1 ^ ((~r2) & r3);
                a[j + 2] = r2 ^ ((~r3) & r4);
                a[j + 3] = r3 ^ ((~r4) & r0);
                a[j + 4] = r4 ^ ((~r0) & r1);
            }

            a[0] ^= RoundConstants[round];
        }
    }

    private static ulong RotateLeft(ulong value, int offset)
    {
        offset &= 63;
        if (offset == 0) return value;
        return (value << offset) | (value >> (64 - offset));
    }
}
