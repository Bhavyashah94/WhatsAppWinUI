namespace WhatsApp.Calling;

public sealed record AudioFrame(
    byte[] EncodedPayload,
    uint SampleRate = 16_000,
    int DurationMs = 20,
    bool IsDtx = false);

public sealed record VideoFrame(
    byte[] AnnexBOrAccessUnit,
    uint Timestamp90k,
    bool IsKeyframe = false,
    byte Orientation = 0);

/// <summary>
/// Codec-agnostic audio seam so <see cref="CallEngine"/> stays pure Sans-I/O and hardware-free
/// while native/managed codecs (Concentus Opus, WASAPI, MediaFoundation) plug in cleanly in CLI/Desktop.
/// </summary>
public interface IAudioCodec
{
    string Name { get; }
    byte[] EncodePcm16(ReadOnlySpan<short> pcm16Mono);
    short[] DecodePcm16(ReadOnlySpan<byte> encodedPayload);
}

public interface IVideoCodec
{
    string Name { get; }
    byte[] EncodeFrame(ReadOnlySpan<byte> rawFrame, bool forceKeyframe);
    byte[] DecodeAccessUnit(ReadOnlySpan<byte> accessUnit);
}

public sealed class PassThroughAudioCodec : IAudioCodec
{
    public string Name => "passthrough-opus";

    public byte[] EncodePcm16(ReadOnlySpan<short> pcm16Mono)
    {
        byte[] bytes = new byte[pcm16Mono.Length * 2];
        for (int i = 0; i < pcm16Mono.Length; i++)
        {
            bytes[i * 2] = (byte)(pcm16Mono[i] & 0xFF);
            bytes[i * 2 + 1] = (byte)((pcm16Mono[i] >> 8) & 0xFF);
        }
        return bytes;
    }

    public short[] DecodePcm16(ReadOnlySpan<byte> encodedPayload)
    {
        short[] pcm = new short[encodedPayload.Length / 2];
        for (int i = 0; i < pcm.Length; i++)
        {
            pcm[i] = (short)(encodedPayload[i * 2] | (encodedPayload[i * 2 + 1] << 8));
        }
        return pcm;
    }
}

public sealed class JitterBuffer
{
    private readonly SortedDictionary<long, byte[]> _frames = new();
    private readonly int _maxDepth;
    private bool _hasRefSeq;
    private long _refExtSeq;

    public JitterBuffer(int maxDepth = 50)
    {
        _maxDepth = Math.Max(4, maxDepth);
    }

    public int Count => _frames.Count;

    public void Push(ushort seq, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        long extSeq;
        if (!_hasRefSeq)
        {
            extSeq = seq;
            _refExtSeq = extSeq;
            _hasRefSeq = true;
        }
        else
        {
            short delta = (short)(ushort)(seq - (ushort)(_refExtSeq & 0xFFFF));
            extSeq = _refExtSeq + delta;
            if (extSeq > _refExtSeq)
            {
                _refExtSeq = extSeq;
            }
        }

        _frames[extSeq] = payload;
        while (_frames.Count > _maxDepth)
        {
            long oldest = _frames.Keys.First();
            _frames.Remove(oldest);
        }
    }

    public bool TryPopNext(out ushort seq, out byte[] payload)
    {
        if (_frames.Count == 0)
        {
            seq = 0;
            payload = Array.Empty<byte>();
            return false;
        }
        long extSeq = _frames.Keys.First();
        seq = (ushort)(extSeq & 0xFFFF);
        payload = _frames[extSeq];
        _frames.Remove(extSeq);
        return true;
    }
}

/// <summary>
/// H.264 Annex-B / FU-A / STAP-A packetization, depacketization &amp; IDR keyframe detection for WhatsApp video calls.
/// </summary>
public static class H264Packetizer
{
    public const int MaxMtuPayload = 1150;
    private const int NaluTypeIdr = 5;
    private const int NaluTypeStapA = 24;
    private const int NaluTypeFuA = 28;

