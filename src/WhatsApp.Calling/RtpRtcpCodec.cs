using System.Buffers.Binary;

namespace WhatsApp.Calling;

public readonly record struct VideoRtpExtension(
    byte MediaFrameInfo,
    ushort InitialBandwidth,
    short ShortOffset,
    ushort TransportSequence)
{
    public void EncodeInto(Span<byte> dest12)
    {
        dest12[0] = 0x30;
        dest12[1] = MediaFrameInfo;
        dest12[2] = 0x51;
        BinaryPrimitives.WriteUInt16BigEndian(dest12[3..5], InitialBandwidth);
        dest12[5] = 0x61;
        BinaryPrimitives.WriteInt16BigEndian(dest12[6..8], ShortOffset);
        dest12[8] = 0x91;
        BinaryPrimitives.WriteUInt16BigEndian(dest12[9..11], TransportSequence);
        dest12[11] = 0x00;
    }
}

public sealed record RtpHeader(
    bool Marker,
    byte PayloadType,
    ushort SequenceNumber,
    uint Timestamp,
    uint Ssrc,
    uint? ExtensionWord = null,
    VideoRtpExtension? VideoExtension = null,
    bool Padding = false,
    uint[]? Csrcs = null)
{
    public int ByteSize =>
        (Csrcs?.Length ?? 0) * 4 +
        (VideoExtension.HasValue
            ? RtpRtcpCodec.VideoRtpHeaderSize
            : (ExtensionWord.HasValue ? RtpRtcpCodec.RtpHeaderDtxSize : RtpRtcpCodec.RtpHeaderSpeechSize));
}

public sealed record RtcpSenderStats(
    uint PacketsSent,
    uint OctetsSent,
    uint RtpTimestamp);

public readonly record struct RtcpReportBlock(
    uint Ssrc,
    byte FractionLost,
    int CumulativeLost,
    uint ExtendedHighestSeq,
    uint Jitter,
    uint LastSr,
    uint DelaySinceLastSr);

public sealed record RtcpFeedback(
    byte PacketType,
    byte Fmt,
    uint SenderSsrc,
    uint MediaSsrc,
    byte[] Fci);

public sealed record RtcpSummary(
    IReadOnlyList<byte> PacketTypes,
    uint SenderSsrc,
    IReadOnlyList<uint> ReferencedSsrcs,
    IReadOnlyList<RtcpFeedback> Feedback);

/// <summary>
/// WhatsApp RTP / WARP (<c>0xdebe</c> extension) &amp; RTCP (SR/SDES/PLI/compact 208/209) codecs
/// matching <c>wacore/src/voip/{rtp,rtcp}.rs</c>.
/// </summary>
public static class RtpRtcpCodec
{
    public const byte PayloadTypeOpus = 111;
    public const byte PayloadTypeWhatsAppAudio = 120;
    public const byte PayloadTypeMlow = PayloadTypeWhatsAppAudio;
    public const byte PayloadTypeMlowRed = 121;
    public const byte PayloadTypeH264 = 97;
    public const byte PayloadTypeAppData = 119;
    public const uint VideoClockRate = 90_000;
    public const ushort WhatsAppExtensionProfile = 0xDEBE;
    public const uint WhatsAppDtxExtensionWord = 0x3001_0000;
    public const uint WhatsAppPiggybackExtensionWord = 0x3001_0000;
    public const int RtpFixedHeaderLen = 12;
    public const int RtpHeaderSpeechSize = 16;
    public const int RtpHeaderDtxSize = 20;
    public const int VideoRtpHeaderSize = 28;
    public const byte VideoMediaFrameInfoIdr = 0x08;
    public const byte VideoMediaFrameInfoDelta = 0x00;

    public const byte RtcpPtSr = 200;
    public const byte RtcpPtRr = 201;
    public const byte RtcpPtSdes = 202;
    public const byte RtcpPtBye = 203;
    public const byte RtcpPtRtpFb = 205;
    public const byte RtcpPtPsFb = 206;
    public const byte RtcpPtCompact208 = 208;
    public const byte RtcpPtCompact209 = 209;
    public const byte RtcpRtpFbNack = 1;
    public const byte RtcpPsFbPli = 1;
    public const byte RtcpPsFbFir = 4;
    public const byte RtcpPsFbAfb = 15;
    public const int RtcpHeaderLen = 8;
    public const int WhatsAppRtcpCnameLen = 18;
    private const ulong NtpUnixOffsetSecs = 2_208_988_800UL;

