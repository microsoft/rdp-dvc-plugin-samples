// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
// ping_message.h - Protocol message structure
// Matches the wire format used by all Simple implementations

#include <cstdint>
#include <vector>

namespace rdp::dvc::protocol {

/// Ping message for RDP DVC data flow testing.
///
/// Protocol (raw message bytes, little-endian):
///   [sequenceNumber: uint32][utcTicks: int64][payloadSize: uint32][payload: byte[]]
///   Header size = 16 bytes.
struct PingMessage {
    std::uint32_t sequenceNumber = 0;
    std::int64_t utcTicks = 0;
    std::vector<std::uint8_t> payload;
};

} // namespace rdp::dvc::protocol
