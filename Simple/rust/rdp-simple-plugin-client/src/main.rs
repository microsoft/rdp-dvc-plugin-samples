// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! Simple RDP DVC Plugin Client - LocalServer COM Component
//!
//! This is the client-side component that runs inside the RDP client process as a COM LocalServer.
//! It implements IWTSPlugin to handle incoming DVC connections and echo data back.

use std::env;
use std::ptr;
use std::sync::atomic::{AtomicPtr, Ordering};
use std::time::Duration;
use windows::core::*;
use windows::Win32::Foundation::*;
use windows::Win32::System::Com::*;
use windows::Win32::System::Console::{SetConsoleCtrlHandler, CTRL_C_EVENT, CTRL_CLOSE_EVENT, CTRL_BREAK_EVENT, CTRL_SHUTDOWN_EVENT};
use windows::Win32::System::Threading::*;

mod rdp_plugin;
mod registry_helper;
mod simple_class_factory;

use registry_helper::RegistryHelper;
use simple_class_factory::{get_lock_count, SimpleClassFactory};

/// COM CLSID for the DVC plugin
const CLSID_RDP_PLUGIN: GUID = GUID::from_u128(0xD9B80669_C06A_4BD1_9CB1_3B7168C9E3A3);

/// Shutdown event handle (thread-safe atomic pointer)
static G_SHUTDOWN_EVENT: AtomicPtr<std::ffi::c_void> = AtomicPtr::new(ptr::null_mut());

/// Helper to get shutdown event as HANDLE
fn get_shutdown_event() -> HANDLE {
    HANDLE(G_SHUTDOWN_EVENT.load(Ordering::SeqCst))
}

/// Helper to set shutdown event
fn set_shutdown_event(h: HANDLE) {
    G_SHUTDOWN_EVENT.store(h.0, Ordering::SeqCst);
}

// -------------------------------------------------------------------------------------------------
// Logging
// -------------------------------------------------------------------------------------------------

fn program_log(msg: &str) {
    println!("[Program] {}", msg);
}

// -------------------------------------------------------------------------------------------------
// COM Server Management
// -------------------------------------------------------------------------------------------------

fn register_class_object() -> Result<u32> {
    program_log("Registering class object:");
    program_log(&format!("  CLSID: {:?}", CLSID_RDP_PLUGIN));
    
    let factory: IClassFactory = SimpleClassFactory::new().into();
    
    unsafe {
        let cookie = CoRegisterClassObject(
            &CLSID_RDP_PLUGIN,
            &factory,
            CLSCTX_LOCAL_SERVER,
            REGCLS_MULTIPLEUSE | REGCLS_SUSPENDED,
        )?;
        
        program_log(&format!("  Cookie: {}", cookie));
        Ok(cookie)
    }
}

fn resume_class_objects() -> Result<()> {
    unsafe {
        CoResumeClassObjects()?;
    }
    Ok(())
}

fn revoke_class_object(cookie: u32) {
    if cookie != 0 {
        unsafe {
            let _ = CoRevokeClassObject(cookie);
        }
    }
}

// -------------------------------------------------------------------------------------------------
// Console Ctrl Handler
// -------------------------------------------------------------------------------------------------

unsafe extern "system" fn ctrl_handler(ctrl_type: u32) -> BOOL {
    if ctrl_type == CTRL_C_EVENT || ctrl_type == CTRL_CLOSE_EVENT 
        || ctrl_type == CTRL_BREAK_EVENT || ctrl_type == CTRL_SHUTDOWN_EVENT 
    {
        program_log("Ctrl signal received, shutting down...");
        let h = get_shutdown_event();
        if !h.is_invalid() {
            let _ = SetEvent(h);
        }
        TRUE
    } else {
        FALSE
    }
}

// -------------------------------------------------------------------------------------------------
// Main Server Loop
// -------------------------------------------------------------------------------------------------

fn run_server(_cookie: u32) {
    program_log("LocalServer running. Press Ctrl+C to stop.");

    let idle_check_interval = Duration::from_secs(5);

    loop {
        // Check for shutdown event
        let wait_result = unsafe {
            WaitForSingleObject(get_shutdown_event(), idle_check_interval.as_millis() as u32)
        };

        if wait_result == WAIT_EVENT(0) {
            program_log("Shutdown event signaled");
            break;
        }

        // Check if we should shutdown due to idle (no locks)
        let lock_count = get_lock_count();
        if lock_count <= 0 {
            program_log(&format!("No active locks (lockCount={}), shutting down", lock_count));
            break;
        }
    }

    program_log("Shutting down");
}

