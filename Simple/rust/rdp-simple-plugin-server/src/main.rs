// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! RDP Simple Plugin Server
//!
//! A server-side application that runs inside an RDP session and communicates
//! with a Dynamic Virtual Channel (DVC) plugin. Supports both WTS API mode
//! and file handle mode for overlapped I/O.

mod dvc_reassembler;

use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use rdp_simple_plugin_protocol::{
    create_message, serialize_with_framing, try_parse_framed, FrameParseStatus,
    DEFAULT_PAYLOAD_SIZE,
};

use windows::core::PCSTR;
use windows::Win32::Foundation::{
    CloseHandle, GetLastError, ERROR_BROKEN_PIPE, ERROR_IO_PENDING,
    ERROR_OPERATION_ABORTED, ERROR_PIPE_NOT_CONNECTED, HANDLE,
};
use windows::Win32::Storage::FileSystem::{ReadFile, WriteFile};
use windows::Win32::System::Console::{
    AllocConsole, AttachConsole, GetConsoleMode, GetStdHandle,
    ATTACH_PARENT_PROCESS, CONSOLE_MODE, STD_OUTPUT_HANDLE,
};
use windows::Win32::System::IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED};
use windows::Win32::System::RemoteDesktop::{
    WTSFreeMemory, WTSVirtualChannelClose, WTSVirtualChannelOpenEx, WTSVirtualChannelQuery,
    WTSVirtualChannelRead, WTSVirtualChannelWrite, WTSVirtualFileHandle,
    WTS_CHANNEL_OPTION_DYNAMIC, WTS_CURRENT_SESSION,
};
use windows::Win32::System::Threading::{CreateEventW, ResetEvent, WaitForSingleObject, INFINITE};

use dvc_reassembler::DvcReassembler;

// -------------------------------------------------------------------------------------------------
// Constants
// -------------------------------------------------------------------------------------------------

const CHANNEL_NAME: &str = "dvc::sample::simpleplugin";
const WTS_READ_TIMEOUT_MS: u32 = 10_000;
const PING_INTERVAL_MS: u64 = 1_000;
const PING_PAYLOAD_SIZE: usize = DEFAULT_PAYLOAD_SIZE;
const READ_BUFFER_SIZE: usize = 4096;

// -------------------------------------------------------------------------------------------------
// Helpers
// -------------------------------------------------------------------------------------------------

fn log(msg: &str) {
    println!("[SimpleServer] {}", msg);
}

/// Returns UTC ticks in 100-nanosecond intervals (Windows FILETIME epoch).
fn utc_ticks_100ns() -> i64 {
    // Windows FILETIME epoch is 1601-01-01. We approximate using Unix epoch + offset.
    const TICKS_PER_SECOND: i64 = 10_000_000;
    const UNIX_TO_FILETIME_OFFSET: i64 = 116444736000000000;

    let duration = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or(Duration::ZERO);

    let unix_ticks = (duration.as_secs() as i64) * TICKS_PER_SECOND
        + (duration.subsec_nanos() as i64) / 100;

    unix_ticks + UNIX_TO_FILETIME_OFFSET
}

fn is_channel_closed_error(e: u32) -> bool {
    e == ERROR_BROKEN_PIPE.0 || e == ERROR_PIPE_NOT_CONNECTED.0
}

// -------------------------------------------------------------------------------------------------
// SafeHandle wrapper
// -------------------------------------------------------------------------------------------------

struct SafeHandle(HANDLE);

impl SafeHandle {
    fn new(h: HANDLE) -> Option<Self> {
        if h.is_invalid() || h.0.is_null() {
            None
        } else {
            Some(SafeHandle(h))
        }
    }

    fn get(&self) -> HANDLE {
        self.0
    }
}

impl Drop for SafeHandle {
    fn drop(&mut self) {
        if !self.0.is_invalid() && !self.0.0.is_null() {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }
}

// Make SafeHandle Send + Sync by wrapping the raw pointer
unsafe impl Send for SafeHandle {}
unsafe impl Sync for SafeHandle {}

// -------------------------------------------------------------------------------------------------
// SendHandle wrapper for thread-safe HANDLE
// -------------------------------------------------------------------------------------------------

#[derive(Clone, Copy)]
struct SendHandle(HANDLE);

unsafe impl Send for SendHandle {}
unsafe impl Sync for SendHandle {}

impl SendHandle {
    fn new(h: HANDLE) -> Self {
        SendHandle(h)
    }

