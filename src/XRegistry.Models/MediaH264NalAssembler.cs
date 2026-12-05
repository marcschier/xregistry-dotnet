// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

namespace XRegistry.Models;

/// <summary>Reconstructs one H.264 NAL unit at a time from ordered RTP fragments.</summary>
/// <remarks>
/// Use one assembler per selected RTP stream. It does not reorder packets, collect access units, or
/// decode video. A discontinuity discards any incomplete NAL before throwing.
/// </remarks>
public sealed class MediaH264NalAssembler
{
    private readonly int _maxNalBytes;
    private byte[] _buffer = [];
    private int _length;
    private ushort _nextSequence;
    private uint _timestamp;
    private uint _ssrc;

    /// <summary>Creates an assembler with an inclusive size limit including the original NAL header.</summary>
    public MediaH264NalAssembler(int maxNalBytes = 4 * 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxNalBytes, 2);
        _maxNalBytes = maxNalBytes;
    }

    /// <summary>Appends one NAL body or fragment. Returns an owned complete NAL, or null while incomplete.</summary>
    public byte[]? Append(MediaRtpPacketHeader header, MediaH264NalFragment fragment, ReadOnlySpan<byte> body)
    {
        if ((fragment.NalHeader & 0x80) != 0 || (fragment.NalHeader & 0x1F) is 0 or > 23 ||
            header.Marker && !fragment.IsEnd)
        {
            throw Discontinuity("The H.264 fragment has an invalid NAL header or marker.");
        }

        if (fragment.IsStart)
        {
            if (_length != 0)
            {
                throw Discontinuity("A new H.264 NAL arrived before the preceding NAL was complete.");
            }
            if (fragment.IsEnd && body.IsEmpty)
            {
                throw Discontinuity("A complete H.264 NAL must contain a body.");
            }
            EnsureCapacity(1, body.Length);
            _buffer[0] = fragment.NalHeader;
            _length = 1;
            _timestamp = header.Timestamp;
            _ssrc = header.SynchronizationSource;
        }
        else
        {
            if (_length == 0 || header.SequenceNumber != _nextSequence || header.Timestamp != _timestamp ||
                header.SynchronizationSource != _ssrc || fragment.NalHeader != _buffer[0])
            {
                throw Discontinuity("The H.264 fragment is not the next packet of the same NAL.");
            }
            EnsureCapacity(_length, body.Length);
        }

        body.CopyTo(_buffer.AsSpan(_length));
        _length += body.Length;
        _nextSequence = unchecked((ushort)(header.SequenceNumber + 1));
        if (!fragment.IsEnd) { return null; }
        if (_length == 1)
        {
            throw Discontinuity("A complete H.264 NAL must contain a body.");
        }

        var result = _buffer.AsSpan(0, _length).ToArray();
        Reset();
        return result;
    }

    /// <summary>Discards pending fragments after packet loss or a change of source.</summary>
    public void Reset() => _length = 0;

    private void EnsureCapacity(int length, int additional)
    {
        if (additional > _maxNalBytes - length)
        {
            throw Discontinuity("The H.264 NAL exceeds its configured byte limit.");
        }
        var required = length + additional;
        if (required > _buffer.Length)
        {
            Array.Resize(ref _buffer, (int)Math.Min(_maxNalBytes, Math.Max(required, 2L * _buffer.Length)));
        }
    }

    private InvalidDataException Discontinuity(string message)
    {
        Reset();
        return new InvalidDataException(message);
    }
}
