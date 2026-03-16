// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Buffers.Binary; // BinaryPrimitives
using Google.Protobuf;
using Rdp.Plugin.Protocol;

namespace Rdp.Plugin.Protocol
{
    /// <summary>
    /// Helpers for:
    ///  1) building demo PingMessage payloads,
    ///  2) serializing protobuf messages,
    ///  3) adding a tiny length-prefixed frame so the receiver can reassemble messages
    ///     over stream-like transports (e.g., DVC data callbacks).
    ///
    /// Protobuf C# reference:
    /// - IMessage / serialization concepts: https://protobuf.dev/reference/csharp/api-docs/interface/google/protobuf/i-message.html
    /// - ToByteArray extension: https://protobuf.dev/reference/csharp/api-docs/class/google/protobuf/message-extensions.html
    ///
    /// Endianness notes:
    /// - BitConverter.GetBytes depends on architecture endianness: https://learn.microsoft.com/en-us/dotnet/api/system.bitconverter.getbytes
    /// - BinaryPrimitives lets you explicitly write/read little-endian regardless of CPU:
    ///   https://learn.microsoft.com/en-us/dotnet/api/system.buffers.binary.binaryprimitives.writeuint32littleendian
    /// </summary>
    public static class PingMessageHelper
    {
        /// <summary>
        /// Demo payload size. 5 KB is intentionally "large-ish" to exercise chunking/reassembly paths
        /// in whatever transport sits underneath your plugin sample.
        /// </summary>
        public const int DefaultPayloadSize = 5 * 1024;

        /// <summary>
        /// Frame header size in bytes. We use a single UInt32 length prefix:
        /// [4-byte length (little-endian)] [protobuf bytes...]
        /// </summary>
        public const int FrameHeaderSize = sizeof(uint);

        /// <summary>
        /// Maximum allowed payload size to prevent absurd allocations.
        /// </summary>
        public const int MaxPayloadSize = 16 * 1024 * 1024; // 16 MB

        /// <summary>
        /// Creates a PingMessage with a deterministic payload pattern (0..255 repeating).
        /// Deterministic payloads make corruption/offset bugs obvious in dumps.
        ///
        /// ByteString docs (C#):
        /// https://protobuf.dev/reference/csharp/api-docs/class/google/protobuf/byte-string.html
        /// </summary>
        public static PingMessage CreatePingMessage(
            uint sequenceNumber,
            long utcTicks,
            int payloadSize = DefaultPayloadSize,
            ulong renderHintId = 0,
            uint renderHintType = 0)
        {
            if (payloadSize < 0)
                throw new ArgumentOutOfRangeException(nameof(payloadSize));
            if (payloadSize > MaxPayloadSize)
                throw new ArgumentOutOfRangeException(nameof(payloadSize), "payloadSize exceeds MaxPayloadSize");

            // Deterministic pattern makes debugging nicer:
            // - easier to spot truncation/corruption
            // - receiver can sanity-check content cheaply
            var payload = new byte[payloadSize];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = unchecked((byte)i);
            }

            return new PingMessage
            {
                SequenceNumber = sequenceNumber,
                UtcTicks = utcTicks,
                Payload = ByteString.CopyFrom(payload), // makes an immutable copy
                RenderHintId = renderHintId,
                RenderHintType = renderHintType
            };
        }

        /// <summary>
        /// Non-throwing variant for hot/interop paths.
        /// Clamps oversized payloadSize to MaxPayloadSize.
        /// Returns false only on allocation failure.
        ///
        /// Aligns with "never throw across callback boundaries" discipline.
        /// </summary>
        public static bool TryCreatePingMessage(
            uint sequenceNumber,
            long utcTicks,
            int payloadSize,
            ulong renderHintId,
            uint renderHintType,
            out PingMessage? message)
        {
            message = null;

            // Clamp to valid range (never throw from hot path)
            if (payloadSize < 0)
                payloadSize = 0;
            if (payloadSize > MaxPayloadSize)
                payloadSize = MaxPayloadSize;

            try
            {
                // Deterministic payload pattern: 0..255 repeating (optimized)
                var payload = new byte[payloadSize];
                for (int i = 0; i < payload.Length; i++)
                {
                    payload[i] = unchecked((byte)i);
                }

                message = new PingMessage
                {
                    SequenceNumber = sequenceNumber,
                    UtcTicks = utcTicks,
                    Payload = ByteString.CopyFrom(payload),
                    RenderHintId = renderHintId,
                    RenderHintType = renderHintType
                };
                return true;
            }
            catch
            {
                return false; // Allocation failure
            }
        }