    fn get(&self) -> HANDLE {
        self.0
    }
}

// -------------------------------------------------------------------------------------------------
// WriteQueue
// -------------------------------------------------------------------------------------------------

struct WriteQueue {
    queue: Mutex<Vec<Vec<u8>>>,
    condvar: Condvar,
    max_size: usize,
}

impl WriteQueue {
    fn new(max_size: usize) -> Self {
        WriteQueue {
            queue: Mutex::new(Vec::new()),
            condvar: Condvar::new(),
            max_size,
        }
    }

    fn enqueue(&self, data: Vec<u8>) -> bool {
        let mut queue = self.queue.lock().unwrap();
        if queue.len() >= self.max_size {
            log("Write queue full, dropping message");
            return false;
        }
        queue.push(data);
        self.condvar.notify_one();
        true
    }

    fn dequeue(&self, stop: &AtomicBool) -> Option<Vec<u8>> {
        let mut queue = self.queue.lock().unwrap();
        loop {
            if stop.load(Ordering::Relaxed) {
                return None;
            }
            if let Some(data) = queue.pop() {
                return Some(data);
            }
            queue = self.condvar.wait(queue).unwrap();
        }
    }

    fn notify_all(&self) {
        self.condvar.notify_all();
    }
}

// -------------------------------------------------------------------------------------------------
// SimpleServer
// -------------------------------------------------------------------------------------------------

struct SimpleServer {
    use_file_handle: bool,
    channel: Option<HANDLE>,
    file: Option<HANDLE>,
    read_event: Option<SafeHandle>,
    write_event: Option<SafeHandle>,
    stop: Arc<AtomicBool>,
    sequence: AtomicU32,
    reassembler: Mutex<DvcReassembler>,
    write_queue: Arc<WriteQueue>,
}

impl SimpleServer {
    fn new(use_file_handle: bool) -> Self {
        SimpleServer {
            use_file_handle,
            channel: None,
            file: None,
            read_event: None,
            write_event: None,
            stop: Arc::new(AtomicBool::new(false)),
            sequence: AtomicU32::new(1),
            reassembler: Mutex::new(DvcReassembler::new()),
            write_queue: Arc::new(WriteQueue::new(100)),
        }
    }

    fn get_stop(&self) -> Arc<AtomicBool> {
        self.stop.clone()
    }

    fn request_stop(&self) {
        self.stop.store(true, Ordering::Relaxed);
        self.write_queue.notify_all();

        if let Some(file) = self.file {
            unsafe {
                let _ = CancelIoEx(file, None);
            }
        }
    }

    fn run(&mut self) -> i32 {
        log(&format!("Starting. PID={}", std::process::id()));

        if !self.open_channel() {
            log("Failed to open channel. Exiting.");
            return 1;
        }

        log("Channel opened successfully. Starting communication...");

        if self.use_file_handle {
            self.run_file_handle_mode();
        } else {
            self.run_wts_mode();
        }

        self.close_channel();
        log("Exit.");
        0
    }

