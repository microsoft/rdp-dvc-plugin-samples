// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! RDP Dynamic Virtual Channel Plugin Implementation
//!
//! Implements IWTSPlugin, IWTSListenerCallback, and per-channel callbacks.

use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Mutex;
use windows::core::*;
use windows::Win32::Foundation::*;
use windows::Win32::System::RemoteDesktop::*;

use rdp_simple_plugin_protocol::{try_parse_framed, FrameParseStatus};

/// Channel name for DVC - must match server
const CHANNEL_NAME: &[u8] = b"dvc::sample::simpleplugin\0";

/// Global counter for unique channel IDs
static NEXT_CHANNEL_ID: AtomicUsize = AtomicUsize::new(1);

/// Log function type
type LogFn = fn(&str);

/// Default log function
fn default_log(msg: &str) {
    println!("{}", msg);
}

// -------------------------------------------------------------------------------------------------
// RdpPlugin - Main plugin implementing IWTSPlugin and IWTSListenerCallback
// -------------------------------------------------------------------------------------------------

#[implement(IWTSPlugin, IWTSListenerCallback)]
pub struct RdpPlugin {
    listener: Mutex<Option<IWTSListener>>,
    channel_manager: Mutex<Option<IWTSVirtualChannelManager>>,
    log: LogFn,
    log_prefix: &'static str,
}

impl RdpPlugin {
    pub fn new() -> Self {
        Self::with_log(default_log, "[RdpPlugin] ")
    }

    pub fn with_log(log: LogFn, log_prefix: &'static str) -> Self {
        log(&format!("{}Constructor called", log_prefix));
        Self {
            listener: Mutex::new(None),
            channel_manager: Mutex::new(None),
            log,
            log_prefix,
        }
    }

    fn log(&self, msg: &str) {
        (self.log)(&format!("{}{}", self.log_prefix, msg));
    }
}

impl Default for RdpPlugin {
    fn default() -> Self {
        Self::new()
    }
}

// IWTSPlugin implementation
impl IWTSPlugin_Impl for RdpPlugin_Impl {
    fn Initialize(&self, channel_manager: Option<&IWTSVirtualChannelManager>) -> Result<()> {
        self.log("Initialize called");

        let manager = channel_manager.ok_or_else(|| Error::new(E_POINTER, "Channel manager is null"))?;

        // Store the channel manager
        *self.channel_manager.lock().unwrap() = Some(manager.clone());
        self.log("Stored channel manager");

        // Create listener for our channel
        let channel_name = PCSTR(CHANNEL_NAME.as_ptr());
        self.log(&format!("Creating listener for channel: {}", 
            std::str::from_utf8(&CHANNEL_NAME[..CHANNEL_NAME.len()-1]).unwrap_or("?")));

        unsafe {
            let callback: IWTSListenerCallback = self.cast()?;
            let listener = manager.CreateListener(channel_name, 0, &callback)?;
            *self.listener.lock().unwrap() = Some(listener);
        }

        self.log("CreateListener succeeded");
        Ok(())
    }

    fn Connected(&self) -> Result<()> {
        self.log("Connected called");
        Ok(())
    }

    fn Disconnected(&self, disconnect_code: u32) -> Result<()> {
        self.log(&format!("Disconnected called with code: 0x{:08X}", disconnect_code));
        Ok(())
    }

    fn Terminated(&self) -> Result<()> {
        self.log("Terminated called");
        *self.listener.lock().unwrap() = None;
        *self.channel_manager.lock().unwrap() = None;
        Ok(())
    }
}

