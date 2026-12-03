// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Text;

namespace XRegistry.Models;

/// <summary>Reception statistics for one RTP synchronization source, measured by the caller.</summary>
public sealed record MediaRtcpReceptionReport(uint SourceSsrc, byte FractionLost, int CumulativePacketsLost,
    uint ExtendedHighestSequence, uint Jitter, uint LastSenderReport, uint DelaySinceLastSenderReport);

/// <summary>Timing and counters reported by an RTP sender, in their original wire units.</summary>
public sealed record MediaRtcpSenderReport(uint SourceSsrc, ulong NtpTimestamp, uint RtpTimestamp,
    uint PacketCount, uint OctetCount)
{
    /// <summary>Gets the middle 32 bits of the NTP timestamp for a Receiver Report's LSR field.</summary>
    public uint LastSenderReport => (uint)(NtpTimestamp >> 16);
}

/// <summary>Packet kind on a UDP flow that negotiated RTP and RTCP multiplexing.</summary>
public enum MediaRtpRtcpPacketKind
{
    /// <summary>An RTP packet with a negotiated payload type.</summary>
    Rtp,
    /// <summary>An RTCP packet.</summary>
    Rtcp
}

/// <summary>Reads and writes RTCP control packets without allocating sockets or tracking a session.</summary>
public static class MediaRtcp
{
    private const int MaxDatagramBytes = ushort.MaxValue;
    private const int MaxReportBlocks = 31;
    private const int ReportBlockBytes = 24;
    private const int ReceiverHeaderBytes = 8;

    /// <summary>Routes a datagram from an authorized multiplexed RTP and RTCP flow.</summary>
    /// <remarks>Checks initial framing and the negotiated RTP payload types, not complete packet
    /// validity. Use the appropriate RTP or RTCP reader for further validation.</remarks>
    public static MediaRtpRtcpPacketKind ClassifyMultiplexedDatagram(ReadOnlySpan<byte> datagram,
        ReadOnlySpan<byte> negotiatedRtpPayloadTypes)
    {
        if (negotiatedRtpPayloadTypes.Length is < 1 or > 128)
        {
            throw InvalidPayloadTypes();
        }
        foreach (var payloadType in negotiatedRtpPayloadTypes)
        {
            if (!IsMultiplexableRtpPayloadType(payloadType)) { throw InvalidPayloadTypes(); }
        }
        if (datagram.Length is < 4 or > MaxDatagramBytes || (datagram[0] >> 6) != 2)
        {
            throw new InvalidDataException("A multiplexed datagram requires bounded RTP or RTCP version 2 framing.");
        }
        if (datagram[1] is >= 192 and <= 223)
        {
            var packetBytes = 4 * (BinaryPrimitives.ReadUInt16BigEndian(datagram[2..]) + 1);
            if (packetBytes <= datagram.Length) { return MediaRtpRtcpPacketKind.Rtcp; }
            throw new InvalidDataException("The leading multiplexed RTCP packet exceeds the datagram length.");
        }
        if (datagram.Length < 12 || !negotiatedRtpPayloadTypes.Contains((byte)(datagram[1] & 0x7f)))
        {
            throw new InvalidDataException("The multiplexed RTP datagram has no complete header or uses an unnegotiated payload type.");
        }
        return MediaRtpRtcpPacketKind.Rtp;

        static ArgumentException InvalidPayloadTypes() =>
            new("RTCP multiplexing requires RTP payload types from 0 to 63 or 96 to 127.",
                nameof(negotiatedRtpPayloadTypes));
    }

    internal static bool IsMultiplexableRtpPayloadType(int payloadType) => payloadType is >= 0 and <= 63 or >= 96 and <= 127;

    /// <summary>Reads the leading RTCP Sender Report for an expected RTP source.</summary>
    /// <remarks>Checks packet boundaries throughout the datagram but does not interpret report blocks,
    /// profile extensions or subsequent packet bodies. The caller verifies the transport source.</remarks>
    public static MediaRtcpSenderReport ReadSenderReport(ReadOnlySpan<byte> datagram, uint expectedSsrc)
    {
        const int senderInfoLength = 28;
        if (datagram.Length is < senderInfoLength or > MaxDatagramBytes || datagram[1] != 200)
        {
            throw InvalidSenderReport();
        }

        var first = true;
        var remaining = datagram;
        while (!remaining.IsEmpty)
        {
            if (remaining.Length < 4 || (remaining[0] >> 6) != 2) { throw InvalidSenderReport(); }
            var size = 4 * (BinaryPrimitives.ReadUInt16BigEndian(remaining[2..]) + 1);
            if (size > remaining.Length) { throw InvalidSenderReport(); }
            var padding = 0;
            if ((remaining[0] & 0x20) != 0)
            {
                padding = remaining[size - 1];
                if (size != remaining.Length || padding == 0 || (padding & 3) != 0 || padding > size - 4)
                {
                    throw InvalidSenderReport();
                }
            }
            if (first && size - padding < senderInfoLength + ReportBlockBytes * (remaining[0] & 0x1f))
            {
                throw InvalidSenderReport();
            }
            first = false;
            remaining = remaining[size..];
        }

        var ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram[4..]);
        if (ssrc != expectedSsrc)
        {
            throw new InvalidDataException("The RTCP Sender Report does not identify the selected RTP source.");
        }
        return new(ssrc, BinaryPrimitives.ReadUInt64BigEndian(datagram[8..]),
            BinaryPrimitives.ReadUInt32BigEndian(datagram[16..]), BinaryPrimitives.ReadUInt32BigEndian(datagram[20..]),
            BinaryPrimitives.ReadUInt32BigEndian(datagram[24..]));

