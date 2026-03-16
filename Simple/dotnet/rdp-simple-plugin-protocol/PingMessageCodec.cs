// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers.Binary;

namespace Rdp.Simple.Plugin.Protocol;

/// <summary>
/// Frame parsing status.
/// </summary>
public enum FrameParseStatus
{
    /// <summary>
    /// Frame parsed successfully.
    /// </summary>
    Ok,

    /// <summary>
    /// Need more data to complete the frame.
    /// </summary>
    NeedMoreData,

    /// <summary>
    /// Invalid frame detected.
    /// </summary>
    InvalidFrame
}

/// <summary>
/// Codec for serializing and parsing PingMessage with framing.
/// 
/// Wire format (little-endian):
/// Frame: [frameLen:u32][sequenceNumber:u32][utcTicks:i64][payloadLen:u32][payload...]
/// 
/// Where:
/// - frameLen = 4 + 8 + 4 + payloadLen = MESSAGE_HEADER_SIZE + payloadLen
/// - MESSAGE_HEADER_SIZE = 16 bytes (seq:4 + ticks:8 + payloadLen:4)
/// - FRAME_HEADER_SIZE = 4 bytes (frameLen)
/// </summary>
public static class PingMessageCodec
{
    /// <summary>
    /// Default payload size (5 KB) - large enough to exercise fragmentation.
    /// </summary>
    public const int DEFAULT_PAYLOAD_SIZE = 5 * 1024;

    /// <summary>
    /// Message header size: sequenceNumber(4) + utcTicks(8) + payloadLength(4) = 16 bytes.
    /// </summary>
    public const int MESSAGE_HEADER_SIZE = 16;

    /// <summary>
    /// Frame header size: frameLength(4) = 4 bytes.
    /// </summary>
    public const int FRAME_HEADER_SIZE = 4;

    /// <summary>
    /// Maximum payload size to prevent absurd allocations (16 MB).
    /// </summary>
    public const int MAX_PAYLOAD_SIZE = 16 * 1024 * 1024;

    /// <summary>
    /// Creates a PingMessage with deterministic payload pattern (0..255 repeating).
    /// </summary>
    public static PingMessage CreateMessage(uint sequenceNumber, long utcTicks, int payloadSize = DEFAULT_PAYLOAD_SIZE)
    {
        if (payloadSize < 0)
            payloadSize = 0;
        if (payloadSize > MAX_PAYLOAD_SIZE)
            payloadSize = MAX_PAYLOAD_SIZE;

        // Deterministic pattern: 0..255 repeating
        var payload = new byte[payloadSize];
        for (int i = 0; i < payloadSize; i++)
        {
            payload[i] = unchecked((byte)i);
        }

        return new PingMessage(sequenceNumber, utcTicks, payload);
    }

    /// <summary>
    /// Serializes a PingMessage with length-prefix framing.
    /// 
    /// Returns: [frameLen:u32][seq:u32][ticks:i64][payloadLen:u32][payload...]
    /// </summary>
    public static byte[] SerializeWithFraming(PingMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        int payloadSize = message.Payload?.Length ?? 0;
        int messageSize = MESSAGE_HEADER_SIZE + payloadSize;
        int totalSize = FRAME_HEADER_SIZE + messageSize;

        var buffer = new byte[totalSize];
        int offset = 0;

        // Frame header: total message length (excluding frame header itself)
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), (uint)messageSize);
        offset += 4;

        // Message header
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), message.SequenceNumber);
        offset += 4;

        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(offset, 8), message.UtcTicks);
        offset += 8;

        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), (uint)payloadSize);
        offset += 4;

        // Payload
        if (payloadSize > 0 && message.Payload != null)
        {
            message.Payload.CopyTo(buffer, offset);
        }

        return buffer;
    }

    /// <summary>
    /// Attempts to parse a framed PingMessage from buffer.
    /// 
    /// Returns true if a complete message was parsed.
    /// bytesConsumed indicates how many bytes were consumed from the buffer.
    /// </summary>
    public static bool TryParseFramed(byte[] buffer, out PingMessage? message, out int bytesConsumed)
        => TryParseFramed(buffer.AsSpan(), out message, out bytesConsumed);

    /// <summary>
    /// Attempts to parse a framed PingMessage from buffer.
    /// Span-based overload for zero-copy parsing.
    /// </summary>
    public static bool TryParseFramed(ReadOnlySpan<byte> buffer, out PingMessage? message, out int bytesConsumed)
    {
        message = null;
        bytesConsumed = 0;

        var status = TryParseFramedWithStatus(buffer, out message, out bytesConsumed);
        return status == FrameParseStatus.Ok;
    }

    /// <summary>
    /// Attempts to parse a framed PingMessage with detailed status.
    /// </summary>
    public static FrameParseStatus TryParseFramedWithStatus(
        ReadOnlySpan<byte> buffer,
        out PingMessage? message,
        out int bytesConsumed)
    {
        message = null;
        bytesConsumed = 0;

        // Need at least frame header
        if (buffer.Length < FRAME_HEADER_SIZE)
            return FrameParseStatus.NeedMoreData;

        try
        {
            // Read frame length (message size, not including frame header)
            uint messageLen = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, 4));

            // Validate message length
            if (messageLen > MAX_PAYLOAD_SIZE + MESSAGE_HEADER_SIZE)
                return FrameParseStatus.InvalidFrame;

            int totalFrameSize = FRAME_HEADER_SIZE + (int)messageLen;

            // Check if we have complete frame
            if (buffer.Length < totalFrameSize)
                return FrameParseStatus.NeedMoreData;

            // Need at least message header
            if (messageLen < MESSAGE_HEADER_SIZE)
                return FrameParseStatus.InvalidFrame;

            int offset = FRAME_HEADER_SIZE;

            // Parse message header
            uint sequenceNumber = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            offset += 4;

            long utcTicks = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(offset, 8));
            offset += 8;

            uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(offset, 4));
            offset += 4;

            // Validate payload length
            if (payloadLen > messageLen - MESSAGE_HEADER_SIZE)
                return FrameParseStatus.InvalidFrame;

            if (payloadLen > MAX_PAYLOAD_SIZE)
                return FrameParseStatus.InvalidFrame;

            // Parse payload
            byte[] payload;
            if (payloadLen > 0)
            {
                payload = buffer.Slice(offset, (int)payloadLen).ToArray();
            }
            else
            {
                payload = Array.Empty<byte>();
            }

            message = new PingMessage(sequenceNumber, utcTicks, payload);
            bytesConsumed = totalFrameSize;
            return FrameParseStatus.Ok;
        }
        catch
        {
            return FrameParseStatus.InvalidFrame;
        }
    }

    /// <summary>
    /// Simple overload for callers who don't need bytesConsumed.
    /// </summary>
    public static bool TryParseFramed(byte[] buffer, out PingMessage? message)
    {
        return TryParseFramed(buffer.AsSpan(), out message, out _);
    }

    /// <summary>
    /// Simple overload for callers who don't need bytesConsumed.
    /// </summary>
    public static bool TryParseFramed(ReadOnlySpan<byte> buffer, out PingMessage? message)
    {
        return TryParseFramed(buffer, out message, out _);
    }

    /// <summary>
    /// Calculates total frame size for a given payload size.
    /// </summary>
    public static int GetFrameSize(int payloadSize)
    {
        return FRAME_HEADER_SIZE + MESSAGE_HEADER_SIZE + payloadSize;
    }
}
