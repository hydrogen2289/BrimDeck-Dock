using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace BrimDeck.Core.ClipboardSync;

// Clean-room wire crypto and packet framing for the WeType WXP2P relay protocol.
internal static class WeTypeRelayCrypto
{
    internal const byte ControlMagicCrc = 0xD5;
    internal const byte TcpFrameMagic = 0xD8;
    internal const byte DataMagicLiveCloud96 = 0x96;
    internal const byte DataMagicLiveCloud98 = 0x98;
    internal const byte DataMagicChaChaNew97 = 0x97;
    internal const byte DataMagicChaChaV3 = 0x75;
    internal const byte DataTypeMpRudp = 0xD9;
    internal const byte LiveCloudNibbleMpRudp = 5;
    internal const byte DataTypeHello = 0x84;
    internal const byte LiveCloudNibbleHello = 7;

    internal static ReadOnlySpan<byte> ErrorNotifyKey => "xep@624!Ja?g3145"u8;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }

    internal static uint Adler32(ReadOnlySpan<byte> data)
    {
        uint s1 = 1;
        uint s2 = 0;
        const uint Mod = 65521;
        foreach (byte b in data)
        {
            s1 += b;
            if (s1 >= Mod) s1 -= Mod;
            s2 += s1;
            if (s2 >= Mod) s2 -= Mod;
        }
        return (s2 << 16) | s1;
    }

    internal static byte[] DeriveControlKey(ulong roomKey)
    {
        Span<byte> raw = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(raw, roomKey);
        return MD5.HashData(raw);
    }

    // 16-round OICQ TEA with bi-CBC chaining (big-endian 32-bit words).
    internal static byte[] TeaEncrypt(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> key)
    {
        if (key.Length != 16) throw new ArgumentException("TEA key must be 16 bytes.", nameof(key));
        int pad = (plain.Length + 10) % 8;
        if (pad != 0) pad = 8 - pad;
        int totalLen = 1 + pad + 2 + plain.Length + 7;
        byte[] padded = new byte[totalLen];
        Span<byte> rand = stackalloc byte[1 + pad + 2];
        RandomNumberGenerator.Fill(rand);
        padded[0] = (byte)((rand[0] & 0xF8) | (pad & 0x07));
        rand[1..].CopyTo(padded.AsSpan(1));
        plain.CopyTo(padded.AsSpan(1 + pad + 2));
        // Trailing 7 bytes remain zero.

        uint k0 = BinaryPrimitives.ReadUInt32BigEndian(key[0..4]);
        uint k1 = BinaryPrimitives.ReadUInt32BigEndian(key[4..8]);
        uint k2 = BinaryPrimitives.ReadUInt32BigEndian(key[8..12]);
        uint k3 = BinaryPrimitives.ReadUInt32BigEndian(key[12..16]);

        byte[] output = new byte[totalLen];
        ulong prevCipher = 0;
        ulong prevPlainXor = 0;
        for (int offset = 0; offset < totalLen; offset += 8)
        {
            ulong block = BinaryPrimitives.ReadUInt64BigEndian(padded.AsSpan(offset, 8));
            ulong plainXor = block ^ prevCipher;
            ulong enc = TeaEncryptBlock(plainXor, k0, k1, k2, k3);
            ulong cipher = enc ^ prevPlainXor;
            BinaryPrimitives.WriteUInt64BigEndian(output.AsSpan(offset, 8), cipher);
            prevPlainXor = plainXor;
            prevCipher = cipher;
        }
        return output;
    }

    internal static bool TeaDecrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> key, out byte[] plain)
    {
        plain = [];
        if (key.Length != 16 || cipher.Length < 16 || (cipher.Length & 7) != 0) return false;

        uint k0 = BinaryPrimitives.ReadUInt32BigEndian(key[0..4]);
        uint k1 = BinaryPrimitives.ReadUInt32BigEndian(key[4..8]);
        uint k2 = BinaryPrimitives.ReadUInt32BigEndian(key[8..12]);
        uint k3 = BinaryPrimitives.ReadUInt32BigEndian(key[12..16]);

        byte[] padded = new byte[cipher.Length];
        ulong prevCipher = 0;
        ulong prevPlainXor = 0;
        for (int offset = 0; offset < cipher.Length; offset += 8)
        {
            ulong block = BinaryPrimitives.ReadUInt64BigEndian(cipher.Slice(offset, 8));
            ulong plainXor = TeaDecryptBlock(block ^ prevPlainXor, k0, k1, k2, k3);
            ulong decrypted = plainXor ^ prevCipher;
            BinaryPrimitives.WriteUInt64BigEndian(padded.AsSpan(offset, 8), decrypted);
            prevPlainXor = plainXor;
            prevCipher = block;
        }

        int pad = padded[0] & 0x07;
        int start = 1 + pad + 2;
        int end = padded.Length - 7;
        if (start > end) return false;
        for (int i = end; i < padded.Length; i++)
            if (padded[i] != 0) return false;

        plain = padded[start..end];
        return true;
    }

    private static ulong TeaEncryptBlock(ulong value, uint k0, uint k1, uint k2, uint k3)
    {
        uint y = (uint)(value >> 32);
        uint z = (uint)value;
        uint sum = 0;
        const uint Delta = 0x9E3779B9u;
        for (int i = 0; i < 16; i++)
        {
            sum += Delta;
            y += ((z << 4) + k0) ^ (z + sum) ^ ((z >> 5) + k1);
            z += ((y << 4) + k2) ^ (y + sum) ^ ((y >> 5) + k3);
        }
        return ((ulong)y << 32) | z;
    }

    private static ulong TeaDecryptBlock(ulong value, uint k0, uint k1, uint k2, uint k3)
    {
        uint y = (uint)(value >> 32);
        uint z = (uint)value;
        const uint Delta = 0x9E3779B9u;
        uint sum = unchecked(Delta * 16u);
        for (int i = 0; i < 16; i++)
        {
            z -= ((y << 4) + k2) ^ (y + sum) ^ ((y >> 5) + k3);
            y -= ((z << 4) + k0) ^ (z + sum) ^ ((z >> 5) + k1);
            sum -= Delta;
        }
        return ((ulong)y << 32) | z;
    }

    // Original libsodium ChaCha20-Poly1305 (8-byte nonce, 64-bit LE block counter, Poly1305 over aad || le64(aadLen) || ct || le64(ctLen)).
    internal static byte[] ChaCha20Poly1305OriginalEncrypt(ReadOnlySpan<byte> key32, ulong nonceLe64, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad = default)
    {
        if (key32.Length != 32) throw new ArgumentException("ChaCha20 key must be 32 bytes.", nameof(key32));
        byte[] output = new byte[plain.Length + 16];
        Span<byte> otkBlock = stackalloc byte[64];
        ChaCha20Block(key32, 0UL, nonceLe64, otkBlock);

        ChaCha20Xor(key32, 1UL, nonceLe64, plain, output.AsSpan(0, plain.Length));
        ComputeOriginalPoly1305Tag(otkBlock[..32], aad, output.AsSpan(0, plain.Length), output.AsSpan(plain.Length, 16));
        CryptographicOperations.ZeroMemory(otkBlock);
        return output;
    }

    internal static bool ChaCha20Poly1305OriginalDecrypt(ReadOnlySpan<byte> key32, ulong nonceLe64, ReadOnlySpan<byte> cipherAndTag, out byte[] plain, ReadOnlySpan<byte> aad = default)
    {
        plain = [];
        if (key32.Length != 32 || cipherAndTag.Length < 16) return false;
        int ctLen = cipherAndTag.Length - 16;
        ReadOnlySpan<byte> ct = cipherAndTag[..ctLen];
        ReadOnlySpan<byte> tag = cipherAndTag[ctLen..];

        Span<byte> otkBlock = stackalloc byte[64];
        ChaCha20Block(key32, 0UL, nonceLe64, otkBlock);
        Span<byte> expected = stackalloc byte[16];
        ComputeOriginalPoly1305Tag(otkBlock[..32], aad, ct, expected);
        CryptographicOperations.ZeroMemory(otkBlock);

        if (!CryptographicOperations.FixedTimeEquals(expected, tag)) return false;
        plain = new byte[ctLen];
        ChaCha20Xor(key32, 1UL, nonceLe64, ct, plain);
        return true;
    }

    private static void ChaCha20Xor(ReadOnlySpan<byte> key32, ulong initialCounter, ulong nonceLe64, ReadOnlySpan<byte> input, Span<byte> output)
    {
        Span<byte> block = stackalloc byte[64];
        ulong counter = initialCounter;
        int offset = 0;
        while (offset < input.Length)
        {
            ChaCha20Block(key32, counter++, nonceLe64, block);
            int chunk = Math.Min(64, input.Length - offset);
            for (int i = 0; i < chunk; i++)
                output[offset + i] = (byte)(input[offset + i] ^ block[i]);
            offset += chunk;
        }
        CryptographicOperations.ZeroMemory(block);
    }

    private static void ChaCha20Block(ReadOnlySpan<byte> key32, ulong counter, ulong nonceLe64, Span<byte> output64)
    {
        uint x0 = 0x61707865u, x1 = 0x3320646Eu, x2 = 0x79622D32u, x3 = 0x6B206574u;
        uint x4 = BinaryPrimitives.ReadUInt32LittleEndian(key32[0..4]);
        uint x5 = BinaryPrimitives.ReadUInt32LittleEndian(key32[4..8]);
        uint x6 = BinaryPrimitives.ReadUInt32LittleEndian(key32[8..12]);
        uint x7 = BinaryPrimitives.ReadUInt32LittleEndian(key32[12..16]);
        uint x8 = BinaryPrimitives.ReadUInt32LittleEndian(key32[16..20]);
        uint x9 = BinaryPrimitives.ReadUInt32LittleEndian(key32[20..24]);
        uint x10 = BinaryPrimitives.ReadUInt32LittleEndian(key32[24..28]);
        uint x11 = BinaryPrimitives.ReadUInt32LittleEndian(key32[28..32]);
        uint x12 = (uint)counter;
        uint x13 = (uint)(counter >> 32);
        uint x14 = (uint)nonceLe64;
        uint x15 = (uint)(nonceLe64 >> 32);

        uint s0 = x0, s1 = x1, s2 = x2, s3 = x3, s4 = x4, s5 = x5, s6 = x6, s7 = x7;
        uint s8 = x8, s9 = x9, s10 = x10, s11 = x11, s12 = x12, s13 = x13, s14 = x14, s15 = x15;

        for (int i = 0; i < 10; i++)
        {
            QuarterRound(ref x0, ref x4, ref x8, ref x12);
            QuarterRound(ref x1, ref x5, ref x9, ref x13);
            QuarterRound(ref x2, ref x6, ref x10, ref x14);
            QuarterRound(ref x3, ref x7, ref x11, ref x15);
            QuarterRound(ref x0, ref x5, ref x10, ref x15);
            QuarterRound(ref x1, ref x6, ref x11, ref x12);
            QuarterRound(ref x2, ref x7, ref x8, ref x13);
            QuarterRound(ref x3, ref x4, ref x9, ref x14);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(output64[0..4], x0 + s0);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[4..8], x1 + s1);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[8..12], x2 + s2);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[12..16], x3 + s3);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[16..20], x4 + s4);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[20..24], x5 + s5);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[24..28], x6 + s6);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[28..32], x7 + s7);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[32..36], x8 + s8);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[36..40], x9 + s9);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[40..44], x10 + s10);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[44..48], x11 + s11);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[48..52], x12 + s12);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[52..56], x13 + s13);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[56..60], x14 + s14);
        BinaryPrimitives.WriteUInt32LittleEndian(output64[60..64], x15 + s15);
    }

    private static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        a += b; d = BitOperations.RotateLeft(d ^ a, 16);
        c += d; b = BitOperations.RotateLeft(b ^ c, 12);
        a += b; d = BitOperations.RotateLeft(d ^ a, 8);
        c += d; b = BitOperations.RotateLeft(b ^ c, 7);
    }

    private ref struct Poly1305State
    {
        private readonly ulong _r0, _r1, _r2, _r3, _r4;
        private readonly ulong _s1, _s2, _s3, _s4;
        private readonly ReadOnlySpan<byte> _pad;
        private ulong _h0, _h1, _h2, _h3, _h4;
        private Span<byte> _buf;
        private int _buffered;

        public Poly1305State(ReadOnlySpan<byte> otk32, Span<byte> buf16)
        {
            uint t0 = BinaryPrimitives.ReadUInt32LittleEndian(otk32[0..4]) & 0x0FFFFFFFu;
            uint t1 = BinaryPrimitives.ReadUInt32LittleEndian(otk32[4..8]) & 0x0FFFFFFCu;
            uint t2 = BinaryPrimitives.ReadUInt32LittleEndian(otk32[8..12]) & 0x0FFFFFFCu;
            uint t3 = BinaryPrimitives.ReadUInt32LittleEndian(otk32[12..16]) & 0x0FFFFFFCu;

            _r0 = t0 & 0x3FFFFFFu;
            _r1 = ((t0 >> 26) | (t1 << 6)) & 0x3FFFFFFu;
            _r2 = ((t1 >> 20) | (t2 << 12)) & 0x3FFFFFFu;
            _r3 = ((t2 >> 14) | (t3 << 18)) & 0x3FFFFFFu;
            _r4 = t3 >> 8;

            _s1 = _r1 * 5;
            _s2 = _r2 * 5;
            _s3 = _r3 * 5;
            _s4 = _r4 * 5;

            _pad = otk32[16..32];
            _buf = buf16;
            _buffered = 0;
            _h0 = _h1 = _h2 = _h3 = _h4 = 0;
        }

        public void Update(ReadOnlySpan<byte> data)
        {
            if (_buffered > 0)
            {
                int need = 16 - _buffered;
                if (data.Length < need)
                {
                    data.CopyTo(_buf.Slice(_buffered));
                    _buffered += data.Length;
                    return;
                }
                data[..need].CopyTo(_buf.Slice(_buffered));
                ProcessBlock(_buf, 16);
                _buffered = 0;
                data = data[need..];
            }

            while (data.Length >= 16)
            {
                ProcessBlock(data, 16);
                data = data[16..];
            }

            if (!data.IsEmpty)
            {
                data.CopyTo(_buf);
                _buffered = data.Length;
            }
        }

        private void ProcessBlock(ReadOnlySpan<byte> block, int len)
        {
            uint m0, m1, m2, m3, hibit;
            if (len == 16)
            {
                m0 = BinaryPrimitives.ReadUInt32LittleEndian(block[0..4]);
                m1 = BinaryPrimitives.ReadUInt32LittleEndian(block[4..8]);
                m2 = BinaryPrimitives.ReadUInt32LittleEndian(block[8..12]);
                m3 = BinaryPrimitives.ReadUInt32LittleEndian(block[12..16]);
                hibit = 1u << 24;
            }
            else
            {
                Span<byte> tail = stackalloc byte[16];
                tail.Clear();
                block[..len].CopyTo(tail);
                tail[len] = 1;
                m0 = BinaryPrimitives.ReadUInt32LittleEndian(tail[0..4]);
                m1 = BinaryPrimitives.ReadUInt32LittleEndian(tail[4..8]);
                m2 = BinaryPrimitives.ReadUInt32LittleEndian(tail[8..12]);
                m3 = BinaryPrimitives.ReadUInt32LittleEndian(tail[12..16]);
                hibit = 0;
            }

            _h0 += m0 & 0x3FFFFFFu;
            _h1 += ((m0 >> 26) | (m1 << 6)) & 0x3FFFFFFu;
            _h2 += ((m1 >> 20) | (m2 << 12)) & 0x3FFFFFFu;
            _h3 += ((m2 >> 14) | (m3 << 18)) & 0x3FFFFFFu;
            _h4 += (m3 >> 8) | hibit;

            ulong d0 = _h0 * _r0 + _h1 * _s4 + _h2 * _s3 + _h3 * _s2 + _h4 * _s1;
            ulong d1 = _h0 * _r1 + _h1 * _r0 + _h2 * _s4 + _h3 * _s3 + _h4 * _s2;
            ulong d2 = _h0 * _r2 + _h1 * _r1 + _h2 * _r0 + _h3 * _s4 + _h4 * _s3;
            ulong d3 = _h0 * _r3 + _h1 * _r2 + _h2 * _r1 + _h3 * _r0 + _h4 * _s4;
            ulong d4 = _h0 * _r4 + _h1 * _r3 + _h2 * _r2 + _h3 * _r1 + _h4 * _r0;

            ulong c = d0 >> 26; _h0 = d0 & 0x3FFFFFFUL;
            d1 += c; c = d1 >> 26; _h1 = d1 & 0x3FFFFFFUL;
            d2 += c; c = d2 >> 26; _h2 = d2 & 0x3FFFFFFUL;
            d3 += c; c = d3 >> 26; _h3 = d3 & 0x3FFFFFFUL;
            d4 += c; c = d4 >> 26; _h4 = d4 & 0x3FFFFFFUL;
            _h0 += c * 5; c = _h0 >> 26; _h0 &= 0x3FFFFFFUL;
            _h1 += c;
        }

        public void Finish(Span<byte> tag16)
        {
            if (_buffered > 0)
            {
                ProcessBlock(_buf, _buffered);
                _buffered = 0;
            }

            ulong c = _h1 >> 26; _h1 &= 0x3FFFFFFUL;
            _h2 += c; c = _h2 >> 26; _h2 &= 0x3FFFFFFUL;
            _h3 += c; c = _h3 >> 26; _h3 &= 0x3FFFFFFUL;
            _h4 += c; c = _h4 >> 26; _h4 &= 0x3FFFFFFUL;
            _h0 += c * 5; c = _h0 >> 26; _h0 &= 0x3FFFFFFUL;
            _h1 += c;

            ulong g0 = _h0 + 5; c = g0 >> 26; g0 &= 0x3FFFFFFUL;
            ulong g1 = _h1 + c; c = g1 >> 26; g1 &= 0x3FFFFFFUL;
            ulong g2 = _h2 + c; c = g2 >> 26; g2 &= 0x3FFFFFFUL;
            ulong g3 = _h3 + c; c = g3 >> 26; g3 &= 0x3FFFFFFUL;
            ulong g4 = unchecked(_h4 + c - (1UL << 26));

            ulong mask = unchecked((g4 >> 63) - 1UL);
            g0 &= mask; g1 &= mask; g2 &= mask; g3 &= mask; g4 &= mask;
            mask = ~mask;
            _h0 = (_h0 & mask) | g0;
            _h1 = (_h1 & mask) | g1;
            _h2 = (_h2 & mask) | g2;
            _h3 = (_h3 & mask) | g3;
            _h4 = (_h4 & mask) | g4;

            ulong f0 = (_h0 | (_h1 << 26)) & 0xFFFFFFFFUL;
            ulong f1 = ((_h1 >> 6) | (_h2 << 20)) & 0xFFFFFFFFUL;
            ulong f2 = ((_h2 >> 12) | (_h3 << 14)) & 0xFFFFFFFFUL;
            ulong f3 = ((_h3 >> 18) | (_h4 << 8)) & 0xFFFFFFFFUL;

            f0 += BinaryPrimitives.ReadUInt32LittleEndian(_pad[0..4]);
            f1 += BinaryPrimitives.ReadUInt32LittleEndian(_pad[4..8]) + (f0 >> 32);
            f2 += BinaryPrimitives.ReadUInt32LittleEndian(_pad[8..12]) + (f1 >> 32);
            f3 += BinaryPrimitives.ReadUInt32LittleEndian(_pad[12..16]) + (f2 >> 32);

            BinaryPrimitives.WriteUInt32LittleEndian(tag16[0..4], (uint)f0);
            BinaryPrimitives.WriteUInt32LittleEndian(tag16[4..8], (uint)f1);
            BinaryPrimitives.WriteUInt32LittleEndian(tag16[8..12], (uint)f2);
            BinaryPrimitives.WriteUInt32LittleEndian(tag16[12..16], (uint)f3);
        }
    }

    private static void ComputeOriginalPoly1305Tag(ReadOnlySpan<byte> otk32, ReadOnlySpan<byte> aad, ReadOnlySpan<byte> ct, Span<byte> tag16)
    {
        // Feed MAC input: aad || le64(aad.Length) || ct || le64(ct.Length) with NO 16-byte padding, stack-only.
        Span<byte> buf16 = stackalloc byte[16];
        Span<byte> lenBuf = stackalloc byte[8];
        var poly = new Poly1305State(otk32, buf16);
        if (!aad.IsEmpty) poly.Update(aad);
        BinaryPrimitives.WriteUInt64LittleEndian(lenBuf, (ulong)aad.Length);
        poly.Update(lenBuf);
        if (!ct.IsEmpty) poly.Update(ct);
        BinaryPrimitives.WriteUInt64LittleEndian(lenBuf, (ulong)ct.Length);
        poly.Update(lenBuf);
        poly.Finish(tag16);
    }

    internal static byte[] PackRelayControlPacket(WeTypeWire c2sPkt)
    {
        byte[] proto = c2sPkt.Encode();
        byte[] framed = new byte[5 + proto.Length];
        framed[0] = ControlMagicCrc;
        BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(1, 4), Crc32(proto));
        proto.CopyTo(framed.AsSpan(5));
        return framed;
    }

    internal static bool TryUnpackRelayControlPacket(ReadOnlySpan<byte> datagram, out WeTypeWire packet)
    {
        packet = new WeTypeWire();
        if (datagram.Length < 2) return false;
        ReadOnlySpan<byte> body;
        if (datagram[0] == ControlMagicCrc)
        {
            if (datagram.Length < 6) return false;
            uint expected = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(1, 4));
            body = datagram[5..];
            if (Crc32(body) != expected) return false;
        }
        else if (datagram[0] is 0xD0 or 0xD1)
        {
            body = datagram[1..];
        }
        else return false;

        try
        {
            packet = WeTypeWire.Parse(body);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
        {
            return false;
        }
    }

    internal static byte[] PackTcpFrame(ReadOnlySpan<byte> inner)
    {
        byte[] framed = new byte[9 + inner.Length];
        framed[0] = TcpFrameMagic;
        BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(1, 4), (uint)(inner.Length + 8));
        BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(5, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(7, 2), 1);
        inner.CopyTo(framed.AsSpan(9));
        return framed;
    }

    internal static byte[] PackLiveCloud96(ulong roomId, ulong roomKey, ReadOnlySpan<byte> encryptKey,
        ushort memberId, ushort sn, ushort dataTypeSeq, byte connId, ReadOnlySpan<byte> payload,
        byte liveTypeNibble = LiveCloudNibbleMpRudp, byte flags = 0, byte subFlag = 0)
    {
        byte typeByte = (byte)((liveTypeNibble << 4) | (flags & 0x0F));
        byte nonceTypeByte = (typeByte & 0xF0) == 0x60 ? (byte)((typeByte & 0x0F) | 0x20) : typeByte;
        ulong nonce = unchecked(roomKey + ((ulong)nonceTypeByte << 32) + dataTypeSeq);

        byte[] innerPlain = new byte[2 + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(innerPlain.AsSpan(0, 2), memberId);
        payload.CopyTo(innerPlain.AsSpan(2));
        byte[] cipher = ChaCha20Poly1305OriginalEncrypt(encryptKey, nonce, innerPlain);

        byte[] packet = new byte[19 + cipher.Length];
        packet[0] = DataMagicLiveCloud96;
        packet[1] = 19;
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(2, 8), roomId);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(10, 2), memberId);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(12, 2), sn);
        packet[14] = typeByte;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(15, 2), dataTypeSeq);
        packet[17] = subFlag;
        packet[18] = connId;
        cipher.CopyTo(packet.AsSpan(19));
        return packet;
    }

    internal static bool TryUnpackRelayData(ReadOnlySpan<byte> packet, ulong roomKey, ReadOnlySpan<byte> encryptKey,
        uint selfMemberId, out byte dataType, out ushort senderMemberId, out byte[] payload)
    {
        dataType = 0;
        senderMemberId = 0;
        payload = [];
        if (packet.Length < 16 || encryptKey.Length != 32) return false;

        byte magic = packet[0];
        if (magic == DataMagicLiveCloud96)
        {
            if (packet.Length < 19 + 18) return false;
            int headerLen = packet[1];
            if (headerLen < 19 || headerLen + 18 > packet.Length) return false;
            ushort headerMember = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(10, 2));
            byte typeByte = packet[14];
            ushort seq = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(15, 2));
            ulong nonce = unchecked(roomKey + ((ulong)typeByte << 32) + seq);
            if (!ChaCha20Poly1305OriginalDecrypt(encryptKey, nonce, packet[headerLen..], out var plain) || plain.Length < 3)
                return false;
            ushort innerMember = BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(0, 2));
            if (innerMember != headerMember || innerMember == selfMemberId) return false;
            dataType = MapLiveCloudNibbleToDataType((byte)(typeByte >> 4));
            senderMemberId = innerMember;
            payload = plain[2..];
            return dataType != 0;
        }

        if (magic == DataMagicLiveCloud98)
        {
            if (packet.Length < 21 + 18) return false;
            int headerLen = packet[1];
            if (headerLen < 21 || headerLen + 18 > packet.Length) return false;
            ushort headerMember = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(10, 2));
            byte typeByte = packet[14];
            uint seq = BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(15, 4));
            ulong nonce = unchecked(roomKey + ((ulong)typeByte << 32) + seq);
            if (!ChaCha20Poly1305OriginalDecrypt(encryptKey, nonce, packet[headerLen..], out var plain) || plain.Length < 3)
                return false;
            ushort innerMember = BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(0, 2));
            if (innerMember != headerMember || innerMember == selfMemberId) return false;
            dataType = MapLiveCloudNibbleToDataType((byte)(typeByte >> 4));
            senderMemberId = innerMember;
            payload = plain[2..];
            return dataType != 0;
        }

        if (magic == DataMagicChaChaNew97)
        {
            if (packet.Length < 17 + 17) return false;
            int headerLen = packet[1];
            if (headerLen < 17 || headerLen + 17 > packet.Length) return false;
            byte member = (byte)(packet[10] & 0x7F);
            if (member == selfMemberId) return false;
            byte dt = packet[14];
            ushort seq = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(15, 2));
            ulong nonce = unchecked(roomKey + ((ulong)dt << 32) + seq);
            if (!ChaCha20Poly1305OriginalDecrypt(encryptKey, nonce, packet[headerLen..], out var plain) || plain.Length == 0)
                return false;
            dataType = dt;
            senderMemberId = member;
            payload = plain;
            return true;
        }

        if (magic == DataMagicChaChaV3)
        {
            if (packet.Length < 15 + 17) return false;
            byte member = (byte)(packet[11] & 0x7F);
            if (member == selfMemberId) return false;
            byte dt = packet[12];
            ushort seq = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(13, 2));
            ulong nonce = unchecked(roomKey + ((ulong)dt << 32) + seq);
            if (!ChaCha20Poly1305OriginalDecrypt(encryptKey, nonce, packet[15..], out var plain) || plain.Length == 0)
                return false;
            dataType = dt;
            senderMemberId = member;
            payload = plain;
            return true;
        }

        return false;
    }

    private static byte MapLiveCloudNibbleToDataType(byte nibble) => nibble switch
    {
        1 => 0x76,
        2 => 0x77,
        3 => 0x93,
        4 => 0x83,
        5 => DataTypeMpRudp,
        6 => 0x79,
        7 => 0x84,
        _ => 0
    };
}