        /// <summary>
        /// Serializes a message and prepends a 4-byte little-endian length prefix.
        ///
        /// Why length-prefix framing:
        /// - Protobuf itself is not self-delimiting in a byte stream unless you use delimited APIs.
        /// - DVC data callbacks often deliver arbitrary-sized chunks; the receiver needs a way
        ///   to detect message boundaries.
        /// </summary>
        public static byte[] SerializeWithFraming(PingMessage message)
        {
            if (message is null) throw new ArgumentNullException(nameof(message));

            // Protobuf encoding of the message (allocates a byte[]).
            // (Equivalent to MessageExtensions.ToByteArray(message))
            byte[] protobufData = message.ToByteArray();

            // Allocate a single frame buffer: header + payload.
            byte[] frame = new byte[FrameHeaderSize + protobufData.Length];

            // Write length prefix explicitly as little-endian so it’s stable across architectures.
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, FrameHeaderSize), (uint)protobufData.Length);

            // Copy payload after header.
            protobufData.CopyTo(frame, FrameHeaderSize);

            return frame;
        }

        /// <summary>
        /// This is the "simple" variant for callers who don't need streaming consumption.
        ///
        /// Returns false if:
        /// - buffer doesn't contain a full header
        /// - buffer doesn't contain the full protobuf payload indicated by the header
        /// - protobuf parsing throws
        ///
        /// NOTE: This parses exactly one message frame. If you're accumulating a stream, you'll typically:
        /// - keep a growable receive buffer
        /// - attempt parse; if success, consume (header+len) bytes and loop
        /// - if not enough bytes, wait for more
        /// </summary>
        public static bool TryParseFramed(byte[] buffer, out PingMessage? message)
            => TryParseFramed(buffer.AsSpan(), out message);

        /// <summary>
        /// Byte array overload that returns bytesConsumed (matching C++ pattern).
        /// </summary>
        public static bool TryParseFramed(byte[] buffer, out PingMessage? message, out int bytesConsumed)
            => TryParseFramed(buffer.AsSpan(), out message, out bytesConsumed);

        /// <summary>
        /// Span-based overload to avoid forcing callers to allocate/copy just to parse.
        /// </summary>
        public static bool TryParseFramed(ReadOnlySpan<byte> buffer, out PingMessage? message)
        {
            int bytesConsumed;
            return TryParseFramed(buffer, out message, out bytesConsumed);
        }

        /// <summary>
        /// Parse a single framed message and report how many bytes were consumed.
        ///
        /// Streaming receiver pattern:
        ///  - append incoming bytes into a growable buffer,
        ///  - call TryParseFramed(..., out bytesConsumed),
        ///  - if true: erase/advance bytesConsumed bytes and loop,
        ///  - if false: keep buffering until a full frame arrives.
        ///
        /// Contract:
        ///  - On success: bytesConsumed == FrameHeaderSize + payload_length.
        ///  - On failure: bytesConsumed == 0 (treat as "need more bytes").
        /// </summary>
        public static bool TryParseFramed(ReadOnlySpan<byte> buffer, out PingMessage? message, out int bytesConsumed)
        {
            message = null;
            bytesConsumed = 0;

            if (buffer.Length < FrameHeaderSize)
                return false;

            try
            {
                // Read length prefix explicitly as little-endian. 
                uint dataLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(0, FrameHeaderSize));

                // Safety:
                // - Prevent absurd allocations / overflow
                // - Match C++ implementation limits
                if (dataLength > int.MaxValue || dataLength > MaxPayloadSize)
                    return false;

                int totalFrameSize = FrameHeaderSize + (int)dataLength;
                if (buffer.Length < totalFrameSize)
                    return false; // partial frame

                // ParseFrom(ReadOnlySpan<byte>) isn't available on all generated APIs, so we copy.
                // If you later want to go fully zero-copy, you can keep a pooled byte[] and slice it.
                byte[] protobufData = buffer.Slice(FrameHeaderSize, (int)dataLength).ToArray();

                message = PingMessage.Parser.ParseFrom(protobufData);
                bytesConsumed = totalFrameSize;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Total on-the-wire size for a frame whose protobuf payload is <paramref name="protobufDataSize"/>.
        /// </summary>
        public static int GetFrameSize(int protobufDataSize)
        {
            if (protobufDataSize < 0)
                throw new ArgumentOutOfRangeException(nameof(protobufDataSize));

            return FrameHeaderSize + protobufDataSize;
        }

        /// <summary>
        /// Human-readable string for logs. Avoids dumping payload bytes.
        /// </summary>
        public static string ToDebugString(PingMessage message)
        {
            if (message is null) throw new ArgumentNullException(nameof(message));

            return $"PingMessage[Seq={message.SequenceNumber}, Ticks={message.UtcTicks}, PayloadSize={message.Payload.Length}, RenderHintId={message.RenderHintId}, RenderHintType={message.RenderHintType}]";
        }
    }
}