// -------------------------------------------------------------------------------------------------
// Command Line Handling
// -------------------------------------------------------------------------------------------------

fn show_help() {
    println!("Usage: rdp-simple-plugin-client-rust [options]");
    println!();
    println!("Options:");
    println!("  /register, -register       Register the plugin (per-user)");
    println!("  /unregister, -unregister   Unregister the plugin");
    println!("  /machine, -machine         Use HKLM instead of HKCU (requires admin)");
    println!("  /help, -help, /?, -?       Show this help message");
    println!();
    println!("Note: Both / and - prefixes are supported for all options.");
    println!("Without arguments (or with -Embedding), runs as COM LocalServer.");
}

fn handle_command_line() -> Option<i32> {
    let args: Vec<String> = env::args().collect();
    
    let has_arg = |a: &str| -> bool {
        args.iter()
            .skip(1)
            .any(|arg| arg.eq_ignore_ascii_case(a))
    };

    // Help
    if has_arg("/help") || has_arg("-help") || has_arg("/h") || has_arg("-h") ||
        has_arg("/?") || has_arg("-?") {
        show_help();
        return Some(0);
    }

    // Check for registration flags
    let should_register = has_arg("/register") || has_arg("-register");
    let should_unregister = has_arg("/unregister") || has_arg("-unregister");
    let per_user = !(has_arg("/machine") || has_arg("-machine"));

    if should_register {
        println!("Registering plugin{}...", if per_user { " (per-user)" } else { " (machine)" });
        let success = RegistryHelper::register_addin_local_server(per_user);
        println!("{}", if success { "Registration successful!" } else { "Registration failed!" });
        if !success && !per_user {
            println!("Try running as administrator.");
        }
        return Some(if success { 0 } else { 1 });
    }

    if should_unregister {
        println!("Unregistering plugin{}...", if per_user { " (per-user)" } else { " (machine)" });
        let success = RegistryHelper::unregister_addin_local_server(per_user);
        println!("{}", if success { "Unregistration successful!" } else { "Unregistration failed!" });
        if !success && !per_user {
            println!("Try running as administrator.");
        }
        return Some(if success { 0 } else { 1 });
    }

    // Check for -Embedding (COM activation)
    if has_arg("-Embedding") || has_arg("/Embedding") {
        program_log("Launched with -Embedding (COM activation)");
    }

    // Continue to run server
    None
}

// -------------------------------------------------------------------------------------------------
// Main
// -------------------------------------------------------------------------------------------------

fn main() {
    // Handle command line arguments
    if let Some(exit_code) = handle_command_line() {
        std::process::exit(exit_code);
    }

    unsafe {
        // Create shutdown event
        let shutdown_event = CreateEventW(None, TRUE, FALSE, None)
            .expect("Failed to create shutdown event");
        set_shutdown_event(shutdown_event);

        // Install Ctrl+C handler
        SetConsoleCtrlHandler(Some(ctrl_handler), TRUE)
            .expect("Failed to set console ctrl handler");

        // Initialize COM
        let hr = CoInitializeEx(None, COINIT_MULTITHREADED);
        if hr.is_err() {
            eprintln!("CoInitializeEx failed: {:?}", hr);
            std::process::exit(1);
        }

        // Register class object
        let cookie = match register_class_object() {
            Ok(c) => c,
            Err(e) => {
                eprintln!("Failed to register class object: {:?}", e);
                CoUninitialize();
                std::process::exit(1);
            }
        };

        // Resume class objects (make them available for activation)
        if let Err(e) = resume_class_objects() {
            eprintln!("Failed to resume class objects: {:?}", e);
            revoke_class_object(cookie);
            CoUninitialize();
            std::process::exit(1);
        }

        // Run the server
        run_server(cookie);

        // Cleanup
        revoke_class_object(cookie);
        
        let h = get_shutdown_event();
        if !h.is_invalid() {
            let _ = CloseHandle(h);
        }
        
        CoUninitialize();
    }
}
