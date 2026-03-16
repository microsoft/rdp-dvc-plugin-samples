// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <bit>
#include <cstdint>
#include <cstddef>
#include <cstring>
#include <memory>
#include <string>
#include <span>

#include "PingMessage.h"

namespace rdp::plugin::protocol::detail
{
    // Endian safety guard
    static_assert(std::endian::native == std::endian::little,
                  "This sample assumes little-endian. Add byteswap for big-endian.");

    // Little-endian write helper
    template <class T>
    inline void write_le(std::uint8_t*& p, T v) noexcept
    {
        std::memcpy(p, &v, sizeof(T));
        p += sizeof(T);
    }

    // Little-endian read helper
    template <class T>
    inline bool read_le(const std::uint8_t*& p, const std::uint8_t* end, T& out) noexcept
    {
        if (static_cast<std::size_t>(end - p) < sizeof(T)) return false;
        std::memcpy(&out, p, sizeof(T));
        p += sizeof(T);
        return true;
    }
}

/// <summary>
/// Frame parse result for TryParseFramed.
/// </summary>
enum class FrameParseStatus
{
    Ok,              // Parsed successfully, bytesConsumed set
    NeedMoreData,    // Incomplete frame, need more bytes
    InvalidFrame     // Absurd length or corrupt data
};

/// <summary>
/// Binary serialization codec for PingMessage.
/// Wire format: [seq:u32][ticks:i64][payloadLen:u32][payload]
/// Frame format: [messageLen:u32][message]
/// </summary>
class PingMessageCodec
{
public:
    static constexpr std::size_t DEFAULT_PAYLOAD_SIZE = 5u * 1024u;
    static constexpr std::size_t MESSAGE_HEADER_SIZE = 16u;  // seq(4) + ticks(8) + len(4)
    static constexpr std::size_t FRAME_HEADER_SIZE = 4u;
    static constexpr std::size_t MAX_PAYLOAD_SIZE = 16u * 1024u * 1024u;

    // Factory methods
    [[nodiscard]] static std::unique_ptr<rdp::plugin::protocol::PingMessage> CreatePingMessage(
        std::uint32_t sequenceNumber,
        std::int64_t utcTicks,
        std::size_t payloadSize = DEFAULT_PAYLOAD_SIZE);

    [[nodiscard]] static bool TryCreatePingMessage(
        std::uint32_t sequenceNumber,
        std::int64_t utcTicks,
        std::size_t payloadSize,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message) noexcept;

    // Serialization
    [[nodiscard]] static std::vector<std::uint8_t> SerializeWithFraming(
        const rdp::plugin::protocol::PingMessage& message) noexcept;

    [[nodiscard]] static std::vector<std::uint8_t> Serialize(
        const rdp::plugin::protocol::PingMessage& message) noexcept;

    // Parsing
    [[nodiscard]] static bool TryParse(
        const std::uint8_t* buffer,
        std::size_t size,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message) noexcept;

    [[nodiscard]] static FrameParseStatus TryParseFramed(
        std::span<const std::uint8_t> buffer,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message,
        std::size_t& bytesConsumed) noexcept;

    [[nodiscard]] static bool TryParseFramed(
        const std::uint8_t* buffer,
        std::size_t size,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message) noexcept;

    [[nodiscard]] static bool TryParseFramed(
        const std::uint8_t* buffer,
        std::size_t size,
        std::unique_ptr<rdp::plugin::protocol::PingMessage>& message,
        std::size_t& bytesConsumed) noexcept;

    // Debug
    static std::string ToDebugString(const rdp::plugin::protocol::PingMessage& message);
};