    public static bool ContainsIdr(ReadOnlySpan<byte> accessUnit)
    {
        if (accessUnit.IsEmpty)
        {
            return false;
        }

        bool hasStartCode = false;
        for (int i = 0; i + 3 < accessUnit.Length; i++)
        {
            if (accessUnit[i] == 0 && accessUnit[i + 1] == 0)
            {
                if (accessUnit[i + 2] == 1)
                {
                    hasStartCode = true;
                    if ((accessUnit[i + 3] & 0x1F) == NaluTypeIdr)
                    {
                        return true;
                    }
                }
                else if (accessUnit[i + 2] == 0 && i + 4 < accessUnit.Length && accessUnit[i + 3] == 1)
                {
                    hasStartCode = true;
                    if ((accessUnit[i + 4] & 0x1F) == NaluTypeIdr)
                    {
                        return true;
                    }
                }
            }
        }

        if (hasStartCode)
        {
            return false;
        }

        byte nalType = (byte)(accessUnit[0] & 0x1F);
        if (nalType == NaluTypeIdr)
        {
            return true;
        }

        if (nalType == NaluTypeFuA)
        {
            return accessUnit.Length >= 2 && (accessUnit[1] & 0x1F) == NaluTypeIdr;
        }

        if (nalType == NaluTypeStapA)
        {
            int pos = 1;
            while (pos + 2 <= accessUnit.Length)
            {
                int naluLen = (accessUnit[pos] << 8) | accessUnit[pos + 1];
                pos += 2;
                if (naluLen <= 0 || pos + naluLen > accessUnit.Length)
                {
                    break;
                }
                if ((accessUnit[pos] & 0x1F) == NaluTypeIdr)
                {
                    return true;
                }
                pos += naluLen;
            }
        }

        return false;
    }

    public static IReadOnlyList<byte[]> PacketizeNalu(ReadOnlySpan<byte> nalu, int maxFragmentBytes = MaxMtuPayload)
    {
        if (nalu.IsEmpty)
        {
            return Array.Empty<byte[]>();
        }

        if (nalu.Length <= maxFragmentBytes)
        {
            return [nalu.ToArray()];
        }

        var packets = new List<byte[]>();
        if (TrySplitAnnexBNalus(nalu, out List<(int Offset, int Length)>? slices))
        {
            foreach ((int offset, int length) in slices)
            {
                if (length > 0)
                {
                    PacketizeSingleNalu(nalu.Slice(offset, length), maxFragmentBytes, packets);
                }
            }
            return packets;
        }

        PacketizeSingleNalu(nalu, maxFragmentBytes, packets);
        return packets;
    }

    private static void PacketizeSingleNalu(ReadOnlySpan<byte> nalu, int maxFragmentBytes, List<byte[]> packets)
    {
        if (nalu.Length <= maxFragmentBytes || nalu.Length <= 1)
        {
            packets.Add(nalu.ToArray());
            return;
        }

        byte naluHeader = nalu[0];
        byte fNri = (byte)(naluHeader & 0xE0);
        byte nalType = (byte)(naluHeader & 0x1F);
        ReadOnlySpan<byte> body = nalu[1..];
        int chunkMax = Math.Max(64, maxFragmentBytes - 2);

        int offset = 0;
        bool first = true;
        while (offset < body.Length)
        {
            int take = Math.Min(chunkMax, body.Length - offset);
            bool last = offset + take >= body.Length;

            byte[] frag = new byte[2 + take];
            frag[0] = (byte)(fNri | NaluTypeFuA);
            frag[1] = (byte)((first ? 0x80 : 0x00) | (last ? 0x40 : 0x00) | nalType);
            body.Slice(offset, take).CopyTo(frag.AsSpan(2));
            packets.Add(frag);

            first = false;
            offset += take;
        }
    }

