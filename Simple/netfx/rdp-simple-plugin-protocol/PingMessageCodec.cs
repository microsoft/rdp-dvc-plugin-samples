// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;

namespace Rdp.Simple.Plugin.Protocol
{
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
        public static PingMessage CreateMessage(uint sequenceNumber, long utcTicks, int payloadSize)
        {
            if (payloadSize < 0)
                payloadSize = 0;
            if (payloadSize > MAX_PAYLOAD_SIZE)
                payloadSize = MAX_PAYLOAD_SIZE;

            // Deterministic pattern: 0..255 repeating
            var payload = new byte[payloadSize];
            for (int i = 0; i < payloadSize; i++)
            {
                payload[i] = (byte)(i % 256);
            }

            return new PingMessage(sequenceNumber, utcTicks, payload);
        }

        /// <summary>
        /// Creates a PingMessage with default payload size.
        /// </summary>
        public static PingMessage CreateMessage(uint sequenceNumber, long utcTicks)
        {
            return CreateMessage(sequenceNumber, utcTicks, DEFAULT_PAYLOAD_SIZE);
        }

        /// <summary>
        /// Serializes a PingMessage with length-prefix framing.
        /// 
        /// Returns: [frameLen:u32][seq:u32][ticks:i64][payloadLen:u32][payload...]
        /// </summary>
        public static byte[] SerializeWithFraming(PingMessage message)
        {
            if (message == null)
                throw new ArgumentNullException("message");

            int payloadSize = message.Payload != null ? message.Payload.Length : 0;
            int messageSize = MESSAGE_HEADER_SIZE + payloadSize;
            int totalSize = FRAME_HEADER_SIZE + messageSize;

            using (var ms = new MemoryStream(totalSize))
            using (var writer = new BinaryWriter(ms))
            {
                // Frame header: total message length (excluding frame header itself)
                writer.Write((uint)messageSize);

                // Message header
                writer.Write(message.SequenceNumber);
                writer.Write(message.UtcTicks);
                writer.Write((uint)payloadSize);

                // Payload
                if (payloadSize > 0)
                {
                    writer.Write(message.Payload);
                }

                return ms.ToArray();
            }
        }

        /// <summary>
        /// Serialize to raw bytes (no frame header).
        /// 
        /// Returns: [seq:u32][ticks:i64][payloadLen:u32][payload...]
        /// </summary>
        public static byte[] Serialize(PingMessage message)
        {
            if (message == null)
                throw new ArgumentNullException("message");

            int payloadSize = message.Payload != null ? message.Payload.Length : 0;

            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                writer.Write(message.SequenceNumber);
                writer.Write(message.UtcTicks);
                writer.Write((uint)payloadSize);
                if (payloadSize > 0)
                {
                    writer.Write(message.Payload);
                }
                return ms.ToArray();
            }
        }

        /// <summary>
        /// TryParse a length-prefixed frame: [len][rawMessage].
        /// </summary>
        public static bool TryParseFramed(byte[] buffer, out PingMessage message)
        {
            message = null;

            if (buffer == null || buffer.Length < FRAME_HEADER_SIZE)
                return false;

            try
            {
                using (var ms = new MemoryStream(buffer))
                using (var reader = new BinaryReader(ms))
                {
                    uint dataLength = reader.ReadUInt32();

                    if (ms.Length - ms.Position < dataLength)
                        return false;

                    byte[] messageData = reader.ReadBytes((int)dataLength);
                    return TryParse(messageData, out message);
                }
            }
            catch
            {
                message = null;
                return false;
            }
        }

        /// <summary>
        /// TryParse a length-prefixed frame with bytes consumed output.
        /// </summary>
        public static bool TryParseFramed(byte[] buffer, out PingMessage message, out int bytesConsumed)
        {
            message = null;
            bytesConsumed = 0;

            if (buffer == null || buffer.Length < FRAME_HEADER_SIZE)
                return false;

            try
            {
                using (var ms = new MemoryStream(buffer))
                using (var reader = new BinaryReader(ms))
                {
                    uint dataLength = reader.ReadUInt32();

                    if (ms.Length - ms.Position < dataLength)
                        return false;

                    byte[] messageData = reader.ReadBytes((int)dataLength);
                    bytesConsumed = FRAME_HEADER_SIZE + (int)dataLength;
                    return TryParse(messageData, out message);
                }
            }
            catch
            {
                message = null;
                bytesConsumed = 0;
                return false;
            }
        }

        /// <summary>
        /// TryParse raw message bytes (no frame header).
        /// </summary>
        public static bool TryParse(byte[] buffer, out PingMessage message)
        {
            message = null;

            if (buffer == null || buffer.Length < MESSAGE_HEADER_SIZE)
                return false;

            try
            {
                using (var ms = new MemoryStream(buffer))
                using (var reader = new BinaryReader(ms))
                {
                    uint seq = reader.ReadUInt32();
                    long ticks = reader.ReadInt64();
                    uint payloadSize = reader.ReadUInt32();

                    // Validate payload size
                    if (payloadSize > MAX_PAYLOAD_SIZE)
                        return false;

                    if (ms.Length - ms.Position < payloadSize)
                        return false;

                    byte[] payload = reader.ReadBytes((int)payloadSize);

                    message = new PingMessage(seq, ticks, payload);
                    return true;
                }
            }
            catch
            {
                message = null;
                return false;
            }
        }
    }
}
