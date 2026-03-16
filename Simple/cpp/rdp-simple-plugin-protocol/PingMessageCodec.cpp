// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "PingMessageCodec.h"

#include <sstream>

using namespace rdp::plugin::protocol;
using namespace rdp::plugin::protocol::detail;

// Pattern fill helper: 0..255 repeating
static void FillPattern(std::span<std::uint8_t> buf) noexcept
{
    for (std::size_t i = 0; i < buf.size(); ++i)
        buf[i] = static_cast<std::uint8_t>(i % 256);
}

std::unique_ptr<PingMessage> PingMessageCodec::CreatePingMessage(
    std::uint32_t sequenceNumber,
    std::int64_t utcTicks,
    std::size_t payloadSize)
{
    if (payloadSize > MAX_PAYLOAD_SIZE)
        throw std::invalid_argument("payloadSize exceeds MAX_PAYLOAD_SIZE");

    std::unique_ptr<PingMessage> message;
    if (!TryCreatePingMessage(sequenceNumber, utcTicks, payloadSize, message))
        throw std::bad_alloc();
    return message;
}

bool PingMessageCodec::TryCreatePingMessage(
    std::uint32_t sequenceNumber,
    std::int64_t utcTicks,
    std::size_t payloadSize,
    std::unique_ptr<PingMessage>& message) noexcept
{
    message = nullptr;

    if (payloadSize > MAX_PAYLOAD_SIZE)
        payloadSize = MAX_PAYLOAD_SIZE;

    try
    {
        auto msg = std::make_unique<PingMessage>();
        msg->sequenceNumber = sequenceNumber;
        msg->utcTicks = utcTicks;
        msg->payload.resize(payloadSize);  // only throws here
        FillPattern(msg->payload);
        message = std::move(msg);
        return true;
    }
    catch (...)
    {
        return false;  // allocation failure
    }
}

std::vector<std::uint8_t> PingMessageCodec::SerializeWithFraming(
    const PingMessage& message) noexcept
{
    const std::uint32_t payloadSize = static_cast<std::uint32_t>(message.payload.size());
    const std::uint32_t messageLength = static_cast<std::uint32_t>(MESSAGE_HEADER_SIZE + message.payload.size());
    const std::size_t frameSize = FRAME_HEADER_SIZE + messageLength;
    
    std::vector<std::uint8_t> frame;
    try
    {
        frame.resize(frameSize);
    }
    catch (...)
    {
        return {};  // allocation failure
    }

    std::uint8_t* p = frame.data();
    write_le(p, messageLength);              // Frame length prefix
    write_le(p, message.sequenceNumber);     // Message fields
    write_le(p, message.utcTicks);
    write_le(p, payloadSize);

    if (!message.payload.empty())
        std::memcpy(p, message.payload.data(), message.payload.size());

    return frame;
}

std::vector<std::uint8_t> PingMessageCodec::Serialize(
    const PingMessage& message) noexcept
{
    // Implement via SerializeWithFraming and strip the 4-byte prefix
    auto framed = SerializeWithFraming(message);
    if (framed.size() < FRAME_HEADER_SIZE)
        return {};
    
    return std::vector<std::uint8_t>(framed.begin() + FRAME_HEADER_SIZE, framed.end());
}

bool PingMessageCodec::TryParse(
    const std::uint8_t* buffer,
    std::size_t size,
    std::unique_ptr<PingMessage>& message) noexcept
{
    message = nullptr;

    if (!buffer || size < MESSAGE_HEADER_SIZE)
        return false;

    const std::uint8_t* p = buffer;
    const std::uint8_t* end = buffer + size;

    std::uint32_t seq = 0;
    std::int64_t ticks = 0;
    std::uint32_t payloadSize = 0;

    if (!read_le(p, end, seq)) return false;
    if (!read_le(p, end, ticks)) return false;
    if (!read_le(p, end, payloadSize)) return false;

    if (payloadSize > MAX_PAYLOAD_SIZE)
        return false;

    if (static_cast<std::size_t>(end - p) < payloadSize)
        return false;

    try
    {
        auto msg = std::make_unique<PingMessage>();  // may throw
        msg->sequenceNumber = seq;
        msg->utcTicks = ticks;

        if (payloadSize > 0)
        {
            msg->payload.resize(payloadSize);  // may throw
            std::memcpy(msg->payload.data(), p, payloadSize);
        }

        message = std::move(msg);
        return true;
    }
    catch (...)
    {
        return false;  // allocation failure
    }
}

FrameParseStatus PingMessageCodec::TryParseFramed(
    std::span<const std::uint8_t> buffer,
    std::unique_ptr<PingMessage>& message,
    std::size_t& bytesConsumed) noexcept
{
    message = nullptr;
    bytesConsumed = 0;

    if (buffer.size() < FRAME_HEADER_SIZE)
        return FrameParseStatus::NeedMoreData;

    const std::uint8_t* p = buffer.data();
    const std::uint8_t* end = p + buffer.size();

    std::uint32_t messageLength = 0;
    if (!read_le(p, end, messageLength))
        return FrameParseStatus::NeedMoreData;

    if (messageLength > MAX_PAYLOAD_SIZE + MESSAGE_HEADER_SIZE)
        return FrameParseStatus::InvalidFrame;

    if (static_cast<std::size_t>(end - p) < messageLength)
        return FrameParseStatus::NeedMoreData;

    if (!TryParse(p, messageLength, message))
        return FrameParseStatus::InvalidFrame;

    bytesConsumed = FRAME_HEADER_SIZE + messageLength;
    return FrameParseStatus::Ok;
}

bool PingMessageCodec::TryParseFramed(
    const std::uint8_t* buffer,
    std::size_t size,
    std::unique_ptr<PingMessage>& message) noexcept
{
    std::size_t ignored = 0;
    return TryParseFramed(buffer, size, message, ignored);
}

bool PingMessageCodec::TryParseFramed(
    const std::uint8_t* buffer,
    std::size_t size,
    std::unique_ptr<PingMessage>& message,
    std::size_t& bytesConsumed) noexcept
{
    return TryParseFramed(std::span<const std::uint8_t>(buffer, size), message, bytesConsumed) == FrameParseStatus::Ok;
}

std::string PingMessageCodec::ToDebugString(const PingMessage& message)
{
    std::ostringstream oss;
    oss << "PingMessage { seq=" << message.sequenceNumber
        << ", ticks=" << message.utcTicks
        << ", payloadSize=" << message.payload.size()
        << " }";
    return oss.str();
}