    fn open_channel(&mut self) -> bool {
        let mode_str = if self.use_file_handle {
            "filehandle"
        } else {
            "wts"
        };
        log(&format!("Opening DVC '{}' mode={}", CHANNEL_NAME, mode_str));

        // Open the DVC channel
        let channel_name = format!("{}\0", CHANNEL_NAME);
        let h = unsafe {
            WTSVirtualChannelOpenEx(
                WTS_CURRENT_SESSION,
                PCSTR::from_raw(channel_name.as_ptr()),
                WTS_CHANNEL_OPTION_DYNAMIC,
            )
        };

        let h = match h {
            Ok(handle) if !handle.is_invalid() && !handle.0.is_null() => handle,
            Ok(_) => {
                log("WTSVirtualChannelOpenEx returned invalid handle");
                return false;
            }
            Err(e) => {
                log(&format!("WTSVirtualChannelOpenEx failed: {:?}", e));
                return false;
            }
        };

        self.channel = Some(h);

        if self.use_file_handle {
            let mut buf: *mut std::ffi::c_void = std::ptr::null_mut();
            let mut cb: u32 = 0;

            // Query the file handle
            let ok = unsafe { WTSVirtualChannelQuery(h, WTSVirtualFileHandle, &mut buf, &mut cb) };

            if ok.is_err() {
                let e = unsafe { GetLastError() };
                log(&format!(
                    "WTSVirtualChannelQuery(WTSVirtualFileHandle) failed: {:?}",
                    e
                ));
                unsafe {
                    let _ = WTSVirtualChannelClose(h);
                }
                self.channel = None;
                return false;
            }

            if cb as usize != std::mem::size_of::<HANDLE>() {
                log(&format!("WTSVirtualChannelQuery unexpected size: {}", cb));
                unsafe {
                    WTSFreeMemory(buf);
                    let _ = WTSVirtualChannelClose(h);
                }
                self.channel = None;
                return false;
            }

            let file_handle = unsafe { *(buf as *const HANDLE) };
            unsafe { WTSFreeMemory(buf) };

            self.file = Some(file_handle);

            // Create events for overlapped I/O
            let read_event = unsafe { CreateEventW(None, true, false, None) };
            let write_event = unsafe { CreateEventW(None, true, false, None) };

            match (read_event, write_event) {
                (Ok(re), Ok(we)) => {
                    self.read_event = SafeHandle::new(re);
                    self.write_event = SafeHandle::new(we);
                }
                _ => {
                    log("CreateEventW failed");
                    unsafe {
                        let _ = WTSVirtualChannelClose(h);
                    }
                    self.channel = None;
                    return false;
                }
            }

            log("File-handle mode activated");
        } else {
            log("WTS API mode activated");
        }

        true
    }

    fn close_channel(&mut self) {
        self.read_event = None;
        self.write_event = None;

        if let Some(ch) = self.channel.take() {
            unsafe {
                let _ = WTSVirtualChannelClose(ch);
            }
            log("Channel closed");
        }

        self.file = None;
    }

    fn build_ping_frame(&self) -> (Vec<u8>, u32) {
        let seq = self.sequence.fetch_add(1, Ordering::Relaxed);
        let ticks = utc_ticks_100ns();
        let msg = create_message(seq, ticks, PING_PAYLOAD_SIZE);
        (serialize_with_framing(&msg), seq)
    }

    fn run_wts_mode(&mut self) {
        log("Entering WTS ping/echo loop (Ctrl+C to exit)...");

        while !self.stop.load(Ordering::Relaxed) {
            let Some(channel) = self.channel else {
                log("Channel closed, exiting.");
                break;
            };

            // Send ping
            let (framed, seq) = self.build_ping_frame();
            if framed.is_empty() {
                log("Failed to build ping frame");
                break;
            }

            let mut written: u32 = 0;
            let ok = unsafe { WTSVirtualChannelWrite(channel, &framed, &mut written) };

            if ok.is_err() {
                let e = unsafe { GetLastError() };
                log(&format!("WTSVirtualChannelWrite failed: {:?}", e));
                break;
            }

            log(&format!("Sent ping seq={}, size={}", seq, framed.len()));

            // Read response
            {
                let mut reassembler = self.reassembler.lock().unwrap();
                reassembler.reset();
            }

            'read_loop: loop {
                let mut buf = vec![0u8; READ_BUFFER_SIZE];
                let mut cb: u32 = 0;

                let ok =
                    unsafe { WTSVirtualChannelRead(channel, WTS_READ_TIMEOUT_MS, &mut buf, &mut cb) };

                if ok.is_err() {
                    let e = unsafe { GetLastError() };
                    log(&format!("WTSVirtualChannelRead failed: {:?}", e));
                    return;
                }

                if cb == 0 {
                    log("Channel closed (read 0)");
                    return;
                }

                let mut reassembler = self.reassembler.lock().unwrap();
                if let Some(full) = reassembler.push_read(&buf[..cb as usize]) {
                    drop(reassembler);
                    self.handle_received_payload(&full);
                    break 'read_loop;
                }
            }

            std::thread::sleep(Duration::from_millis(PING_INTERVAL_MS));
        }
    }