        static InvalidDataException InvalidSenderReport() =>
            new("The RTCP datagram does not begin with a complete Sender Report or contains invalid packet framing.");
    }

    /// <summary>Creates a compound RTCP packet with a one-block Receiver Report and an SDES CNAME.</summary>
    /// <remarks>The caller owns SSRC assignment, reception statistics, RTCP scheduling, and media authorization.
    /// The CNAME must be nonempty UTF-8 of at most 255 bytes and cannot contain NUL.</remarks>
    public static byte[] CreateReceiverReport(uint receiverSsrc, MediaRtcpReceptionReport report, string canonicalName)
    {
        ArgumentNullException.ThrowIfNull(report);
        return CreateReceiverReportCore(receiverSsrc, [report], canonicalName, nameof(report));
    }

    /// <summary>Creates a compound RTCP packet with a zero-block Receiver Report and an SDES CNAME.</summary>
    /// <remarks>Use when there is no transmission or reception to report. The caller schedules sending.</remarks>
    public static byte[] CreateReceiverReport(uint receiverSsrc, string canonicalName) =>
        CreateReceiverReports(receiverSsrc, [], canonicalName);

    /// <summary>Creates a compound RTCP packet with reception blocks in the supplied order and one SDES CNAME.</summary>
    /// <remarks>Each Receiver Report carries at most 31 blocks. The caller must choose a subset that
    /// fits the transport's packet size and send any remaining reports at a later interval.</remarks>
    public static byte[] CreateReceiverReports(uint receiverSsrc, ReadOnlySpan<MediaRtcpReceptionReport> reports,
        string canonicalName) => CreateReceiverReportCore(receiverSsrc, reports, canonicalName, nameof(reports));

    private static byte[] CreateReceiverReportCore(uint receiverSsrc, ReadOnlySpan<MediaRtcpReceptionReport> reports,
        string canonicalName, string reportsParameter)
    {
        ArgumentException.ThrowIfNullOrEmpty(canonicalName);
        if (canonicalName.Length > 255 || canonicalName.Contains('\0'))
        {
            throw new ArgumentException("The RTCP CNAME must contain 1 to 255 UTF-8 bytes and no NUL.", nameof(canonicalName));
        }
        var encoding = new UTF8Encoding(false, true);
        int nameLength;
        try { nameLength = encoding.GetByteCount(canonicalName); }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("The RTCP CNAME is not valid Unicode.", nameof(canonicalName), exception);
        }
        if (nameLength > 255)
        {
            throw new ArgumentException("The RTCP CNAME exceeds 255 UTF-8 bytes.", nameof(canonicalName));
        }
        var sdesLength = (11 + nameLength + 3) & ~3;
        var reportCount = Math.Max(1L, (reports.Length + (long)MaxReportBlocks - 1) / MaxReportBlocks);
        var compoundLength = reportCount * ReceiverHeaderBytes + (long)reports.Length * ReportBlockBytes + sdesLength;
        if (compoundLength > MaxDatagramBytes)
        {
            throw new ArgumentOutOfRangeException(reportsParameter, "The compound RTCP packet exceeds the datagram size limit.");
        }
        foreach (var report in reports)
        {
            ArgumentNullException.ThrowIfNull(report, reportsParameter);
            if (report.CumulativePacketsLost is < -8_388_608 or > 8_388_607)
            {
                throw new ArgumentOutOfRangeException(reportsParameter, "Cumulative packet loss must fit a signed 24-bit field.");
            }
        }
        var packet = new byte[(int)compoundLength];
        var remaining = packet.AsSpan();
        do
        {
            var count = Math.Min(MaxReportBlocks, reports.Length);
            var length = ReceiverHeaderBytes + count * ReportBlockBytes;
            remaining[0] = (byte)(0x80 | count);
            remaining[1] = 201;
            BinaryPrimitives.WriteUInt16BigEndian(remaining[2..], (ushort)(length / 4 - 1));
            BinaryPrimitives.WriteUInt32BigEndian(remaining[4..], receiverSsrc);
            var blocks = remaining[ReceiverHeaderBytes..length];
            foreach (var report in reports[..count])
            {
                BinaryPrimitives.WriteUInt32BigEndian(blocks, report.SourceSsrc);
                BinaryPrimitives.WriteUInt32BigEndian(blocks[4..],
                    ((uint)report.FractionLost << 24) | ((uint)report.CumulativePacketsLost & 0x00ff_ffff));
                BinaryPrimitives.WriteUInt32BigEndian(blocks[8..], report.ExtendedHighestSequence);
                BinaryPrimitives.WriteUInt32BigEndian(blocks[12..], report.Jitter);
                BinaryPrimitives.WriteUInt32BigEndian(blocks[16..], report.LastSenderReport);
                BinaryPrimitives.WriteUInt32BigEndian(blocks[20..], report.DelaySinceLastSenderReport);
                blocks = blocks[ReportBlockBytes..];
            }
            reports = reports[count..];
            remaining = remaining[length..];
        } while (!reports.IsEmpty);
        var sdes = remaining;
        sdes[0] = 0x81;
        sdes[1] = 202;
        BinaryPrimitives.WriteUInt16BigEndian(sdes[2..], (ushort)(sdesLength / 4 - 1));
        BinaryPrimitives.WriteUInt32BigEndian(sdes[4..], receiverSsrc);
        sdes[8] = 1;
        sdes[9] = (byte)nameLength;
        _ = encoding.GetBytes(canonicalName.AsSpan(), sdes[10..]);
        return packet;
    }
}
