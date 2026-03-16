// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <cstdint>
#include <cstddef>
#include <memory>
#include <string>
#include <vector>
#include <span>

#include "ping.pb.h"

// Forward declaration from PingProtocolHandler
enum class ParseStatus;

/// <summary>
/// Helpers for:
///  1) building demo PingMessage payloads,
///  2) serializing protobuf messages,
///  3) adding a tiny length-prefixed frame so the receiver can reassemble messages
///     over stream-like transports (e.g., DVC data callbacks).
///
/// Frame format (simple length-prefix):
///   [uint32 payload_length LE][protobuf bytes...]
///
/// Why frame at all?
/// - Protocol Buffers are not self-delimiting in a raw byte stream unless you use
///   “delimited” helpers (varint-length prefix).
/// - DVC callbacks can be “chunky” or “coalesced” depending on sender/stack; framing
///   keeps your protocol robust if you ever send multiple messages back-to-back.
///
/// Docs:
///  - Protobuf C++ API: https://protobuf.dev/reference/cpp/
///  - MessageLite Parse/Serialize: https://protobuf.dev/reference/cpp/api-docs/google.protobuf.message_lite/
/// </summary>
class PingMessageHelper
{
public:
    static constexpr std::size_t DEFAULT_PAYLOAD_SIZE = 5u * 1024u; // 5 KB
    static constexpr std::size_t FRAME_HEADER_SIZE = 4u;            // uint32 length prefix
    static constexpr std::size_t MAX_PAYLOAD_SIZE = 16u * 1024u * 1024u; // 16 MB

    /// <summary>
    /// Get the total frame size for a given protobuf payload size.
    /// </summary>
    [[nodiscard]] static constexpr std::size_t GetFrameSize(std::size_t protobufSize) noexcept
    {
        return FRAME_HEADER_SIZE + protobufSize;
    }
    /// <summary>
    /// Creates a PingMessage with a deterministic payload pattern (0..255 repeating).
    /// Deterministic payloads make corruption/offset bugs obvious in dumps.
    /// </summary>
    [[nodiscard]] static std::unique_ptr<rdp::plugin::protocol::PingMessage> CreatePingMessage(
        std::uint32_t sequenceNumber,
        std::int64_t utcTicks,
        std::size_t payloadSize = DEFAULT_PAYLOAD_SIZE,
        std::uint64_t renderHintId = 0,
        std::uint32_t renderHintType = 0);

    /// <summary>
    /// Non-throwing variant for hot/interop paths.
    /// Clamps oversized payloadSize to MAX_PAYLOAD_SIZE.
    /// Returns false only on allocation failure.
    ///
    /// Aligns with "never throw across callback boundaries" discipline.
    /// </summary>
    [[nodiscard]] static bool TryCreatePingMessage(
        std::uint32_t sequenceNumber,
        std::int64_t utcTicks,
        std::size_t payloadSize,
        std::uint64_t renderHintId,
        std::uint32_t renderHintType,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message) noexcept;

    /// <summary>
    /// Serialize protobuf and prepend a 4-byte little-endian length prefix.
    /// Zero-copy: uses ByteSizeLong() + SerializeToArray() directly into output buffer.
    ///
    /// Returns empty vector if payload exceeds MAX_PAYLOAD_SIZE.
    ///
    /// Docs:
    ///  - ByteSizeLong: https://protobuf.dev/reference/cpp/api-docs/google.protobuf.message_lite/
    ///  - SerializeToArray: https://protobuf.dev/reference/cpp/api-docs/google.protobuf.message_lite/
    /// </summary>
    [[nodiscard]] static std::vector<std::uint8_t> SerializeWithFraming(
        const rdp::plugin::protocol::PingMessage& message) noexcept;

    /// <summary>
    /// Parse a single framed message from a byte buffer.
    /// Returns false if the frame is incomplete or parsing fails.
    ///
    /// This is the “simple” variant for callers who don’t need streaming consumption.
    /// </summary>
    [[nodiscard]] static bool TryParseFramed(
        const std::uint8_t *buffer,
        std::size_t size,
        std::unique_ptr<rdp::plugin::protocol::PingMessage> &message) noexcept;

    /// <summary>
    /// Parse a single framed message and report how many bytes were consumed.
    ///
    /// Streaming receiver pattern:
    ///  - append incoming bytes into a growable buffer,
    ///  - call TryParseFramed(..., bytesConsumed),
    ///  - if true: erase/advance bytesConsumed bytes and loop,
    ///  - if false: keep buffering until a full frame arrives.
    ///
    /// Contract:
    ///  - On success: bytesConsumed == FRAME_HEADER_SIZE + payload_length.
    ///  - On failure: bytesConsumed == 0 (treat as “need more bytes”).
    ///
    /// Docs:
    ///  - ParseFromArray: https://protobuf.dev/reference/cpp/api-docs/google.protobuf.message_lite/
    /// </summary>
    [[nodiscard]] static bool TryParseFramed(
        const std::uint8_t *buffer,
        std::size_t size,
        std::unique_ptr<rdp::plugin::protocol::PingMessage> &message,
        std::size_t &bytesConsumed) noexcept;

    /// <summary>
    /// Modern C++ overload using std::span (matches C# ReadOnlySpan&lt;byte&gt; pattern).
    /// 
    /// Why std::span:
    /// - Cheap slice (no copying)
    /// - cbSize authoritative (COM callback contract)
    /// - Type-safe bounds checking
    /// - Matches C# span-first design
    ///
    /// Usage in DVC callback:
    ///   auto span = std::span&lt;const std::uint8_t&gt;(pBuffer, cbSize);
    ///   if (TryParseFramed(span, message, bytesConsumed)) { ... }
    ///
    /// Docs:
    /// - std::span: https://en.cppreference.com/w/cpp/container/span
    /// </summary>
    [[nodiscard]] static bool TryParseFramed(
        std::span<const std::uint8_t> buffer,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message,
        std::size_t& bytesConsumed) noexcept;

    static int GetFrameSize(int protobufDataSize);

    static std::string ToDebugString(const rdp::plugin::protocol::PingMessage &message);
};
