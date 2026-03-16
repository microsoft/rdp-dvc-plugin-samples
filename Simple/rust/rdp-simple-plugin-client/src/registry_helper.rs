// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! Registry Helper for COM LocalServer Registration
//!
//! Handles registration of the plugin as a COM LocalServer32 and RDP client AddIn.

use std::env;
use windows::core::*;
use windows::Win32::System::Registry::*;

/// COM CLSID for the DVC plugin
pub const PLUGIN_CLSID: &str = "{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}";

/// AddIn name for RDP client registration
pub const ADDIN_NAME: &str = "SampleRdpSimplePlugin";

pub struct RegistryHelper;

impl RegistryHelper {
    /// Register the plugin as an AddIn LocalServer.
    /// 
    /// Creates:
    /// - CLSID key with LocalServer32 entry
    /// - AddIn key with Name value pointing to CLSID
    pub fn register_addin_local_server(per_user: bool) -> bool {
        let root_key = if per_user { HKEY_CURRENT_USER } else { HKEY_LOCAL_MACHINE };
        let exe_path = match env::current_exe() {
            Ok(p) => p.to_string_lossy().into_owned(),
            Err(_) => return false,
        };

        println!("[RegistryHelper] Registering LocalServer32:");
        println!("  CLSID: {}", PLUGIN_CLSID);
        println!("  AddIn: {}", ADDIN_NAME);
        println!("  Path: {}", exe_path);
        println!("  Scope: {}", if per_user { "HKCU" } else { "HKLM" });

        // Create CLSID key
        let clsid_path = format!("Software\\Classes\\CLSID\\{}", PLUGIN_CLSID);
        if !Self::create_key(root_key, &clsid_path) {
            println!("[RegistryHelper] Failed to create CLSID key");
            return false;
        }

        // Create LocalServer32 subkey
        let local_server_path = format!("{}\\LocalServer32", clsid_path);
        if !Self::create_key(root_key, &local_server_path) {
            println!("[RegistryHelper] Failed to create LocalServer32 key");
            return false;
        }

        // Set default value to exe path
        if !Self::set_value(root_key, &local_server_path, "", &exe_path) {
            println!("[RegistryHelper] Failed to set LocalServer32 path");
            return false;
        }

        // Create AddIn key
        let addin_path = format!(
            "Software\\Microsoft\\Terminal Server Client\\Default\\AddIns\\{}",
            ADDIN_NAME
        );
        if !Self::create_key(root_key, &addin_path) {
            println!("[RegistryHelper] Failed to create AddIn key");
            return false;
        }

        // Set Name value to CLSID
        if !Self::set_value(root_key, &addin_path, "Name", PLUGIN_CLSID) {
            println!("[RegistryHelper] Failed to set AddIn Name value");
            return false;
        }

        println!("[RegistryHelper] Registration successful");
        true
    }

    /// Unregister the plugin.
    pub fn unregister_addin_local_server(per_user: bool) -> bool {
        let root_key = if per_user { HKEY_CURRENT_USER } else { HKEY_LOCAL_MACHINE };

        println!("[RegistryHelper] Unregistering:");
        println!("  CLSID: {}", PLUGIN_CLSID);
        println!("  AddIn: {}", ADDIN_NAME);
        println!("  Scope: {}", if per_user { "HKCU" } else { "HKLM" });

        // Remove AddIn key
        let addin_path = format!(
            "Software\\Microsoft\\Terminal Server Client\\Default\\AddIns\\{}",
            ADDIN_NAME
        );
        if !Self::delete_tree(root_key, &addin_path) {
            println!("[RegistryHelper] Failed to delete AddIn key (may not exist)");
            // Don't fail overall - key may not exist
        }

        // Remove CLSID key
        let clsid_path = format!("Software\\Classes\\CLSID\\{}", PLUGIN_CLSID);
        if !Self::delete_tree(root_key, &clsid_path) {
            println!("[RegistryHelper] Failed to delete CLSID key (may not exist)");
            // Don't fail overall - key may not exist
        }

        println!("[RegistryHelper] Unregistration complete");
        true
    }

    // -------------------------------------------------------------------------------------
    // Private helper functions
    // -------------------------------------------------------------------------------------

    fn create_key(root: HKEY, sub_key: &str) -> bool {
        unsafe {
            let sub_key_w: Vec<u16> = sub_key.encode_utf16().chain(std::iter::once(0)).collect();
            let mut h_key = HKEY::default();
            let result = RegCreateKeyW(root, PCWSTR(sub_key_w.as_ptr()), &mut h_key);
            if result.is_ok() {
                let _ = RegCloseKey(h_key);
                true
            } else {
                false
            }
        }
    }

    fn set_value(root: HKEY, sub_key: &str, value_name: &str, data: &str) -> bool {
        unsafe {
            let sub_key_w: Vec<u16> = sub_key.encode_utf16().chain(std::iter::once(0)).collect();
            let value_name_w: Vec<u16> = value_name.encode_utf16().chain(std::iter::once(0)).collect();
            let data_w: Vec<u16> = data.encode_utf16().chain(std::iter::once(0)).collect();

            let mut h_key = HKEY::default();
            let result = RegOpenKeyExW(root, PCWSTR(sub_key_w.as_ptr()), 0, KEY_WRITE, &mut h_key);

            if result.is_ok() {
                let data_bytes = std::slice::from_raw_parts(
                    data_w.as_ptr() as *const u8,
                    data_w.len() * 2,
                );
                let result = RegSetValueExW(
                    h_key,
                    PCWSTR(value_name_w.as_ptr()),
                    0,
                    REG_SZ,
                    Some(data_bytes),
                );
                let _ = RegCloseKey(h_key);
                result.is_ok()
            } else {
                false
            }
        }
    }

    fn delete_tree(root: HKEY, sub_key: &str) -> bool {
        unsafe {
            let sub_key_w: Vec<u16> = sub_key.encode_utf16().chain(std::iter::once(0)).collect();
            let result = RegDeleteTreeW(root, PCWSTR(sub_key_w.as_ptr()));
            result.is_ok()
        }
    }
}
