// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// Package protocol provides the wire protocol implementation for the Simple RDP DVC plugin.
// It defines the PingMessage structure and codec for serialization/deserialization.
package protocol

import (
	"fmt"
	"time"
)

// PingMessage represents a simple ping message structure.
//
// Wire format (little-endian):
//   - sequenceNumber: uint32 (4 bytes)
//   - utcTicks: uint64 (8 bytes) - 100ns ticks, two's complement encoding
//   - payload: variable length byte array
type PingMessage struct {
	// SequenceNumber for tracking ping/pong pairs.
	SequenceNumber uint32

	// UtcTicks is the UTC timestamp in 100-nanosecond ticks.
	// 100-nanosecond intervals since January 1, 0001 UTC (always non-negative).
	UtcTicks uint64

	// Payload data (deterministic pattern for testing).
	// nil means no payload.
	Payload []byte
}

// NewPingMessage creates a new PingMessage with the specified values.
func NewPingMessage(sequenceNumber uint32, utcTicks uint64, payload []byte) *PingMessage {
	return &PingMessage{
		SequenceNumber: sequenceNumber,
		UtcTicks:       utcTicks,
		Payload:        payload, // keep nil as nil
	}
}

// NewPingMessageNow creates a new PingMessage with the current UTC time.
func NewPingMessageNow(sequenceNumber uint32, payload []byte) *PingMessage {
	return &PingMessage{
		SequenceNumber: sequenceNumber,
		UtcTicks:       TimeToTicks(time.Now()),
		Payload:        payload,
	}
}

// String returns a human-readable string for logging.
func (m *PingMessage) String() string {
	return fmt.Sprintf("PingMessage[Seq=%d, Ticks=%d, PayloadSize=%d]", m.SequenceNumber, m.UtcTicks, len(m.Payload))
}

// TimeToTicks converts a time.Time to 100-nanosecond ticks (UTC).
func TimeToTicks(t time.Time) uint64 {
	return uint64(t.UTC().UnixNano() / 100)
}

// TicksToTime converts 100-nanosecond ticks to time.Time (UTC).
func TicksToTime(ticks uint64) time.Time {
	return time.Unix(0, int64(ticks)*100).UTC()
}
