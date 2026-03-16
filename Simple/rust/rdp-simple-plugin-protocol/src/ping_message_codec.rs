// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! Codec for serializing and parsing PingMessage with framing.
//!
//! Wire format (little-endian):
//! Frame: [frame_len:u32][sequence_number:u32][utc_ticks:i64][payload_len:u32][payload...]
//!
//! Where:
//! - frame_len = 4 + 8 + 4 + payload_len = MESSAGE_HEADER_SIZE + payload_len
//! - MESSAGE_HEADER_SIZE = 16 bytes (seq:4 + ticks:8 + payload_len:4)
//! - FRAME_HEADER_SIZE = 4 bytes (frame_len)

use byteorder::{LittleEndian, ReadBytesExt, WriteBytesExt};
use std::io::{Cursor, Read, Write};

use crate::ping_message::PingMessage;

/// Default payload size (5 KB) - large enough to exercise fragmentation.
pub const DEFAULT_PAYLOAD_SIZE: usize = 5 * 1024;

/// Message header size: sequence_number(4) + utc_ticks(8) + payload_length(4) = 16 bytes.
pub const MESSAGE_HEADER_SIZE: usize = 16;

/// Frame header size: frame_length(4) = 4 bytes.
pub const FRAME_HEADER_SIZE: usize = 4;

/// Maximum payload size to prevent absurd allocations (16 MB).
pub const MAX_PAYLOAD_SIZE: usize = 16 * 1024 * 1024;

/// Frame parse result.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FrameParseStatus {
    /// Parsed successfully.
    Ok,
    /// Incomplete frame, need more bytes.
    NeedMoreData,
    /// Absurd length or corrupt data.
    InvalidFrame,
}

/// Creates a PingMessage with deterministic payload pattern (0..255 repeating).
pub fn create_message(sequence_number: u32, utc_ticks: i64, payload_size: usize) -> PingMessage {
    let size = payload_size.min(MAX_PAYLOAD_SIZE);
    
    // Deterministic pattern: 0..255 repeating
    let payload: Vec<u8> = (0..size).map(|i| (i % 256) as u8).collect();
    
    PingMessage::new(sequence_number, utc_ticks, payload)
}

/// Creates a PingMessage with default payload size.
pub fn create_message_default(sequence_number: u32, utc_ticks: i64) -> PingMessage {
    create_message(sequence_number, utc_ticks, DEFAULT_PAYLOAD_SIZE)
}

/// Serializes a PingMessage with length-prefix framing.
///
/// Returns: [frame_len:u32][seq:u32][ticks:i64][payload_len:u32][payload...]
pub fn serialize_with_framing(message: &PingMessage) -> Vec<u8> {
    let payload_size = message.payload.len();
    let message_size = MESSAGE_HEADER_SIZE + payload_size;
    let total_size = FRAME_HEADER_SIZE + message_size;

    let mut buffer = Vec::with_capacity(total_size);

    // Frame header: total message length (excluding frame header itself)
    buffer.write_u32::<LittleEndian>(message_size as u32).unwrap();

    // Message header
    buffer.write_u32::<LittleEndian>(message.sequence_number).unwrap();
    buffer.write_i64::<LittleEndian>(message.utc_ticks).unwrap();
    buffer.write_u32::<LittleEndian>(payload_size as u32).unwrap();

    // Payload
    buffer.write_all(&message.payload).unwrap();

    buffer
}

/// Serialize to raw bytes (no frame header).
///
/// Returns: [seq:u32][ticks:i64][payload_len:u32][payload...]
pub fn serialize(message: &PingMessage) -> Vec<u8> {
    let payload_size = message.payload.len();
    let mut buffer = Vec::with_capacity(MESSAGE_HEADER_SIZE + payload_size);

    buffer.write_u32::<LittleEndian>(message.sequence_number).unwrap();
    buffer.write_i64::<LittleEndian>(message.utc_ticks).unwrap();
    buffer.write_u32::<LittleEndian>(payload_size as u32).unwrap();
    buffer.write_all(&message.payload).unwrap();

    buffer
}

/// TryParse a length-prefixed frame: [len][raw_message].
/// Returns (status, Option<message>, bytes_consumed).
pub fn try_parse_framed(buffer: &[u8]) -> (FrameParseStatus, Option<PingMessage>, usize) {
    if buffer.len() < FRAME_HEADER_SIZE {
        return (FrameParseStatus::NeedMoreData, None, 0);
    }

    let mut cursor = Cursor::new(buffer);

    // Read the length prefix
    let data_length = match cursor.read_u32::<LittleEndian>() {
        Ok(len) => len as usize,
        Err(_) => return (FrameParseStatus::InvalidFrame, None, 0),
    };

    // Validate length
    if data_length > MAX_PAYLOAD_SIZE + MESSAGE_HEADER_SIZE {
        return (FrameParseStatus::InvalidFrame, None, 0);
    }

    // Check if we have enough data
    if buffer.len() < FRAME_HEADER_SIZE + data_length {
        return (FrameParseStatus::NeedMoreData, None, 0);
    }

    // Parse the message data
    let message_data = &buffer[FRAME_HEADER_SIZE..FRAME_HEADER_SIZE + data_length];
    match try_parse(message_data) {
        Some(msg) => (FrameParseStatus::Ok, Some(msg), FRAME_HEADER_SIZE + data_length),
        None => (FrameParseStatus::InvalidFrame, None, 0),
    }
}

/// TryParse raw message bytes (no frame header).
pub fn try_parse(buffer: &[u8]) -> Option<PingMessage> {
    if buffer.len() < MESSAGE_HEADER_SIZE {
        return None;
    }

    let mut cursor = Cursor::new(buffer);

    let sequence_number = cursor.read_u32::<LittleEndian>().ok()?;
    let utc_ticks = cursor.read_i64::<LittleEndian>().ok()?;
    let payload_size = cursor.read_u32::<LittleEndian>().ok()? as usize;

    // Validate payload size
    if payload_size > MAX_PAYLOAD_SIZE {
        return None;
    }

    // Check remaining data
    let position = cursor.position() as usize;
    if buffer.len() - position < payload_size {
        return None;
    }

    let mut payload = vec![0u8; payload_size];
    cursor.read_exact(&mut payload).ok()?;

    Some(PingMessage::new(sequence_number, utc_ticks, payload))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_roundtrip() {
        let msg = create_message(42, 123456789, 100);
        let serialized = serialize_with_framing(&msg);
        let (status, parsed, consumed) = try_parse_framed(&serialized);

        assert_eq!(status, FrameParseStatus::Ok);
        assert!(parsed.is_some());
        assert_eq!(consumed, serialized.len());

        let parsed = parsed.unwrap();
        assert_eq!(parsed.sequence_number, 42);
        assert_eq!(parsed.utc_ticks, 123456789);
        assert_eq!(parsed.payload.len(), 100);
    }

    #[test]
    fn test_incomplete_frame() {
        let msg = create_message(1, 2, 100);
        let serialized = serialize_with_framing(&msg);
        
        // Only pass part of the frame
        let (status, _, _) = try_parse_framed(&serialized[..10]);
        assert_eq!(status, FrameParseStatus::NeedMoreData);
    }
}
