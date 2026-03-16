// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Rdp.Simple.Plugin.Protocol;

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
/// Result of processing a protocol message.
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
    /// Simple plugin always echoes.
    /// </summary>
    public bool ShouldEcho { get; init; }

    /// <summary>
    /// Suggested resync action for streaming receivers.
    /// </summary>
    public ResyncAction Resync { get; init; }
}

/// <summary>
/// Protocol handler for PingMessage frames.
/// </summary>
public static class PingProtocolHandler
{
    /// <summary>
    /// Process a message from a byte buffer.
    /// Returns structured result driving protocol decisions.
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
                Resync = ResyncAction.None
            };
        }

        // Try parsing with detailed status
        var status = PingMessageCodec.TryParseFramedWithStatus(data, out var message, out int bytesConsumed);

        return status switch
        {
            FrameParseStatus.Ok => new PingProtocolResult
            {
                Message = message,
                BytesConsumed = bytesConsumed,
                ShouldEcho = true,
                Resync = ResyncAction.None
            },

            FrameParseStatus.NeedMoreData => new PingProtocolResult
            {
                Message = null,
                BytesConsumed = 0,
                ShouldEcho = true, // Defensive echo for testing
                Resync = ResyncAction.None
            },

            _ => new PingProtocolResult // InvalidFrame
            {
                Message = null,
                BytesConsumed = 0,
                ShouldEcho = true, // Defensive echo for testing
                Resync = ResyncAction.DropOneByte
            }
        };
    }
}
