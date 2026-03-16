// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
// ping_message_codec.h - Binary serialization for PingMessage
// Compatible with all Simple implementations (cpp, rust, dotnet, python, go)

#include "ping_message.h"
#include <bit>
#include <cstring>
#include <memory>
#include <optional>
#include <span>
#include <vector>

namespace rdp::dvc::protocol {

// Ensure little-endian
static_assert(std::endian::native == std::endian::little,
              "This sample assumes little-endian. Add byteswap for big-endian.");

/// Frame parse status
enum class FrameParseStatus {
    Ok,            // Parsed successfully
    NeedMoreData,  // Incomplete frame
    InvalidFrame   // Corrupt or absurd length
};

/// Binary codec for PingMessage
class PingMessageCodec {
public:
    static constexpr std::size_t DEFAULT_PAYLOAD_SIZE = 5u * 1024u;  // 5120 bytes for fragmentation demo
    static constexpr std::size_t MESSAGE_HEADER_SIZE = 16u;  // seq(4) + ticks(8) + len(4)
    static constexpr std::size_t FRAME_HEADER_SIZE = 4u;
    static constexpr std::size_t MAX_PAYLOAD_SIZE = 16u * 1024u * 1024u;

    // Create a ping message with deterministic payload pattern
    static std::unique_ptr<PingMessage> CreatePingMessage(
        std::uint32_t sequenceNumber,
        std::int64_t utcTicks,
        std::size_t payloadSize = DEFAULT_PAYLOAD_SIZE);

    // Serialize with length-prefix framing
    static std::vector<std::uint8_t> SerializeWithFraming(const PingMessage& message) noexcept;

    // Serialize without framing
    static std::vector<std::uint8_t> Serialize(const PingMessage& message) noexcept;

    // Parse from buffer
    static bool TryParse(
        const std::uint8_t* buffer,
        std::size_t size,
        std::unique_ptr<PingMessage>& message) noexcept;

    // Parse with framing, returns bytes consumed
    static FrameParseStatus TryParseFramed(
        std::span<const std::uint8_t> buffer,
        std::unique_ptr<PingMessage>& message,
        std::size_t& bytesConsumed) noexcept;

private:
    // Little-endian helpers
    template <typename T>
    static void WriteLe(std::uint8_t*& p, T v) noexcept {
        std::memcpy(p, &v, sizeof(T));
        p += sizeof(T);
    }

    template <typename T>
    static bool ReadLe(const std::uint8_t*& p, const std::uint8_t* end, T& out) noexcept {
        if (static_cast<std::size_t>(end - p) < sizeof(T)) return false;
        std::memcpy(&out, p, sizeof(T));
        p += sizeof(T);
        return true;
    }
};

} // namespace rdp::dvc::protocol
