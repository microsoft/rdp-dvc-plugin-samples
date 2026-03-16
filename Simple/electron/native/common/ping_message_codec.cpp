// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// ping_message_codec.cpp - Binary serialization implementation

#include "ping_message_codec.h"

namespace rdp::dvc::protocol {

std::unique_ptr<PingMessage> PingMessageCodec::CreatePingMessage(
    std::uint32_t sequenceNumber,
    std::int64_t utcTicks,
    std::size_t payloadSize)
{
    auto msg = std::make_unique<PingMessage>();
    msg->sequenceNumber = sequenceNumber;
    msg->utcTicks = utcTicks;

    // Deterministic payload pattern (0..255 repeating)
    msg->payload.resize(payloadSize);
    for (std::size_t i = 0; i < payloadSize; ++i) {
        msg->payload[i] = static_cast<std::uint8_t>(i & 0xFF);
    }

    return msg;
}

std::vector<std::uint8_t> PingMessageCodec::SerializeWithFraming(const PingMessage& message) noexcept
{
    const std::size_t messageSize = MESSAGE_HEADER_SIZE + message.payload.size();
    std::vector<std::uint8_t> buffer(FRAME_HEADER_SIZE + messageSize);

    std::uint8_t* p = buffer.data();

    // Frame header: message length (excludes frame header itself)
    WriteLe(p, static_cast<std::uint32_t>(messageSize));

    // Message header
    WriteLe(p, message.sequenceNumber);
    WriteLe(p, message.utcTicks);
    WriteLe(p, static_cast<std::uint32_t>(message.payload.size()));

    // Payload
    if (!message.payload.empty()) {
        std::memcpy(p, message.payload.data(), message.payload.size());
    }

    return buffer;
}

std::vector<std::uint8_t> PingMessageCodec::Serialize(const PingMessage& message) noexcept
{
    const std::size_t messageSize = MESSAGE_HEADER_SIZE + message.payload.size();
    std::vector<std::uint8_t> buffer(messageSize);

    std::uint8_t* p = buffer.data();

    // Message header
    WriteLe(p, message.sequenceNumber);
    WriteLe(p, message.utcTicks);
    WriteLe(p, static_cast<std::uint32_t>(message.payload.size()));

    // Payload
    if (!message.payload.empty()) {
        std::memcpy(p, message.payload.data(), message.payload.size());
    }

    return buffer;
}

bool PingMessageCodec::TryParse(
    const std::uint8_t* buffer,
    std::size_t size,
    std::unique_ptr<PingMessage>& message) noexcept
{
    if (!buffer || size < MESSAGE_HEADER_SIZE) {
        return false;
    }

    const std::uint8_t* p = buffer;
    const std::uint8_t* end = buffer + size;

    std::uint32_t seq = 0;
    std::int64_t ticks = 0;
    std::uint32_t payloadLen = 0;

    if (!ReadLe(p, end, seq)) return false;
    if (!ReadLe(p, end, ticks)) return false;
    if (!ReadLe(p, end, payloadLen)) return false;

    // Sanity check
    if (payloadLen > MAX_PAYLOAD_SIZE) return false;
    if (static_cast<std::size_t>(end - p) < payloadLen) return false;

    auto msg = std::make_unique<PingMessage>();
    msg->sequenceNumber = seq;
    msg->utcTicks = ticks;

    if (payloadLen > 0) {
        msg->payload.assign(p, p + payloadLen);
    }

    message = std::move(msg);
    return true;
}

FrameParseStatus PingMessageCodec::TryParseFramed(
    std::span<const std::uint8_t> buffer,
    std::unique_ptr<PingMessage>& message,
    std::size_t& bytesConsumed) noexcept
{
    bytesConsumed = 0;

    if (buffer.size() < FRAME_HEADER_SIZE) {
        return FrameParseStatus::NeedMoreData;
    }

    // Read frame length
    std::uint32_t frameLen = 0;
    std::memcpy(&frameLen, buffer.data(), sizeof(frameLen));

    // Sanity check
    if (frameLen > MAX_PAYLOAD_SIZE + MESSAGE_HEADER_SIZE) {
        return FrameParseStatus::InvalidFrame;
    }

    const std::size_t totalLen = FRAME_HEADER_SIZE + frameLen;
    if (buffer.size() < totalLen) {
        return FrameParseStatus::NeedMoreData;
    }

    // Parse message
    if (!TryParse(buffer.data() + FRAME_HEADER_SIZE, frameLen, message)) {
        return FrameParseStatus::InvalidFrame;
    }

    bytesConsumed = totalLen;
    return FrameParseStatus::Ok;
}

} // namespace rdp::dvc::protocol
