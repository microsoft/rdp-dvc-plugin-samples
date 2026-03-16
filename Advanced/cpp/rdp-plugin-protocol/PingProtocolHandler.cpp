// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "PingProtocolHandler.h"

#include <limits>

PingProtocolResult PingProtocolHandler::ProcessMessage(std::span<const std::uint8_t> data) noexcept
{
    PingProtocolResult result;

    // Empty span: no echo, nothing to process
    if (data.empty())
    {
        result.shouldEcho = false;
        result.bytesConsumed = 0;
        result.resync = ResyncAction::None;
        return result;
    }

    // Try parsing with detailed status
    ParseStatus status = TryParseMessage(data, result.message, result.bytesConsumed);

    switch (status)
    {
    case ParseStatus::Ok:
        // Parse succeeded: extract render hint fields
        result.shouldEcho = true;
        result.resync = ResyncAction::None;
        if (result.message)
        {
            result.renderHintId = result.message->render_hint_id();
            result.renderHintType = result.message->render_hint_type();
        }
        break;

    case ParseStatus::NeedMoreData:
        // Incomplete frame: defensive echo for testing, wait for more data
        result.shouldEcho = true;
        result.bytesConsumed = 0;
        result.resync = ResyncAction::None;
        break;

    case ParseStatus::InvalidFrame:
        // Corrupt frame: defensive echo for testing, suggest drop 1 byte to resync
        result.shouldEcho = true;
        result.bytesConsumed = 0;
        result.resync = ResyncAction::DropOneByte;
        break;
    }

    return result;
}

ParseStatus PingProtocolHandler::TryParseMessage(
    std::span<const std::uint8_t> data,
    std::unique_ptr<rdp::plugin::protocol::PingMessage>& message,
    std::size_t& bytesConsumed) noexcept
{
    message = nullptr;
    bytesConsumed = 0;

    // Need at least frame header (4-byte length prefix)
    if (data.size() < FrameHeaderSize)
        return ParseStatus::NeedMoreData;

    // Decode uint32 LE length prefix
    const std::uint32_t payloadLength =
        static_cast<std::uint32_t>(data[0]) |
        (static_cast<std::uint32_t>(data[1]) << 8) |
        (static_cast<std::uint32_t>(data[2]) << 16) |
        (static_cast<std::uint32_t>(data[3]) << 24);

    // Defensive: reject absurd payload sizes
    // - ParseFromArray takes `int` length
    // - Prevent overflow and huge allocations
    if (payloadLength > MaxPayloadSize ||
        payloadLength > static_cast<std::uint32_t>((std::numeric_limits<int>::max)()))
    {
        return ParseStatus::InvalidFrame;
    }

    // Check if we have complete frame
    const std::size_t totalFrameSize = FrameHeaderSize + static_cast<std::size_t>(payloadLength);
    if (data.size() < totalFrameSize)
        return ParseStatus::NeedMoreData;

    // Parse protobuf payload
    try
    {
        auto parsedMessage = std::make_unique<rdp::plugin::protocol::PingMessage>();
        
        // Docs: https://protobuf.dev/reference/cpp/api-docs/google.protobuf.message_lite/
        const std::uint8_t* payloadStart = data.data() + FrameHeaderSize;
        if (!parsedMessage->ParseFromArray(payloadStart, static_cast<int>(payloadLength)))
        {
            return ParseStatus::InvalidFrame;
        }

        // Success
        message = std::move(parsedMessage);
        bytesConsumed = totalFrameSize;
        return ParseStatus::Ok;
    }
    catch (...)
    {
        // Allocation failure or protobuf exception (rare)
        return ParseStatus::InvalidFrame;
    }
}
