// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <cstdint>
#include <cstddef>
#include <memory>
#include <span>

#include "ping.pb.h"

/// <summary>
/// Resync action for streaming transports when encountering invalid frames.
/// </summary>
enum class ResyncAction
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
};

/// <summary>
/// Result of processing a protocol message.
/// Separates "protocol decisions" from "transport callback" logic.
/// 
/// This mirrors the C# PingProtocolHandler.ProcessMessage pattern where:
/// - COM callback receives bytes
/// - Slices to cbSize (authoritative)
/// - Calls ProcessMessage(span)
/// - Result drives echo decision, render hint extraction, logging
///
/// Docs:
/// - std::span: https://en.cppreference.com/w/cpp/container/span
/// </summary>
struct PingProtocolResult
{
    /// <summary>
    /// Parsed message (nullptr if parsing failed or incomplete frame).
    /// </summary>
    std::unique_ptr<rdp::plugin::protocol::PingMessage> message;

    /// <summary>
    /// Number of bytes consumed from the input buffer.
    /// 0 means need more data or invalid frame.
    /// </summary>
    std::size_t bytesConsumed = 0;

    /// <summary>
    /// Whether to echo the received bytes back to sender.
    /// C# "defensive echo" behavior: echo even on parse failure for testing.
    /// </summary>
    bool shouldEcho = true;

    /// <summary>
    /// Render hint ID extracted from message (0 = no hint / clear hints).
    /// </summary>
    std::uint64_t renderHintId = 0;

    /// <summary>
    /// Render hint type extracted from message.
    /// </summary>
    std::uint32_t renderHintType = 0;

    /// <summary>
    /// Suggested resync action for streaming receivers.
    /// </summary>
    ResyncAction resync = ResyncAction::None;
};

/// <summary>
/// Parse status distinguishing different failure modes.
/// Enables robust streaming: buffer more vs. drop corrupt data.
///
/// Pattern:
/// - NeedMoreData: incomplete frame, buffer and wait
/// - InvalidFrame: bad length prefix or corrupt protobuf, drop/resync
/// - Ok: frame parsed successfully
/// </summary>
enum class ParseStatus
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
};

/// <summary>
/// Protocol handler for PingMessage frames.
/// Separates protocol decisions from DVC transport callback logic.
///
/// Mirrors C# PingProtocolHandler pattern:
/// - Accepts std::span (cheap slice, cbSize authoritative)
/// - Returns structured result driving echo/render hint decisions
/// - Never throws from hot paths (returns ParseStatus instead)
///
/// Threading:
/// - Stateless processing (no member state)
/// - Safe to call from any thread
/// - Each channel callback maintains its own parsing buffer if needed
/// </summary>
class PingProtocolHandler
{
public:
    /// <summary>
    /// Frame header size (4-byte LE length prefix).
    /// </summary>
    static constexpr std::size_t FrameHeaderSize = 4u;

    /// <summary>
    /// Maximum allowed payload size (16 MB).
    /// Matches PingMessageHelper::MAX_PAYLOAD_SIZE.
    /// </summary>
    static constexpr std::size_t MaxPayloadSize = 16u * 1024u * 1024u;

    /// <summary>
    /// Process a message from a byte buffer (zero-copy pattern).
    /// Returns structured result driving protocol decisions.
    ///
    /// Threading: Stateless, safe from any thread.
    /// Exception: noexcept (never throws from callback hot path).
    /// </summary>
    [[nodiscard]] static PingProtocolResult ProcessMessage(std::span<const std::uint8_t> data) noexcept;

private:
    /// <summary>
    /// Low-level parsing with detailed status.
    /// Used internally by ProcessMessage.
    /// </summary>
    [[nodiscard]] static ParseStatus TryParseMessage(
        std::span<const std::uint8_t> data,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message,
        std::size_t& bytesConsumed) noexcept;
};
