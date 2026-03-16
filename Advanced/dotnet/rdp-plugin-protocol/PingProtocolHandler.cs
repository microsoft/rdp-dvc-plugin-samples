// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;

namespace Rdp.Plugin.Protocol
{
    /// <summary>
    /// Resync action for streaming transports when encountering invalid frames.
    /// </summary>
    public enum ResyncAction
    {
        /// <summary>
        /// No action needed (frame OK or need more data).
        /// </summary>
        None,

        /// <summary>
        /// Drop 1 byte and retry parsing (corrupt frame detected).
        /// </summary>
        DropOneByte,

        /// <summary>
        /// Drop entire buffer and restart (catastrophic corruption).
        /// </summary>
        DropAll
    }

    /// <summary>
    /// Parse status distinguishing different failure modes.
    /// Enables robust streaming: buffer more vs. drop corrupt data.
    ///
    /// Pattern:
    /// - NeedMoreData: incomplete frame, buffer and wait
    /// - InvalidFrame: bad length prefix or corrupt protobuf, drop/resync
    /// - Ok: frame parsed successfully
    /// </summary>
    public enum ParseStatus
    {
        /// <summary>
        /// Incomplete frame: need more bytes from transport.
        /// Receiver should buffer and wait for next callback.
        /// </summary>
        NeedMoreData,

        /// <summary>
        /// Invalid frame: bad length prefix, corrupt protobuf, or oversized payload.
        /// Receiver can drop 1 byte (or whole buffer) to resync.
        /// </summary>
        InvalidFrame,

        /// <summary>
        /// Frame parsed successfully.
        /// bytesConsumed indicates how many bytes to advance.
        /// </summary>
        Ok
    }

    /// <summary>
    /// Result of processing a protocol message.
    /// Separates "protocol decisions" from "transport callback" logic.
    /// 
    /// This mirrors the C++ PingProtocolHandler.ProcessMessage pattern where:
    /// - COM callback receives bytes
    /// - Slices to cbSize (authoritative)
    /// - Calls ProcessMessage(span)
    /// - Result drives echo decision, render hint extraction, logging
    /// </summary>
    public readonly struct PingProtocolResult
    {
        /// <summary>
        /// Parsed message (null if parsing failed or incomplete frame).
        /// </summary>
        public PingMessage? Message { get; init; }

        /// <summary>
        /// Number of bytes consumed from the input buffer.
        /// 0 means need more data or invalid frame.
        /// </summary>
        public int BytesConsumed { get; init; }

        /// <summary>
        /// Whether to echo the received bytes back to sender.
        /// C++ "defensive echo" behavior: echo even on parse failure for testing.
        /// </summary>
        public bool ShouldEcho { get; init; }

        /// <summary>
        /// Render hint ID extracted from message (0 = no hint / clear hints).
        /// </summary>
        public ulong RenderHintId { get; init; }

        /// <summary>
        /// Render hint type extracted from message.
        /// </summary>
        public uint RenderHintType { get; init; }

        /// <summary>
        /// Suggested resync action for streaming receivers.
        /// </summary>
        public ResyncAction Resync { get; init; }
    }

    /// <summary>
    /// Protocol handler for PingMessage frames.
    /// Separates protocol decisions from DVC transport callback logic.
    ///
    /// Mirrors C++ PingProtocolHandler pattern:
    /// - Accepts ReadOnlySpan (cheap slice, cbSize authoritative)
    /// - Returns structured result driving echo/render hint decisions
    /// - Never throws from hot paths (returns ParseStatus instead)
    ///
    /// Threading:
    /// - Stateless processing (no member state)
    /// - Safe to call from any thread
    /// - Each channel callback maintains its own parsing buffer if needed
    /// </summary>
    public static class PingProtocolHandler
    {
        /// <summary>
        /// Frame header size (4-byte LE length prefix).
        /// </summary>
        public const int FrameHeaderSize = 4;

        /// <summary>
        /// Maximum allowed payload size (16 MB).
        /// Matches PingMessageHelper.MaxPayloadSize.
        /// </summary>
        public const int MaxPayloadSize = 16 * 1024 * 1024;

        /// <summary>
        /// Process a message from a byte buffer (zero-copy pattern).
        /// Returns structured result driving protocol decisions.
        ///
        /// Threading: Stateless, safe from any thread.
        /// </summary>
        public static PingProtocolResult ProcessMessage(ReadOnlySpan<byte> data)
        {
            // Empty span: no echo, nothing to process
            if (data.Length == 0)
            {
                return new PingProtocolResult
                {
                    Message = null,
                    BytesConsumed = 0,
                    ShouldEcho = false,
                    RenderHintId = 0,
                    RenderHintType = 0,
                    Resync = ResyncAction.None
                };
            }

            // Try parsing with detailed status
            var status = TryParseMessage(data, out var message, out int bytesConsumed);

            switch (status)
            {
                case ParseStatus.Ok:
                    // Parse succeeded: extract render hint fields
                    return new PingProtocolResult
                    {
                        Message = message,
                        BytesConsumed = bytesConsumed,
                        ShouldEcho = true,
                        RenderHintId = message?.RenderHintId ?? 0,
                        RenderHintType = message?.RenderHintType ?? 0,
                        Resync = ResyncAction.None
                    };

                case ParseStatus.NeedMoreData:
                    // Incomplete frame: defensive echo for testing, wait for more data
                    return new PingProtocolResult
                    {
                        Message = null,
                        BytesConsumed = 0,
                        ShouldEcho = true,
                        RenderHintId = 0,
                        RenderHintType = 0,
                        Resync = ResyncAction.None
                    };

                case ParseStatus.InvalidFrame:
                default:
                    // Corrupt frame: defensive echo for testing, suggest drop 1 byte to resync
                    return new PingProtocolResult
                    {
                        Message = null,
                        BytesConsumed = 0,
                        ShouldEcho = true,
                        RenderHintId = 0,
                        RenderHintType = 0,
                        Resync = ResyncAction.DropOneByte
                    };
            }
        }

        /// <summary>
        /// Low-level parsing with detailed status.
        /// Used internally by ProcessMessage.
        /// </summary>
        private static ParseStatus TryParseMessage(
            ReadOnlySpan<byte> data,
            out PingMessage? message,
            out int bytesConsumed)
        {
            message = null;
            bytesConsumed = 0;

            // Need at least frame header (4-byte length prefix)
            if (data.Length < FrameHeaderSize)
                return ParseStatus.NeedMoreData;

            // Decode uint32 LE length prefix
            uint payloadLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                data.Slice(0, FrameHeaderSize));

            // Defensive: reject absurd payload sizes
            // - Prevent overflow and huge allocations
            if (payloadLength > MaxPayloadSize || payloadLength > int.MaxValue)
            {
                return ParseStatus.InvalidFrame;
            }

            // Check if we have complete frame
            int totalFrameSize = FrameHeaderSize + (int)payloadLength;
            if (data.Length < totalFrameSize)
                return ParseStatus.NeedMoreData;

            // Parse protobuf payload
            try
            {
                byte[] protobufData = data.Slice(FrameHeaderSize, (int)payloadLength).ToArray();
                message = PingMessage.Parser.ParseFrom(protobufData);
                bytesConsumed = totalFrameSize;
                return ParseStatus.Ok;
            }
            catch
            {
                // Allocation failure or protobuf exception (rare)
                return ParseStatus.InvalidFrame;
            }
        }
    }
}
