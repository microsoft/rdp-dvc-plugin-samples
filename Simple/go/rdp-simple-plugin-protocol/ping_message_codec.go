// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

package protocol

import (
	"encoding/binary"
	"errors"
	"slices"
	"time"
)

const (
	// DefaultPayloadSize is the default payload size (5 KB) - large enough to exercise fragmentation.
	DefaultPayloadSize = 5 * 1024

	// MessageHeaderSize is the size of the message header: sequenceNumber(4) + utcTicks(8) + payloadLength(4) = 16 bytes.
	MessageHeaderSize = 16

	// FrameHeaderSize is the size of the frame header: frameLength(4) = 4 bytes.
	FrameHeaderSize = 4

	// MaxPayloadSize is the maximum payload size to prevent absurd allocations (16 MB).
	MaxPayloadSize = 16 * 1024 * 1024

	// MaxFrameSize is the maximum total frame size (header + max payload).
	MaxFrameSize = FrameHeaderSize + MessageHeaderSize + MaxPayloadSize
)

// Sentinel errors for frame parsing.
var (
	ErrNeedMoreData    = errors.New("need more data")
	ErrInvalidFrame    = errors.New("invalid frame")
	ErrBufferTooSmall  = errors.New("buffer too small")
	ErrNilMessage      = errors.New("message is nil")
	ErrPayloadTooLarge = errors.New("payload exceeds maximum size")
)

// CreateMessage creates a PingMessage with deterministic payload pattern (0..255 repeating).
func CreateMessage(sequenceNumber uint32, utcTicks uint64, payloadSize int) *PingMessage {
	if payloadSize <= 0 {
		return NewPingMessage(sequenceNumber, utcTicks, nil)
	}
	if payloadSize > MaxPayloadSize {
		payloadSize = MaxPayloadSize
	}

	// Deterministic pattern: 0..255 repeating
	payload := make([]byte, payloadSize)
	for i := range payload {
		payload[i] = byte(i) // wraps mod 256
	}

	return NewPingMessage(sequenceNumber, utcTicks, payload)
}

// CreateMessageAt creates a PingMessage with a specific time and deterministic payload.
func CreateMessageAt(sequenceNumber uint32, t time.Time, payloadSize int) *PingMessage {
	return CreateMessage(sequenceNumber, TimeToTicks(t), payloadSize)
}

// CreateMessageNow creates a PingMessage with the current UTC time.
func CreateMessageNow(sequenceNumber uint32, payloadSize int) *PingMessage {
	return CreateMessage(sequenceNumber, TimeToTicks(time.Now()), payloadSize)
}

// MarshalFramed serializes a PingMessage with length-prefix framing.
//
// Returns: [frameLen:u32][seq:u32][ticks:u64][payloadLen:u32][payload...]
func MarshalFramed(message *PingMessage) ([]byte, error) {
	return AppendFramed(nil, message)
}

// AppendFramed appends a framed PingMessage to dst and returns the extended buffer.
// This allows callers to reuse buffers and reduce allocations.
func AppendFramed(dst []byte, message *PingMessage) ([]byte, error) {
	if message == nil {
		return dst, ErrNilMessage
	}

	payloadSize := len(message.Payload)
	if payloadSize > MaxPayloadSize {
		return dst, ErrPayloadTooLarge
	}

	messageSize := MessageHeaderSize + payloadSize
	totalSize := FrameHeaderSize + messageSize

	// Grow dst by totalSize additional bytes (not final length)
	start := len(dst)
	dst = slices.Grow(dst, totalSize)
	dst = dst[:start+totalSize]
	buf := dst[start:]

	// Frame header: total message length (excluding frame header itself)
	binary.LittleEndian.PutUint32(buf[0:4], uint32(messageSize))

	// Message header
	binary.LittleEndian.PutUint32(buf[4:8], message.SequenceNumber)
	binary.LittleEndian.PutUint64(buf[8:16], message.UtcTicks)
	binary.LittleEndian.PutUint32(buf[16:20], uint32(payloadSize))

	// Payload
	if payloadSize > 0 {
		copy(buf[20:], message.Payload)
	}

	return dst, nil
}

// Marshal serializes a PingMessage without framing (just the message body).
//
// Returns: [seq:u32][ticks:u64][payloadLen:u32][payload...]
func Marshal(message *PingMessage) ([]byte, error) {
	if message == nil {
		return nil, ErrNilMessage
	}

	payloadSize := len(message.Payload)
	if payloadSize > MaxPayloadSize {
		return nil, ErrPayloadTooLarge
	}

	totalSize := MessageHeaderSize + payloadSize
	buf := make([]byte, totalSize)

	// Message header
	binary.LittleEndian.PutUint32(buf[0:4], message.SequenceNumber)
	binary.LittleEndian.PutUint64(buf[4:12], message.UtcTicks)
	binary.LittleEndian.PutUint32(buf[12:16], uint32(payloadSize))

	// Payload
	if payloadSize > 0 {
		copy(buf[16:], message.Payload)
	}

	return buf, nil
}