    public static bool IsRtpPacket(ReadOnlySpan<byte> data) =>
        data.Length >= RtpFixedHeaderLen && ((data[0] >> 6) & 0x03) == 2 && (data[1] & 0x7F) is < 64 or > 95;

    public static bool IsRtcpPacket(ReadOnlySpan<byte> data) =>
        data.Length >= RtcpHeaderLen && ((data[0] >> 6) & 0x03) == 2 && data[1] is >= 192 and <= 223;

    public static int? GetRtpHeaderByteLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < RtpFixedHeaderLen || ((data[0] >> 6) & 0x03) != 2)
        {
            return null;
        }
        int cc = data[0] & 0x0F;
        int len = RtpFixedHeaderLen + cc * 4;
        if (data.Length < len) return null;

        if (((data[0] >> 4) & 1) == 1)
        {
            if (data.Length < len + 4) return null;
            int extWords = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(len + 2, 2));
            len += 4 + extWords * 4;
            if (data.Length < len) return null;
        }
        return len;
    }

    public static byte[] EncodeRtpHeader(RtpHeader h)
    {
        int csrcCount = h.Csrcs?.Length ?? 0;
        if (csrcCount > 15)
        {
            throw new ArgumentOutOfRangeException(nameof(h), "RTP header supports at most 15 CSRCs.");
        }

        byte[] b = new byte[h.ByteSize];
        b[0] = (byte)(0x80 | (h.Padding ? 0x20 : 0x00) | 0x10 | csrcCount); // V=2, P, X=1, CC
        b[1] = (byte)((h.Marker ? 0x80 : 0x00) | (h.PayloadType & 0x7F));
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), h.SequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(4, 4), h.Timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8, 4), h.Ssrc);

        int offset = RtpFixedHeaderLen;
        if (h.Csrcs is { Length: > 0 } csrcs)
        {
            foreach (uint csrc in csrcs)
            {
                BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(offset, 4), csrc);
                offset += 4;
            }
        }

        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(offset, 2), WhatsAppExtensionProfile);
        if (h.VideoExtension is { } vx)
        {
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(offset + 2, 2), 3);
            vx.EncodeInto(b.AsSpan(offset + 4, 12));
        }
        else if (h.ExtensionWord is uint word)
        {
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(offset + 2, 2), 1);
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(offset + 4, 4), word);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(offset + 2, 2), 0);
        }
        return b;
    }

    public static RtpHeader? ParseRtpHeader(ReadOnlySpan<byte> data)
    {
        if (GetRtpHeaderByteLength(data) is not int headerLen || data.Length < headerLen)
        {
            return null;
        }
        bool padding = (data[0] & 0x20) != 0;
        bool hasExt = ((data[0] >> 4) & 1) == 1;
        int cc = data[0] & 0x0F;
        bool marker = (data[1] & 0x80) != 0;
        byte pt = (byte)(data[1] & 0x7F);
        ushort seq = BinaryPrimitives.ReadUInt16BigEndian(data[2..4]);
        uint ts = BinaryPrimitives.ReadUInt32BigEndian(data[4..8]);
        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(data[8..12]);

        uint[]? csrcs = null;
        int offset = RtpFixedHeaderLen;
        if (cc > 0)
        {
            csrcs = new uint[cc];
            for (int i = 0; i < cc; i++)
            {
                csrcs[i] = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
                offset += 4;
            }
        }

        uint? extensionWord = null;
        VideoRtpExtension? videoExtension = null;
        if (hasExt)
        {
            ushort extProfile = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
            ushort extWords = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 2, 2));
            if (extProfile == WhatsAppExtensionProfile)
            {
                ReadOnlySpan<byte> extData = data.Slice(offset + 4, extWords * 4);
                if (extWords == 1)
                {
                    extensionWord = BinaryPrimitives.ReadUInt32BigEndian(extData);
                }
                else if (extWords == 3 && extData[0] == 0x30 && extData[2] == 0x51 && extData[5] == 0x61 && extData[8] == 0x91)
                {
                    videoExtension = new VideoRtpExtension(
                        extData[1],
                        BinaryPrimitives.ReadUInt16BigEndian(extData[3..5]),
                        BinaryPrimitives.ReadInt16BigEndian(extData[6..8]),
                        BinaryPrimitives.ReadUInt16BigEndian(extData[9..11]));
                }
            }
        }

        return new RtpHeader(marker, pt, seq, ts, ssrc, extensionWord, videoExtension, padding, csrcs);
    }

    public static bool TryStripRtpPadding(bool hasPadding, ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> unpadded)
    {
        if (!hasPadding)
        {
            unpadded = payload;
            return true;
        }
        if (payload.IsEmpty)
        {
            unpadded = default;
            return false;
        }
        byte padLen = payload[^1];
        if (padLen == 0 || padLen > payload.Length)
        {
            unpadded = default;
            return false;
        }
        unpadded = payload[..^padLen];
        return true;
    }

    public static bool TryStripRtpPadding(ReadOnlySpan<byte> rtpPacket, int headerLength, out ReadOnlySpan<byte> unpaddedPayload)
    {
        if (headerLength < RtpFixedHeaderLen || rtpPacket.Length < headerLength)
        {
            unpaddedPayload = default;
            return false;
        }
        return TryStripRtpPadding((rtpPacket[0] & 0x20) != 0, rtpPacket[headerLength..], out unpaddedPayload);
    }

    public static byte[] BuildSenderReport(uint localSsrc, RtcpSenderStats stats, ulong nowMs) =>
        BuildSenderReport(localSsrc, stats, nowMs, ReadOnlySpan<RtcpReportBlock>.Empty);

    public static byte[] BuildSenderReport(uint localSsrc, RtcpSenderStats stats, ulong nowMs, ReadOnlySpan<RtcpReportBlock> reportBlocks)
    {
        if (reportBlocks.Length > 31)
        {
            throw new ArgumentOutOfRangeException(nameof(reportBlocks), "RTCP SR supports at most 31 report blocks.");
        }

        int totalLen = 28 + reportBlocks.Length * 24;
        byte[] buf = new byte[totalLen];
        buf[0] = (byte)(0x80 | reportBlocks.Length); // V=2, RC
        buf[1] = RtcpPtSr;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)((totalLen / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), localSsrc);

        uint ntpSec = unchecked((uint)((nowMs / 1000UL) + NtpUnixOffsetSecs));
        uint ntpFrac = unchecked((uint)(((nowMs % 1000UL) / 1000.0) * 4_294_967_296.0));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), ntpSec);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), ntpFrac);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), stats.RtpTimestamp);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), stats.PacketsSent);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(24, 4), stats.OctetsSent);
        WriteReportBlocks(buf.AsSpan(28), reportBlocks);
        return buf;
    }

    public static byte[] BuildReceiverReport(uint localSsrc, ReadOnlySpan<RtcpReportBlock> reportBlocks)
    {
        if (reportBlocks.Length > 31)
        {
            throw new ArgumentOutOfRangeException(nameof(reportBlocks), "RTCP RR supports at most 31 report blocks.");
        }

        int totalLen = 8 + reportBlocks.Length * 24;
        byte[] buf = new byte[totalLen];
        buf[0] = (byte)(0x80 | reportBlocks.Length);
        buf[1] = RtcpPtRr;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)((totalLen / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), localSsrc);
        WriteReportBlocks(buf.AsSpan(8), reportBlocks);
        return buf;
    }

    private static void WriteReportBlocks(Span<byte> dest, ReadOnlySpan<RtcpReportBlock> blocks)
    {
        int offset = 0;
        foreach (RtcpReportBlock rb in blocks)
        {
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(offset, 4), rb.Ssrc);
            dest[offset + 4] = rb.FractionLost;
            int cumLost = Math.Clamp(rb.CumulativeLost, -0x80_0000, 0x7F_FFFF);
            dest[offset + 5] = (byte)((cumLost >> 16) & 0xFF);
            dest[offset + 6] = (byte)((cumLost >> 8) & 0xFF);
            dest[offset + 7] = (byte)(cumLost & 0xFF);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(offset + 8, 4), rb.ExtendedHighestSeq);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(offset + 12, 4), rb.Jitter);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(offset + 16, 4), rb.LastSr);
            BinaryPrimitives.WriteUInt32BigEndian(dest.Slice(offset + 20, 4), rb.DelaySinceLastSr);
            offset += 24;
        }
    }

    public static byte[] BuildCompact208(uint localSsrc, uint value)
    {
        byte[] buf = new byte[12];
        buf[0] = 0x81;
        buf[1] = RtcpPtCompact208;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), localSsrc);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), value);
        return buf;
    }

    public static byte[] BuildCompact209(uint localSsrc)
    {
        byte[] buf = new byte[8];
        buf[0] = 0x81;
        buf[1] = RtcpPtCompact209;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), localSsrc);
        return buf;
    }

    public static byte[] BuildPictureLossIndication(uint senderSsrc, uint mediaSsrc)
    {
        byte[] buf = new byte[12];
        buf[0] = (byte)(0x80 | RtcpPsFbPli); // V=2, FMT=1 (PLI)
        buf[1] = RtcpPtPsFb;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), senderSsrc);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), mediaSsrc);
        return buf;
    }

    public static byte[] BuildFullIntraRequest(uint senderSsrc, uint targetSsrc, byte sequenceNumber)
    {
        byte[] buf = new byte[20];
        buf[0] = (byte)(0x80 | RtcpPsFbFir); // V=2, FMT=4 (FIR)
        buf[1] = RtcpPtPsFb;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 4);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), senderSsrc);
        // Common feedback media SSRC is 0 per RFC 5104 §4.3.1.1
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), targetSsrc);
        buf[16] = sequenceNumber;
        return buf;
    }

    public static byte[] BuildNack(uint senderSsrc, uint mediaSsrc, ReadOnlySpan<ushort> lostSequenceNumbers)
    {
        var entries = new List<(ushort Pid, ushort Blp)>();
        if (!lostSequenceNumbers.IsEmpty)
        {
            ushort[] sorted = lostSequenceNumbers.ToArray();
            Array.Sort(sorted);
            int i = 0;
            while (i < sorted.Length)
            {
                ushort pid = sorted[i++];
                ushort blp = 0;
                while (i < sorted.Length)
                {
                    ushort diff = (ushort)(sorted[i] - pid);
                    if (diff == 0)
                    {
                        i++;
                        continue;
                    }
                    if (diff <= 16)
                    {
                        blp |= (ushort)(1 << (diff - 1));
                        i++;
                        continue;
                    }
                    break;
                }
                entries.Add((pid, blp));
            }
        }

        int totalLen = 12 + entries.Count * 4;
        byte[] buf = new byte[totalLen];
        buf[0] = (byte)(0x80 | RtcpRtpFbNack); // V=2, FMT=1 (Generic NACK)
        buf[1] = RtcpPtRtpFb;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)((totalLen / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), senderSsrc);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), mediaSsrc);
        for (int idx = 0; idx < entries.Count; idx++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12 + idx * 4, 2), entries[idx].Pid);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14 + idx * 4, 2), entries[idx].Blp);
        }
        return buf;
    }

    public static ushort[] ParseNackFci(ReadOnlySpan<byte> fci)
    {
        if (fci.IsEmpty || fci.Length % 4 != 0)
        {
            return [];
        }
        var lost = new List<ushort>(fci.Length / 4);
        for (int i = 0; i < fci.Length; i += 4)
        {
            ushort pid = BinaryPrimitives.ReadUInt16BigEndian(fci.Slice(i, 2));
            ushort blp = BinaryPrimitives.ReadUInt16BigEndian(fci.Slice(i + 2, 2));
            lost.Add(pid);
            for (int bit = 0; bit < 16; bit++)
            {
                if ((blp & (1 << bit)) != 0)
                {
                    lost.Add(unchecked((ushort)(pid + 1 + bit)));
                }
            }
        }
        return [.. lost];
    }

    public static byte[] BuildRemb(uint senderSsrc, ulong bitrateBps, ReadOnlySpan<uint> ssrcs)
    {
        if (ssrcs.Length > 255)
        {
            throw new ArgumentOutOfRangeException(nameof(ssrcs), "REMB supports at most 255 SSRCs.");
        }

        byte exp = 0;
        ulong mantissa = bitrateBps;
        while (mantissa > 0x3_FFFFUL && exp < 63)
        {
            mantissa >>= 1;
            exp++;
        }
        if (mantissa > 0x3_FFFFUL)
        {
            mantissa = 0x3_FFFFUL;
        }

        int totalLen = 20 + ssrcs.Length * 4;
        byte[] buf = new byte[totalLen];
        buf[0] = (byte)(0x80 | RtcpPsFbAfb); // V=2, FMT=15 (AFB)
        buf[1] = RtcpPtPsFb;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)((totalLen / 4) - 1));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), senderSsrc);
        // mediaSsrc = 0
        buf[12] = (byte)'R';
        buf[13] = (byte)'E';
        buf[14] = (byte)'M';
        buf[15] = (byte)'B';
        buf[16] = (byte)ssrcs.Length;
        uint encodedBr = ((uint)exp << 18) | (uint)mantissa;
        buf[17] = (byte)((encodedBr >> 16) & 0xFF);
        buf[18] = (byte)((encodedBr >> 8) & 0xFF);
        buf[19] = (byte)(encodedBr & 0xFF);
        for (int i = 0; i < ssrcs.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20 + i * 4, 4), ssrcs[i]);
        }
        return buf;
    }

    public static (ulong BitrateBps, uint[] Ssrcs)? ParseRembFci(ReadOnlySpan<byte> fci)
    {
        if (fci.Length < 8 || fci[0] != (byte)'R' || fci[1] != (byte)'E' || fci[2] != (byte)'M' || fci[3] != (byte)'B')
        {
            return null;
        }
        byte numSsrc = fci[4];
        if (fci.Length < 8 + numSsrc * 4)
        {
            return null;
        }
        byte exp = (byte)(fci[5] >> 2);
        uint mantissa = (uint)(((fci[5] & 0x03) << 16) | (fci[6] << 8) | fci[7]);
        ulong bitrate = (ulong)mantissa << exp;
        uint[] ssrcs = new uint[numSsrc];
        for (int i = 0; i < numSsrc; i++)
        {
            ssrcs[i] = BinaryPrimitives.ReadUInt32BigEndian(fci.Slice(8 + i * 4, 4));
        }
        return (bitrate, ssrcs);
    }

    public static byte[] BuildBye(ReadOnlySpan<uint> ssrcs, string? reason = null)
    {
        if (ssrcs.Length > 31)
        {
            throw new ArgumentOutOfRangeException(nameof(ssrcs), "RTCP BYE supports at most 31 SSRCs.");
        }

        byte[]? reasonBytes = string.IsNullOrEmpty(reason) ? null : System.Text.Encoding.UTF8.GetBytes(reason);
        if (reasonBytes is { Length: > 255 })
        {
            throw new ArgumentOutOfRangeException(nameof(reason), "RTCP BYE reason must be at most 255 UTF-8 bytes.");
        }

        int rawLen = 4 + ssrcs.Length * 4 + (reasonBytes is not null ? 1 + reasonBytes.Length : 0);
        int paddedLen = (rawLen + 3) & ~3;
        byte[] buf = new byte[paddedLen];
        buf[0] = (byte)(0x80 | ssrcs.Length);
        buf[1] = RtcpPtBye;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)((paddedLen / 4) - 1));
        for (int i = 0; i < ssrcs.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4 + i * 4, 4), ssrcs[i]);
        }
        if (reasonBytes is not null)
        {
            int reasonOffset = 4 + ssrcs.Length * 4;
            buf[reasonOffset] = (byte)reasonBytes.Length;
            reasonBytes.CopyTo(buf.AsSpan(reasonOffset + 1));
        }
        return buf;
    }

    public static byte[] BuildCompoundRtcp(params byte[][] packets)
    {
        int totalLen = 0;
        foreach (byte[] pkt in packets)
        {
            if (pkt.Length < 4 || pkt.Length % 4 != 0)
            {
                throw new ArgumentException("Each RTCP packet in a compound packet must be at least 4 bytes and 32-bit aligned.", nameof(packets));
            }
            totalLen += pkt.Length;
        }
        byte[] compound = new byte[totalLen];
        int offset = 0;
        foreach (byte[] pkt in packets)
        {
            pkt.CopyTo(compound, offset);
            offset += pkt.Length;
        }
        return compound;
    }

    public static byte[] BuildSourceDescription(uint localSsrc, ReadOnlySpan<byte> cname18)
    {
        if (cname18.Length < WhatsAppRtcpCnameLen)
        {
            throw new ArgumentException($"CNAME must be at least {WhatsAppRtcpCnameLen} bytes.", nameof(cname18));
        }
        byte[] buf = new byte[32];
        buf[0] = 0x81;
        buf[1] = RtcpPtSdes;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 7);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), localSsrc);
        buf[8] = 1;
        buf[9] = WhatsAppRtcpCnameLen;
        cname18[..WhatsAppRtcpCnameLen].CopyTo(buf.AsSpan(10));
        return buf;
    }

    public static RtcpSummary? ParseRtcp(ReadOnlySpan<byte> data)
    {
        if (!IsRtcpPacket(data))
        {
            return null;
        }

        var packetTypes = new List<byte>();
        var refSsrcs = new HashSet<uint>();
        var feedback = new List<RtcpFeedback>();
        uint? senderSsrc = null;

        int offset = 0;
        while (offset + 4 <= data.Length)
        {
            if (((data[offset] >> 6) & 0x03) != 2) return null;
            int lengthWords = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset + 2, 2));
            int packetLen = (lengthWords + 1) * 4;
            if (offset + packetLen > data.Length) return null;

            ReadOnlySpan<byte> rawPkt = data.Slice(offset, packetLen);
            int unpaddedLen = packetLen;
            if ((rawPkt[0] & 0x20) != 0)
            {
                if (packetLen < 8) return null;
                byte padLen = rawPkt[^1];
                if (padLen == 0 || padLen > packetLen - 4) return null;
                unpaddedLen = packetLen - padLen;
            }

            ReadOnlySpan<byte> pkt = rawPkt[..unpaddedLen];
            byte pt = pkt[1];
            byte rc = (byte)(pkt[0] & 0x1F);
            uint thisSender = pkt.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(pkt[4..8]) : 0;
            senderSsrc ??= thisSender;
            packetTypes.Add(pt);

            switch (pt)
            {
                case RtcpPtSr:
                {
                    if (pkt.Length < 28 + rc * 24) return null;
                    for (int i = 0; i < rc; i++)
                    {
                        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(28 + i * 24, 4));
                        if (ssrc != 0) refSsrcs.Add(ssrc);
                    }
                    break;
                }
                case RtcpPtRr:
                {
                    if (pkt.Length < 8 + rc * 24) return null;
                    for (int i = 0; i < rc; i++)
                    {
                        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(8 + i * 24, 4));
                        if (ssrc != 0) refSsrcs.Add(ssrc);
                    }
                    break;
                }
                case RtcpPtSdes:
                {
                    int sdesOff = 4;
                    for (int chunk = 0; chunk < rc; chunk++)
                    {
                        if (sdesOff + 4 > pkt.Length) return null;
                        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(sdesOff, 4));
                        if (ssrc != 0) refSsrcs.Add(ssrc);
                        sdesOff += 4;
                        bool foundEnd = false;
                        while (sdesOff < pkt.Length)
                        {
                            byte itemType = pkt[sdesOff++];
                            if (itemType == 0)
                            {
                                foundEnd = true;
                                break;
                            }
                            if (sdesOff >= pkt.Length) return null;
                            byte itemLen = pkt[sdesOff++];
                            if (sdesOff + itemLen > pkt.Length) return null;
                            sdesOff += itemLen;
                        }
                        if (!foundEnd) return null;
                        sdesOff = (sdesOff + 3) & ~3;
                    }
                    break;
                }
                case RtcpPtBye:
                {
                    if (pkt.Length < 4 + rc * 4) return null;
                    for (int i = 0; i < rc; i++)
                    {
                        uint ssrc = BinaryPrimitives.ReadUInt32BigEndian(pkt.Slice(4 + i * 4, 4));
                        if (ssrc != 0) refSsrcs.Add(ssrc);
                    }
                    break;
                }
                case RtcpPtRtpFb or RtcpPtPsFb:
                {
                    if (pkt.Length < 12) return null;
                    byte fmt = rc;
                    uint mediaSsrc = BinaryPrimitives.ReadUInt32BigEndian(pkt[8..12]);
                    if (mediaSsrc != 0) refSsrcs.Add(mediaSsrc);
                    ReadOnlySpan<byte> fci = pkt[12..];
                    if (pt == RtcpPtPsFb && fmt == RtcpPsFbFir)
                    {
                        for (int i = 0; i + 8 <= fci.Length; i += 8)
                        {
                            uint targetSsrc = BinaryPrimitives.ReadUInt32BigEndian(fci.Slice(i, 4));
                            if (targetSsrc != 0) refSsrcs.Add(targetSsrc);
                        }
                    }
                    else if (pt == RtcpPtPsFb && fmt == RtcpPsFbAfb && ParseRembFci(fci) is { Ssrcs: var rembSsrcs })
                    {
                        foreach (uint ssrc in rembSsrcs)
                        {
                            if (ssrc != 0) refSsrcs.Add(ssrc);
                        }
                    }
                    feedback.Add(new RtcpFeedback(pt, fmt, thisSender, mediaSsrc, fci.ToArray()));
                    break;
                }
                case RtcpPtCompact208:
                {
                    if (pkt.Length < 12) return null;
                    refSsrcs.Add(BinaryPrimitives.ReadUInt32BigEndian(pkt[8..12]));
                    break;
                }
                default:
                {
                    if (pkt.Length < RtcpHeaderLen) return null;
                    break;
                }
            }

            offset += packetLen;
        }

        if (offset != data.Length)
        {
            return null;
        }

        return senderSsrc.HasValue
            ? new RtcpSummary(packetTypes, senderSsrc.Value, refSsrcs.OrderBy(x => x).ToArray(), feedback)
            : null;
    }
}