    fn run_file_handle_mode(&mut self) {
        log("Entering file-handle mode (Ctrl+C to exit)...");

        let Some(read_event) = &self.read_event else {
            log("Events not initialized");
            return;
        };
        let Some(write_event) = &self.write_event else {
            log("Events not initialized");
            return;
        };

        let file = match self.file {
            Some(f) => SendHandle::new(f),
            None => {
                log("File handle not available");
                return;
            }
        };

        let stop_read = self.stop.clone();
        let stop_write = self.stop.clone();
        let reassembler = Arc::new(Mutex::new(DvcReassembler::new()));
        let reassembler_read = reassembler.clone();
        let write_queue = self.write_queue.clone();
        let read_event_handle = SendHandle::new(read_event.get());
        let write_event_handle = SendHandle::new(write_event.get());

        // Start read thread
        let read_thread = std::thread::spawn(move || {
            Self::file_handle_read_loop(file, read_event_handle, stop_read, reassembler_read);
        });

        // Start write thread
        let write_thread = std::thread::spawn(move || {
            Self::file_handle_write_loop(file, write_event_handle, stop_write, write_queue);
        });

        // Ping loop on main thread
        while !self.stop.load(Ordering::Relaxed) {
            if self.channel.is_none() {
                break;
            }

            let (framed, seq) = self.build_ping_frame();
            if !framed.is_empty() {
                self.write_queue.enqueue(framed);
                log(&format!("Queued ping seq={}", seq));
            }

            std::thread::sleep(Duration::from_millis(PING_INTERVAL_MS));
        }

        // Stop threads
        self.request_stop();

        let _ = read_thread.join();
        let _ = write_thread.join();

        log("File-handle threads stopped");
    }

    fn file_handle_read_loop(
        file: SendHandle,
        event: SendHandle,
        stop: Arc<AtomicBool>,
        reassembler: Arc<Mutex<DvcReassembler>>,
    ) {
        log("Read loop started");

        while !stop.load(Ordering::Relaxed) {
            let mut buf = vec![0u8; READ_BUFFER_SIZE];
            let mut cb: u32 = 0;

            unsafe {
                let _ = ResetEvent(event.get());
            }

            let mut ov = OVERLAPPED {
                hEvent: event.get(),
                ..Default::default()
            };

            let ok = unsafe { ReadFile(file.get(), Some(&mut buf), Some(&mut cb), Some(&mut ov)) };

            if ok.is_err() {
                let e = unsafe { GetLastError() };
                if e.0 == ERROR_IO_PENDING.0 {
                    // Wait for completion
                    unsafe { WaitForSingleObject(event.get(), INFINITE) };
                    let result = unsafe { GetOverlappedResult(file.get(), &ov, &mut cb, false) };
                    if result.is_err() {
                        let e2 = unsafe { GetLastError() };
                        if e2.0 == ERROR_OPERATION_ABORTED.0 {
                            log("Read cancelled");
                        } else if is_channel_closed_error(e2.0) {
                            log("ReadFile: channel closed");
                        } else {
                            log(&format!("GetOverlappedResult(read) failed: {:?}", e2));
                        }
                        break;
                    }
                } else if is_channel_closed_error(e.0) {
                    log("ReadFile failed: channel closed");
                    break;
                } else {
                    log(&format!("ReadFile failed: {:?}", e));
                    break;
                }
            }

            if cb == 0 {
                log("Channel closed (read 0)");
                break;
            }

            let mut reassembler = reassembler.lock().unwrap();
            if let Some(full) = reassembler.push_read(&buf[..cb as usize]) {
                drop(reassembler);
                Self::handle_received_payload_static(&full);
            }
        }

        log("Read loop exited");
    }