// ParseFramed parses a framed PingMessage from a buffer.
// Returns the parsed message and bytes consumed.
//
// Errors:
//   - ErrNeedMoreData: buffer doesn't contain a complete frame yet
//   - ErrInvalidFrame: frame is malformed
func ParseFramed(buffer []byte) (*PingMessage, int, error) {
	msg, consumed, err := ParseFramedView(buffer)
	if err != nil {
		return nil, consumed, err
	}
	clonePayload(msg)
	return msg, consumed, nil
}

// clonePayload deep-copies the payload, preserving nil for empty payloads.
func clonePayload(m *PingMessage) {
	if len(m.Payload) == 0 {
		m.Payload = nil
		return
	}
	p := make([]byte, len(m.Payload))
	copy(p, m.Payload)
	m.Payload = p
}

// ParseFramedView parses a framed PingMessage from a buffer without copying payload.
// The returned message's Payload slice references the input buffer directly.
// Caller must not modify the buffer while using the message.
//
// Errors:
//   - ErrNeedMoreData: buffer doesn't contain a complete frame yet
//   - ErrInvalidFrame: frame is malformed
func ParseFramedView(buffer []byte) (*PingMessage, int, error) {
	bufferLen := len(buffer)

	// Need at least frame header
	if bufferLen < FrameHeaderSize {
		return nil, 0, ErrNeedMoreData
	}

	// Read frame length
	frameLen := binary.LittleEndian.Uint32(buffer[0:4])

	// Validate frame length
	if frameLen < MessageHeaderSize {
		return nil, 0, ErrInvalidFrame
	}
	if FrameHeaderSize+int(frameLen) > MaxFrameSize {
		return nil, 0, ErrInvalidFrame
	}

	// Check if we have the complete frame
	totalNeeded := FrameHeaderSize + int(frameLen)
	if bufferLen < totalNeeded {
		return nil, 0, ErrNeedMoreData
	}

	// Parse message body
	offset := FrameHeaderSize

	sequenceNumber := binary.LittleEndian.Uint32(buffer[offset : offset+4])
	offset += 4

	utcTicks := binary.LittleEndian.Uint64(buffer[offset : offset+8])
	offset += 8

	payloadLen := binary.LittleEndian.Uint32(buffer[offset : offset+4])
	offset += 4

	// Validate payload length matches frame
	expectedPayloadLen := frameLen - MessageHeaderSize
	if payloadLen != expectedPayloadLen {
		return nil, 0, ErrInvalidFrame
	}

	// Extract payload as view (zero-copy)
	var payload []byte
	if payloadLen > 0 {
		payload = buffer[offset : offset+int(payloadLen)]
	}

	message := &PingMessage{
		SequenceNumber: sequenceNumber,
		UtcTicks:       utcTicks,
		Payload:        payload,
	}

	return message, totalNeeded, nil
}

// Parse parses a PingMessage from a buffer (no framing).
// Assumes the buffer contains exactly one message.
func Parse(buffer []byte) (*PingMessage, error) {
	msg, err := ParseView(buffer)
	if err != nil {
		return nil, err
	}
	clonePayload(msg)
	return msg, nil
}

// ParseView parses a PingMessage from a buffer (no framing) without copying payload.
// The returned message's Payload slice references the input buffer directly.
func ParseView(buffer []byte) (*PingMessage, error) {
	bufferLen := len(buffer)

	// Need at least message header
	if bufferLen < MessageHeaderSize {
		return nil, ErrBufferTooSmall
	}

	sequenceNumber := binary.LittleEndian.Uint32(buffer[0:4])
	utcTicks := binary.LittleEndian.Uint64(buffer[4:12])
	payloadLen := binary.LittleEndian.Uint32(buffer[12:16])

	// Validate payload length
	if payloadLen > MaxPayloadSize {
		return nil, ErrInvalidFrame
	}
	if bufferLen < MessageHeaderSize+int(payloadLen) {
		return nil, ErrBufferTooSmall
	}

	// Extract payload as view (zero-copy)
	var payload []byte
	if payloadLen > 0 {
		payload = buffer[16 : 16+int(payloadLen)]
	}

	return &PingMessage{
		SequenceNumber: sequenceNumber,
		UtcTicks:       utcTicks,
		Payload:        payload,
	}, nil
}

// Legacy aliases for backward compatibility.

// Deprecated: use MarshalFramed instead.
func SerializeWithFraming(message *PingMessage) ([]byte, error) {
	return MarshalFramed(message)
}

// Deprecated: use Marshal instead.
func Serialize(message *PingMessage) ([]byte, error) {
	return Marshal(message)
}

// Deprecated: use ParseFramed instead.
func TryParseFramed(buffer []byte) (*PingMessage, int, error) {
	return ParseFramed(buffer)
}
