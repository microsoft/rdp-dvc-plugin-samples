// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! Simple ping message structure.
//!
//! Wire format (little-endian):
//! - sequence_number: u32 (4 bytes)
//! - utc_ticks: i64 (8 bytes)
//! - payload: variable length byte array

/// Simple ping message for DVC communication.
#[derive(Debug, Clone)]
pub struct PingMessage {
    /// Sequence number for tracking ping/pong pairs.
    pub sequence_number: u32,
    /// UTC timestamp in 100-nanosecond ticks (matches .NET DateTime.UtcNow.Ticks).
    pub utc_ticks: i64,
    /// Payload data (deterministic pattern for testing).
    pub payload: Vec<u8>,
}

impl PingMessage {
    /// Creates a new PingMessage with the specified values.
    pub fn new(sequence_number: u32, utc_ticks: i64, payload: Vec<u8>) -> Self {
        Self {
            sequence_number,
            utc_ticks,
            payload,
        }
    }

    /// Creates a new PingMessage with default empty payload.
    pub fn default_new() -> Self {
        Self {
            sequence_number: 0,
            utc_ticks: 0,
            payload: Vec::new(),
        }
    }
}

impl std::fmt::Display for PingMessage {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            f,
            "PingMessage[Seq={}, Ticks={}, PayloadSize={}]",
            self.sequence_number,
            self.utc_ticks,
            self.payload.len()
        )
    }
}
