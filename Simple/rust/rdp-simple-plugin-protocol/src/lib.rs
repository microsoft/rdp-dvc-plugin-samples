// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! RDP Simple Plugin Protocol Library
//!
//! This crate provides the wire protocol implementation for the Simple RDP DVC plugin.
//! It defines the PingMessage structure and codec for serialization/deserialization.

pub mod ping_message;
pub mod ping_message_codec;

pub use ping_message::PingMessage;
pub use ping_message_codec::{
    create_message,
    create_message_default,
    serialize,
    serialize_with_framing,
    try_parse,
    try_parse_framed,
    FrameParseStatus,
    DEFAULT_PAYLOAD_SIZE,
    FRAME_HEADER_SIZE,
    MAX_PAYLOAD_SIZE,
    MESSAGE_HEADER_SIZE,
};
