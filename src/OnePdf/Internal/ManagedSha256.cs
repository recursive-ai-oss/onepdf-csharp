using System.Buffers.Binary;

namespace OnePdf;

/// <summary>
/// SHA-256 in managed code (FIPS 180-4), for values derived from content that only need to be stable and well spread: document
/// identifiers, font subset tags, de-duplication keys. It has no platform dependency, so it works where the runtime has no
/// cryptography library. Anything a security property rests on goes through <see cref="Security.PdfCryptoProvider"/> instead.
/// </summary>
internal sealed class ManagedSha256
{
    private static readonly uint[] K =
    [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
    ];

    private readonly uint[] _h = new uint[8];
    private readonly byte[] _block = new byte[64];
    private readonly uint[] _w = new uint[64];
    private int _filled;
    private long _length;

    public ManagedSha256() => Reset();

    /// <summary>The digest of <paramref name="data"/> (32 bytes).</summary>
    public static byte[] Hash(ReadOnlySpan<byte> data)
    {
        var h = new ManagedSha256();
        h.Append(data);
        return h.Finish();
    }

    /// <summary>Feeds more bytes.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        _length += data.Length;
        if (_filled > 0)
        {
            int take = Math.Min(64 - _filled, data.Length);
            data.Slice(0, take).CopyTo(_block.AsSpan(_filled));
            _filled += take;
            data = data.Slice(take);
            if (_filled < 64)
            {
                return;
            }

            Compress(_block);
            _filled = 0;
        }

        while (data.Length >= 64)
        {
            Compress(data);
            data = data.Slice(64);
        }

        data.CopyTo(_block);
        _filled = data.Length;
    }

    /// <summary>Finishes the digest and starts over.</summary>
    public byte[] Finish()
    {
        long bits = _length * 8;
        Span<byte> pad = stackalloc byte[72];
        pad.Clear();
        pad[0] = 0x80;
        int padLength = (_filled < 56 ? 56 : 120) - _filled;
        BinaryPrimitives.WriteInt64BigEndian(pad.Slice(padLength), bits);
        long saved = _length;
        Append(pad.Slice(0, padLength + 8));
        _length = saved;

        byte[] result = new byte[32];
        for (int i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(i * 4), _h[i]);
        }

        Reset();
        return result;
    }

    private void Reset()
    {
        _h[0] = 0x6a09e667; _h[1] = 0xbb67ae85; _h[2] = 0x3c6ef372; _h[3] = 0xa54ff53a;
        _h[4] = 0x510e527f; _h[5] = 0x9b05688c; _h[6] = 0x1f83d9ab; _h[7] = 0x5be0cd19;
        _filled = 0;
        _length = 0;
    }

    private void Compress(ReadOnlySpan<byte> block)
    {
        uint[] w = _w;
        for (int i = 0; i < 16; i++)
        {
            w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4));
        }

        for (int i = 16; i < 64; i++)
        {
            uint s0 = uint.RotateRight(w[i - 15], 7) ^ uint.RotateRight(w[i - 15], 18) ^ (w[i - 15] >> 3);
            uint s1 = uint.RotateRight(w[i - 2], 17) ^ uint.RotateRight(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }

        uint a = _h[0], b = _h[1], c = _h[2], d = _h[3], e = _h[4], f = _h[5], g = _h[6], h = _h[7];
        for (int i = 0; i < 64; i++)
        {
            uint t1 = h + (uint.RotateRight(e, 6) ^ uint.RotateRight(e, 11) ^ uint.RotateRight(e, 25)) + ((e & f) ^ (~e & g)) + K[i] + w[i];
            uint t2 = (uint.RotateRight(a, 2) ^ uint.RotateRight(a, 13) ^ uint.RotateRight(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
            h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
        }

        _h[0] += a; _h[1] += b; _h[2] += c; _h[3] += d; _h[4] += e; _h[5] += f; _h[6] += g; _h[7] += h;
    }
}

/// <summary>
/// Identifiers that only have to be unique, not unguessable (ISO 32000-2 14.4 asks the trailer <c>/ID</c> for uniqueness). They come
/// from <see cref="Guid.NewGuid"/>, which the runtime fills from the operating system without a cryptography library.
/// </summary>
internal static class UniqueBytes
{
    public static byte[] Get(int length)
    {
        byte[] result = new byte[length];
        Span<byte> guid = stackalloc byte[16];
        for (int at = 0; at < length; at += 16)
        {
            Guid.NewGuid().TryWriteBytes(guid);
            guid.Slice(0, Math.Min(16, length - at)).CopyTo(result.AsSpan(at));
        }

        return result;
    }
}
