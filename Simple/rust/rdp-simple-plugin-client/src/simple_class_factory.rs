// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! COM Class Factory Implementation
//!
//! Simple IClassFactory implementation for creating RdpPlugin instances.

use std::sync::atomic::{AtomicUsize, Ordering};
use windows::core::*;
use windows::Win32::Foundation::{BOOL, CLASS_E_NOAGGREGATION, TRUE};
use windows::Win32::System::Com::*;
use windows::Win32::System::RemoteDesktop::IWTSPlugin;

use crate::rdp_plugin::RdpPlugin;

/// Global lock count for the server
static LOCK_COUNT: AtomicUsize = AtomicUsize::new(0);

/// Get current lock count
pub fn get_lock_count() -> usize {
    LOCK_COUNT.load(Ordering::SeqCst)
}

/// Increment lock count
fn increment_lock() {
    LOCK_COUNT.fetch_add(1, Ordering::SeqCst);
}

/// Decrement lock count
fn decrement_lock() {
    LOCK_COUNT.fetch_sub(1, Ordering::SeqCst);
}

/// Log function for plugin output
fn plugin_log(msg: &str) {
    println!("{}", msg);
}

// -------------------------------------------------------------------------------------------------
// SimpleClassFactory
// -------------------------------------------------------------------------------------------------

#[implement(IClassFactory)]
pub struct SimpleClassFactory;

impl SimpleClassFactory {
    pub fn new() -> Self {
        println!("[SimpleClassFactory] Constructor");
        increment_lock();
        Self
    }
}

impl Default for SimpleClassFactory {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for SimpleClassFactory {
    fn drop(&mut self) {
        println!("[SimpleClassFactory] Destructor");
        decrement_lock();
    }
}

impl IClassFactory_Impl for SimpleClassFactory_Impl {
    fn CreateInstance(
        &self,
        outer: Option<&IUnknown>,
        iid: *const GUID,
        object: *mut *mut std::ffi::c_void,
    ) -> Result<()> {
        println!("[SimpleClassFactory] CreateInstance");

        // No aggregation support
        if outer.is_some() {
            return Err(Error::new(CLASS_E_NOAGGREGATION, "Aggregation not supported"));
        }

        // Create the plugin instance
        let plugin: IWTSPlugin = RdpPlugin::with_log(plugin_log, "[RdpPlugin] ").into();

        // Query for the requested interface and return it
        unsafe {
            plugin.query(&*iid, object as *mut _).ok()
        }
    }

    fn LockServer(&self, lock: BOOL) -> Result<()> {
        if lock == TRUE {
            println!("[SimpleClassFactory] LockServer(TRUE)");
            increment_lock();
        } else {
            println!("[SimpleClassFactory] LockServer(FALSE)");
            decrement_lock();
        }
        Ok(())
    }
}
