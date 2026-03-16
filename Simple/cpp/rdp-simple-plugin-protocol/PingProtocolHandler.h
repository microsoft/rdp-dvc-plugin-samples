// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <cstdint>
#include <cstddef>
#include <memory>
#include <span>

#include "PingMessage.h"
#include "PingMessageCodec.h"

/// <summary>
/// Resync action for streaming transports when encountering invalid frames.
/// </summary>
enum class ResyncAction
{
    None,         // No action needed (frame OK or need more data)
    DropOneByte,  // Drop 1 byte and retry parsing (corrupt frame detected)
    DropAll       // Drop entire buffer and restart (catastrophic corruption)
};

/// <summary>
/// Result of processing a protocol message.
/// </summary>
struct PingProtocolResult
{
    std::unique_ptr<rdp::plugin::protocol::PingMessage> message;
    bool shouldEcho = false;
    std::size_t bytesConsumed = 0;
    ResyncAction resync = ResyncAction::None;
};

/// <summary>
/// Protocol handler for ping messages.
/// Provides framed message processing with resync guidance.
/// </summary>
class PingProtocolHandler
{
public:
    [[nodiscard]] static PingProtocolResult ProcessMessage(std::span<const std::uint8_t> data) noexcept
    {
        PingProtocolResult result;
        result.shouldEcho = !data.empty();

        if (data.empty())
        {
            result.resync = ResyncAction::None;
            return result;
        }

        switch (PingMessageCodec::TryParseFramed(data, result.message, result.bytesConsumed))
        {
        case FrameParseStatus::Ok:
            result.resync = ResyncAction::None;
            break;

        case FrameParseStatus::InvalidFrame:
            result.resync = ResyncAction::DropOneByte;
            break;

        case FrameParseStatus::NeedMoreData:
        default:
            result.resync = ResyncAction::None;
            break;
        }

        return result;
    }
};
