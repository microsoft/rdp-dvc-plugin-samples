// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once

#include <cstdint>
#include <vector>

namespace rdp::plugin::protocol {

/// <summary>
/// Ping message for RDP DVC data flow testing.
///
/// Protocol (raw message bytes, little-endian):
///   [sequenceNumber: uint32][utcTicks: int64][payloadSize: uint32][payload: byte[]]
///   Header size = 16 bytes.
/// </summary>
struct PingMessage
{
    std::uint32_t sequenceNumber = 0;
    std::int64_t utcTicks = 0;
    std::vector<std::uint8_t> payload;
};

} // namespace rdp::plugin::protocol