// IWTSListenerCallback implementation
impl IWTSListenerCallback_Impl for RdpPlugin_Impl {
    fn OnNewChannelConnection(
        &self,
        channel: Option<&IWTSVirtualChannel>,
        data: &BSTR,
        accept: *mut BOOL,
        callback: *mut Option<IWTSVirtualChannelCallback>,
    ) -> Result<()> {
        let channel_id = NEXT_CHANNEL_ID.fetch_add(1, Ordering::Relaxed);

        self.log(&format!("OnNewChannelConnection[Ch{}] (channel={:?})",
            channel_id,
            channel.map(|c| c as *const _ as usize)));

        if !data.is_empty() {
            self.log(&format!("OnNewChannelConnection[Ch{}] data parameter is not null", channel_id));
        }

        let channel = channel.ok_or_else(|| Error::new(E_POINTER, "Channel is null"))?;

        // Create per-channel callback
        let channel_callback: IWTSVirtualChannelCallback = 
            RdpChannelCallback::new(channel_id, channel.clone(), self.log, self.log_prefix).into();

        // Accept the connection
        if !accept.is_null() {
            unsafe { *accept = TRUE; }
        }

        // Return the per-channel callback
        if !callback.is_null() {
            unsafe { *callback = Some(channel_callback); }
        }

        self.log(&format!("OnNewChannelConnection[Ch{}] Accepted, per-channel callback created", channel_id));
        Ok(())
    }
}

// -------------------------------------------------------------------------------------------------
// RdpChannelCallback - Per-channel callback implementing IWTSVirtualChannelCallback
// -------------------------------------------------------------------------------------------------

/// Maximum buffer size for defensive handling
const MAX_BUFFER_SIZE: u32 = 64 * 1024 * 1024; // 64 MB

#[implement(IWTSVirtualChannelCallback)]
pub struct RdpChannelCallback {
    #[allow(dead_code)]
    channel_id: usize,
    channel: Mutex<Option<IWTSVirtualChannel>>,
    log: LogFn,
    log_prefix: String,
}

impl RdpChannelCallback {
    pub fn new(channel_id: usize, channel: IWTSVirtualChannel, log: LogFn, plugin_prefix: &str) -> Self {
        let log_prefix = format!("{}[Ch{}] ", plugin_prefix, channel_id);
        log(&format!("{}RdpChannelCallback created", log_prefix));
        Self {
            channel_id,
            channel: Mutex::new(Some(channel)),
            log,
            log_prefix,
        }
    }

    fn log(&self, msg: &str) {
        (self.log)(&format!("{}{}", self.log_prefix, msg));
    }
}

impl IWTSVirtualChannelCallback_Impl for RdpChannelCallback_Impl {
    fn OnDataReceived(&self, cb_size: u32, p_buffer: *const u8) -> Result<()> {
        // Defensive buffer handling
        // - Check for zero size
        // - Check for null pointer
        // - Check for excessive size (> MaxBufferSize)
        if p_buffer.is_null() || cb_size == 0 {
            self.log(&format!("OnDataReceived: {}, ignoring",
                if cb_size == 0 { "cbSize=0" } else { "pBuffer=nullptr" }));
            return Ok(());
        }

        if cb_size > MAX_BUFFER_SIZE {
            self.log(&format!("WARNING: cbSize={} exceeds MaxBufferSize={}, ignoring",
                cb_size, MAX_BUFFER_SIZE));
            return Ok(());
        }

        self.log(&format!("OnDataReceived: {} bytes", cb_size));

        // Read the received data
        let received_data = unsafe {
            std::slice::from_raw_parts(p_buffer, cb_size as usize)
        };

        // Try to parse as PingMessage
        let (status, message, bytes_consumed) = try_parse_framed(received_data);

        match status {
            FrameParseStatus::Ok => {
                if let Some(msg) = message {
                    self.log(&format!("Parsed PingMessage (bytesConsumed={})", bytes_consumed));
                    self.log(&format!("  SequenceNumber: {}", msg.sequence_number));

                    if bytes_consumed != cb_size as usize {
                        self.log(&format!("WARNING: {} bytes received but only {} consumed by one frame",
                            cb_size, bytes_consumed));
                    }
                }
            }
            FrameParseStatus::InvalidFrame => {
                self.log("Invalid frame detected");
            }
            FrameParseStatus::NeedMoreData => {
                self.log("Need more data (partial frame)");
            }
        }

        // Echo all received bytes back (simple ping protocol)
        let channel_guard = self.channel.lock().unwrap();
        if let Some(channel) = channel_guard.as_ref() {
            unsafe {
                channel.Write(received_data, None::<&IUnknown>)?;
            }
            self.log(&format!("Echoed {} bytes back", cb_size));
        }

        Ok(())
    }

    fn OnClose(&self) -> Result<()> {
        self.log("OnClose");
        *self.channel.lock().unwrap() = None;
        Ok(())
    }
}
