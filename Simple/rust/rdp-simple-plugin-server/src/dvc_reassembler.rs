// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! DVC Reassembler for handling fragmented channel reads.
//!
//! When using file handle mode, reads return raw PDU data with CHANNEL_PDU_HEADER.
//! This module reassembles fragments using CHANNEL_FLAG_FIRST and CHANNEL_FLAG_LAST.

/// CHANNEL_PDU_HEADER size: length(4) + flags(4) = 8 bytes
const CHANNEL_PDU_HEADER_SIZE: usize = 8;

/// Indicates this is the first fragment of a message
const CHANNEL_FLAG_FIRST: u32 = 0x01;

/// Indicates this is the last fragment of a message
const CHANNEL_FLAG_LAST: u32 = 0x02;

/// Reassembles DVC message fragments.
pub struct DvcReassembler {
    buffer: Vec<u8>,
    has_started: bool,
}

impl DvcReassembler {
    pub fn new() -> Self {
        DvcReassembler {
            buffer: Vec::new(),
            has_started: false,
        }
    }

    /// Parse PDU header and push fragment, return complete message if ready.
    ///
    /// The buffer format is: [length:u32][flags:u32][payload...]
    pub fn push_read(&mut self, buf: &[u8]) -> Option<Vec<u8>> {
        if buf.len() < CHANNEL_PDU_HEADER_SIZE {
            eprintln!("[DvcReassembler] Buffer too small for PDU header");
            return None;
        }

        // Extract flags from bytes 4-7 (little-endian)
        let flags = u32::from_le_bytes([buf[4], buf[5], buf[6], buf[7]]);

        // Payload starts after the header
        let payload = &buf[CHANNEL_PDU_HEADER_SIZE..];

        if flags & CHANNEL_FLAG_FIRST != 0 {
            if !self.buffer.is_empty() {
                eprintln!(
                    "[DvcReassembler] CHANNEL_FLAG_FIRST with in-progress buffer, discarding {} bytes",
                    self.buffer.len()
                );
            }
            self.buffer.clear();
            self.has_started = true;
        } else if !self.has_started {
            eprintln!("[DvcReassembler] Fragment received without CHANNEL_FLAG_FIRST, discarding");
            return None;
        }

        // Append payload
        if !payload.is_empty() {
            self.buffer.extend_from_slice(payload);
        }

        if flags & CHANNEL_FLAG_LAST != 0 {
            if !self.has_started {
                eprintln!("[DvcReassembler] CHANNEL_FLAG_LAST without active buffer, discarding");
                self.reset();
                return None;
            }

            let result = std::mem::take(&mut self.buffer);
            self.has_started = false;
            return Some(result);
        }

        None
    }

    pub fn reset(&mut self) {
        self.buffer.clear();
        self.has_started = false;
    }
}

impl Default for DvcReassembler {
    fn default() -> Self {
        Self::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_single_fragment() {
        let mut reassembler = DvcReassembler::new();

        // Single fragment with FIRST | LAST flags
        let flags = CHANNEL_FLAG_FIRST | CHANNEL_FLAG_LAST;
        let mut buf = vec![0u8; CHANNEL_PDU_HEADER_SIZE + 4];
        buf[4..8].copy_from_slice(&flags.to_le_bytes());
        buf[8..12].copy_from_slice(&[1, 2, 3, 4]);

        let result = reassembler.push_read(&buf);
        assert!(result.is_some());
        assert_eq!(result.unwrap(), vec![1, 2, 3, 4]);
    }

    #[test]
    fn test_multiple_fragments() {
        let mut reassembler = DvcReassembler::new();

        // First fragment
        let mut buf1 = vec![0u8; CHANNEL_PDU_HEADER_SIZE + 2];
        buf1[4..8].copy_from_slice(&CHANNEL_FLAG_FIRST.to_le_bytes());
        buf1[8..10].copy_from_slice(&[1, 2]);
        assert!(reassembler.push_read(&buf1).is_none());

        // Middle fragment (no flags)
        let mut buf2 = vec![0u8; CHANNEL_PDU_HEADER_SIZE + 2];
        buf2[8..10].copy_from_slice(&[3, 4]);
        assert!(reassembler.push_read(&buf2).is_none());

        // Last fragment
        let mut buf3 = vec![0u8; CHANNEL_PDU_HEADER_SIZE + 2];
        buf3[4..8].copy_from_slice(&CHANNEL_FLAG_LAST.to_le_bytes());
        buf3[8..10].copy_from_slice(&[5, 6]);

        let result = reassembler.push_read(&buf3);
        assert!(result.is_some());
        assert_eq!(result.unwrap(), vec![1, 2, 3, 4, 5, 6]);
    }
}