    private static bool TrySplitAnnexBNalus(ReadOnlySpan<byte> data, out List<(int Offset, int Length)> slices)
    {
        slices = new List<(int, int)>();
        int naluStart = -1;

        for (int i = 0; i + 2 < data.Length; i++)
        {
            int scLen = 0;
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    scLen = 3;
                }
                else if (i + 3 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    scLen = 4;
                }
            }

            if (scLen > 0)
            {
                if (naluStart >= 0)
                {
                    slices.Add((naluStart, i - naluStart));
                }
                naluStart = i + scLen;
                i += scLen - 1;
            }
        }

        if (naluStart < 0)
        {
            return false;
        }

        if (naluStart < data.Length)
        {
            slices.Add((naluStart, data.Length - naluStart));
        }

        return slices.Count > 0;
    }
}

/// <summary>
/// Reassembles RFC 6184 H.264 RTP payloads (single NALU, STAP-A, and FU-A) into Annex-B access units.
/// </summary>
public sealed class H264Depacketizer
{
    private const int MaxReassembledBytes = 4 * 1024 * 1024;
    private static ReadOnlySpan<byte> AnnexBStartCode => [0x00, 0x00, 0x00, 0x01];

    private readonly MemoryStream _fuBuffer = new();
    private bool _fuInProgress;
    private ushort _fuExpectedSeq;
    private uint _fuTimestamp;

    public byte[]? Push(ushort seq, uint timestamp90k, ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        byte nalType = (byte)(payload[0] & 0x1F);
        if (nalType == 28) // FU-A
        {
            return HandleFuA(seq, timestamp90k, payload);
        }

        ResetFuA();

        if (nalType == 24) // STAP-A
        {
            return HandleStapA(payload);
        }

        return payload.ToArray();
    }

    public void Reset() => ResetFuA();

    private byte[]? HandleFuA(ushort seq, uint timestamp90k, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2)
        {
            ResetFuA();
            return null;
        }

        byte fNri = (byte)(payload[0] & 0xE0);
        byte fuHeader = payload[1];
        bool isStart = (fuHeader & 0x80) != 0;
        bool isEnd = (fuHeader & 0x40) != 0;
        byte nalType = (byte)(fuHeader & 0x1F);

        if (isStart)
        {
            ResetFuA();
            _fuBuffer.Write(AnnexBStartCode);
            _fuBuffer.WriteByte((byte)(fNri | nalType));
            _fuBuffer.Write(payload[2..]);
            _fuInProgress = true;
            _fuExpectedSeq = (ushort)(seq + 1);
            _fuTimestamp = timestamp90k;
        }
        else
        {
            if (!_fuInProgress || timestamp90k != _fuTimestamp || seq != _fuExpectedSeq)
            {
                ResetFuA();
                return null;
            }

            if (_fuBuffer.Length + payload.Length - 2 > MaxReassembledBytes)
            {
                ResetFuA();
                return null;
            }

            _fuBuffer.Write(payload[2..]);
            _fuExpectedSeq = (ushort)(seq + 1);
        }

        if (isEnd)
        {
            byte[] complete = _fuBuffer.ToArray();
            ResetFuA();
            return complete;
        }

        return null;
    }

    private static byte[]? HandleStapA(ReadOnlySpan<byte> payload)
    {
        using var ms = new MemoryStream(payload.Length + 16);
        int pos = 1;
        while (pos + 2 <= payload.Length)
        {
            int naluLen = (payload[pos] << 8) | payload[pos + 1];
            pos += 2;
            if (naluLen <= 0 || pos + naluLen > payload.Length)
            {
                return null;
            }
            ms.Write(AnnexBStartCode);
            ms.Write(payload.Slice(pos, naluLen));
            pos += naluLen;
        }

        return pos == payload.Length && ms.Length > 0 ? ms.ToArray() : null;
    }

    private void ResetFuA()
    {
        _fuInProgress = false;
        _fuBuffer.SetLength(0);
    }
}