/// <summary>
/// Send-side RTP sequence/timestamp sequencer matching <c>wacore/src/voip/rtp.rs::RtpStream</c>.
/// </summary>
public sealed class RtpStream
{
    public uint Ssrc { get; }
    private ushort _seq = 1;
    private uint _timestamp;
    private uint? _lastSentTimestamp;
    private readonly uint _samplesPerPacket;
    private readonly byte _payloadType;

    public RtpStream(uint ssrc, uint samplesPerPacket = 960, byte payloadType = RtpRtcpCodec.PayloadTypeMlow)
    {
        Ssrc = ssrc;
        _samplesPerPacket = samplesPerPacket;
        _payloadType = payloadType;
    }

    public uint CurrentTimestamp => _lastSentTimestamp ?? _timestamp;

    public RtpHeader NextAudioPacket(bool marker = false, uint? extensionWord = null)
    {
        var header = new RtpHeader(marker, _payloadType, _seq, _timestamp, Ssrc, ExtensionWord: extensionWord);
        _seq++;
        _lastSentTimestamp = _timestamp;
        _timestamp += _samplesPerPacket;
        return header;
    }

    public RtpHeader NextVideoPacket(bool isKeyframe, uint timestamp90k, bool marker = true, ushort initialBandwidth = 0, short shortOffset = 0)
    {
        var ext = new VideoRtpExtension(
            isKeyframe ? RtpRtcpCodec.VideoMediaFrameInfoIdr : RtpRtcpCodec.VideoMediaFrameInfoDelta,
            initialBandwidth,
            shortOffset,
            _seq);
        var header = new RtpHeader(marker, RtpRtcpCodec.PayloadTypeH264, _seq, timestamp90k, Ssrc, VideoExtension: ext);
        _seq++;
        _lastSentTimestamp = timestamp90k;
        return header;
    }
}