    fn file_handle_write_loop(
        file: SendHandle,
        event: SendHandle,
        stop: Arc<AtomicBool>,
        write_queue: Arc<WriteQueue>,
    ) {
        log("Write loop started");

        while !stop.load(Ordering::Relaxed) {
            let Some(data) = write_queue.dequeue(&stop) else {
                break;
            };

            unsafe {
                let _ = ResetEvent(event.get());
            }

            let mut ov = OVERLAPPED {
                hEvent: event.get(),
                ..Default::default()
            };

            let mut written: u32 = 0;
            let ok = unsafe { WriteFile(file.get(), Some(&data), Some(&mut written), Some(&mut ov)) };

            if ok.is_err() {
                let e = unsafe { GetLastError() };
                if e.0 == ERROR_IO_PENDING.0 {
                    unsafe { WaitForSingleObject(event.get(), INFINITE) };
                    let result = unsafe { GetOverlappedResult(file.get(), &ov, &mut written, false) };
                    if result.is_err() {
                        let e2 = unsafe { GetLastError() };
                        if e2.0 == ERROR_OPERATION_ABORTED.0 {
                            log("Write cancelled");
                        } else {
                            log(&format!("GetOverlappedResult(write) failed: {:?}", e2));
                        }
                        break;
                    }
                } else {
                    log(&format!("WriteFile failed: {:?}", e));
                    break;
                }
            }
        }

        log("Write loop exited");
    }

    fn handle_received_payload(&self, data: &[u8]) {
        Self::handle_received_payload_static(data);
    }

    fn handle_received_payload_static(data: &[u8]) {
        let (status, message, _) = try_parse_framed(data);

        match status {
            FrameParseStatus::Ok => {
                if let Some(msg) = message {
                    let now = utc_ticks_100ns();
                    let rtt = (now - msg.utc_ticks).max(0);
                    let rtt_ms = rtt as f64 / 10000.0;

                    log(&format!(
                        "Received echo seq={}, payload={} bytes, RTT={:.2} ms",
                        msg.sequence_number,
                        msg.payload.len(),
                        rtt_ms
                    ));
                }
            }
            _ => {
                log("Failed to parse received message");
            }
        }
    }
}

// -------------------------------------------------------------------------------------------------
// Console handling
// -------------------------------------------------------------------------------------------------

fn ensure_console() {
    unsafe {
        let h_out = GetStdHandle(STD_OUTPUT_HANDLE).unwrap_or(HANDLE::default());
        if !h_out.is_invalid() && !h_out.0.is_null() {
            let mut mode = CONSOLE_MODE::default();
            if GetConsoleMode(h_out, &mut mode).is_ok() {
                return; // Console already present
            }
        }

        // Try to attach to parent console
        if AttachConsole(ATTACH_PARENT_PROCESS).is_err() {
            let _ = AllocConsole();
        }
    }
}

// -------------------------------------------------------------------------------------------------
// Main
// -------------------------------------------------------------------------------------------------

fn main() {
    let args: Vec<String> = std::env::args().collect();

    let has_arg = |a: &str| -> bool {
        args.iter()
            .skip(1)
            .any(|arg| arg.eq_ignore_ascii_case(a))
    };

    if has_arg("/help") || has_arg("-help") || has_arg("/h") || has_arg("-h") ||
        has_arg("/?") || has_arg("-?") {
        println!("Usage: rdp-simple-plugin-server-rust [options]");
        println!();
        println!("Options:");
        println!("  /filehandle, /f   Use file handle mode (ReadFile/WriteFile)");
        println!("                instead of WTS API mode (default)");
        println!("  /help         Show this help message");
        return;
    }

    let use_file_handle = has_arg("/filehandle") || has_arg("-filehandle") ||
        has_arg("/f") || has_arg("-f");
    if use_file_handle {
        println!("File-handle mode enabled");
    }

    ensure_console();

    let mut server = SimpleServer::new(use_file_handle);
    let stop = server.get_stop();

    // Set up Ctrl+C handler
    ctrlc::set_handler(move || {
        log("Ctrl+C received, exiting...");
        stop.store(true, Ordering::Relaxed);
    })
    .expect("Error setting Ctrl+C handler");

    std::process::exit(server.run());
}
