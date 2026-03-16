// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "PingMessageHelper.h"
#include "ping.pb.h"

#include <algorithm> // std::copy
#include <limits>    // std::numeric_limits
#include <sstream>
#include <iomanip>

std::unique_ptr<rdp::plugin::protocol::PingMessage> PingMessageHelper::CreatePingMessage(
    std::uint32_t sequenceNumber,
    std::int64_t utcTicks,
    std::size_t payloadSize,
    std::uint64_t renderHintId,
    std::uint32_t renderHintType)
{
    if (payloadSize > MAX_PAYLOAD_SIZE)
        throw std::invalid_argument("payloadSize exceeds MAX_PAYLOAD_SIZE");

    auto message = std::make_unique<rdp::plugin::protocol::PingMessage>();
    message->set_sequence_number(sequenceNumber);
    message->set_utc_ticks(utcTicks);

    // Deterministic payload pattern: 0..255 repeating.
    // Useful for debugging truncation/corruption without needing randomness.
    std::string payload;
    payload.resize(payloadSize);
    auto* p = reinterpret_cast<std::uint8_t*>(payload.data());
    for (std::size_t i = 0; i < payloadSize; ++i)
        p[i] = static_cast<std::uint8_t>(i & 0xFF);

    message->set_payload(std::move(payload));
    message->set_render_hint_id(renderHintId);
    message->set_render_hint_type(renderHintType);
    return message;
}

bool PingMessageHelper::TryCreatePingMessage(
    std::uint32_t sequenceNumber,
    std::int64_t utcTicks,
    std::size_t payloadSize,
    std::uint64_t renderHintId,
    std::uint32_t renderHintType,
    std::unique_ptr<rdp::plugin::protocol::PingMessage>& message) noexcept
{
    message = nullptr;

    // Clamp to valid range (never throw from hot path)
    if (payloadSize > MAX_PAYLOAD_SIZE)
        payloadSize = MAX_PAYLOAD_SIZE;

    try
    {
        auto msg = std::make_unique<rdp::plugin::protocol::PingMessage>();
        msg->set_sequence_number(sequenceNumber);
        msg->set_utc_ticks(utcTicks);

        // Deterministic payload pattern: 0..255 repeating (optimized)
        std::string payload;
        payload.resize(payloadSize);
        auto* p = reinterpret_cast<std::uint8_t*>(payload.data());
        for (std::size_t i = 0; i < payloadSize; ++i)
            p[i] = static_cast<std::uint8_t>(i & 0xFF);

        msg->set_payload(std::move(payload));
        msg->set_render_hint_id(renderHintId);
        msg->set_render_hint_type(renderHintType);
        
        message = std::move(msg);
        return true;
    }
    catch (...)
    {
        return false; // Allocation failure
    }
}

std::vector<std::uint8_t> PingMessageHelper::SerializeWithFraming(
    const rdp::plugin::protocol::PingMessage& message) noexcept
{
    // Zero-copy serialization: ByteSizeLong() + SerializeToArray() directly into output.
    // Docs: https://protobuf.dev/reference/cpp/api-docs/google.protobuf.message_lite/
    const auto payloadSize64 = message.ByteSizeLong();
    if (payloadSize64 > MAX_PAYLOAD_SIZE)
    {
        // Payload exceeds protocol limit: return empty (caller should log/handle)
        return {};
    }

    const auto payloadSize = static_cast<std::uint32_t>(payloadSize64);

    // Frame = [4-byte length LE] + [protobuf bytes]
    std::vector<std::uint8_t> frame;
    frame.resize(FRAME_HEADER_SIZE + payloadSize);

    // Length prefix: little-endian (stable across architectures)
    frame[0] = static_cast<std::uint8_t>(payloadSize);
    frame[1] = static_cast<std::uint8_t>(payloadSize >> 8);
    frame[2] = static_cast<std::uint8_t>(payloadSize >> 16);
    frame[3] = static_cast<std::uint8_t>(payloadSize >> 24);

    // Serialize directly into the tail (no intermediate allocation)
    if (!message.SerializeToArray(frame.data() + FRAME_HEADER_SIZE, static_cast<int>(payloadSize)))
    {
        // Serialization failed (rare): return empty
        return {};
    }

    return frame;
}

bool PingMessageHelper::TryParseFramed(
    const std::uint8_t* buffer,
    std::size_t size,
    std::unique_ptr<rdp::plugin::protocol::PingMessage>& message) noexcept
{
    std::size_t ignored = 0;
    return TryParseFramed(buffer, size, message, ignored);
}

bool PingMessageHelper::TryParseFramed(
    const std::uint8_t* buffer,
    std::size_t size,
    std::unique_ptr<rdp::plugin::protocol::PingMessage>& message,
    std::size_t& bytesConsumed) noexcept
{
    message = nullptr;
    bytesConsumed = 0;

    if (!buffer || size < FRAME_HEADER_SIZE)
        return false;

    // Decode uint32 LE length prefix
    const std::uint32_t payloadLength =
        static_cast<std::uint32_t>(buffer[0]) |
        (static_cast<std::uint32_t>(buffer[1]) << 8) |
        (static_cast<std::uint32_t>(buffer[2]) << 16) |
        (static_cast<std::uint32_t>(buffer[3]) << 24);

    // Defensive: reject absurd payload sizes
    // - ParseFromArray takes `int` length
    // - Prevent overflow and huge allocations
    if (payloadLength > MAX_PAYLOAD_SIZE ||
        payloadLength > static_cast<std::uint32_t>((std::numeric_limits<int>::max)()))
    {
        return false;
    }

    // Check if we have complete frame
    const std::size_t totalFrameSize = FRAME_HEADER_SIZE + static_cast<std::size_t>(payloadLength);
    if (size < totalFrameSize)
        return false;

    // Parse protobuf payload
    auto parsedMessage = std::make_unique<rdp::plugin::protocol::PingMessage>();
    
    // Docs: https://protobuf.dev/reference/cpp/api-docs/google.protobuf.message_lite/
    const std::uint8_t* payloadStart = buffer + FRAME_HEADER_SIZE;
    if (!parsedMessage->ParseFromArray(payloadStart, static_cast<int>(payloadLength)))
    {
        return false;
    }

    // Success
    message = std::move(parsedMessage);
    bytesConsumed = totalFrameSize;
    return true;
}

bool PingMessageHelper::TryParseFramed(
    std::span<const std::uint8_t> buffer,
    std::unique_ptr<rdp::plugin::protocol::PingMessage>& message,
    std::size_t& bytesConsumed) noexcept
{
    return TryParseFramed(buffer.data(), buffer.size(), message, bytesConsumed);
}

std::string PingMessageHelper::ToDebugString(const rdp::plugin::protocol::PingMessage& message)
{
    std::ostringstream oss;
    oss << "PingMessage[Seq=" << message.sequence_number()
        << ", Ticks=" << message.utc_ticks()
        << ", PayloadSize=" << message.payload().size()
        << ", RenderHintId=" << message.render_hint_id()
        << ", RenderHintType=" << message.render_hint_type()
        << "]";
    return oss.str();
}
