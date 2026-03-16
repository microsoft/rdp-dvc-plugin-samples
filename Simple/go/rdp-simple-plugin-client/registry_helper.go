// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//go:build windows

package main

import (
	"fmt"
	"os"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

const (
	PluginCLSID = "{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}"
	AddinName   = "SampleRdpSimplePlugin"
	ChannelName = "dvc::sample::simpleplugin"
)

func addinsKeyPath() string {
	return `Software\Microsoft\Terminal Server Client\Default\AddIns\` + AddinName
}

// Per-user COM registration uses HKCU\Software\Classes (not HKCR directly).
func clsidRoot() string        { return `Software\Classes\CLSID\` + PluginCLSID }
func clsidLocalServer() string { return clsidRoot() + `\LocalServer32` }

func RegisterAddInLocalServer(perUser bool) bool {
	exePath, err := os.Executable()
	if err != nil {
		fmt.Printf("[Registry] os.Executable failed: %v\n", err)
		return false
	}

	root := registry.CURRENT_USER
	scope := "HKCU"
	if !perUser {
		root = registry.LOCAL_MACHINE
		scope = "HKLM"
	}

	// Quote the path and add -Embedding for proper COM LocalServer activation.
	// The RDP client launches LocalServer with -Embedding automatically, but being explicit is safer.
	localServerCmd := fmt.Sprintf(`"%s" -Embedding`, exePath)

	fmt.Printf("[Registry] Register LocalServer (%s)\n", scope)
	fmt.Printf("  CLSID: %s\n  AddIn: %s\n  CMD:   %s\n", PluginCLSID, AddinName, localServerCmd)

	// AddIns\<AddinName>\Name = "{CLSID}"  (CoCreateInstance activation)
	if err := setRegSZ(root, addinsKeyPath(), "Name", PluginCLSID); err != nil {
		fmt.Printf("[Registry] AddIns write failed: %v\n", err)
		return false
	}

	// CLSID\{...}\LocalServer32\(Default) = "\"path-to-exe\" -Embedding"
	if err := setRegSZ(root, clsidLocalServer(), "", localServerCmd); err != nil {
		fmt.Printf("[Registry] LocalServer32 write failed: %v\n", err)
		return false
	}

	// Optional niceties
	_ = setRegSZ(root, clsidRoot(), "", "Sample RDP Simple Plugin (Go LocalServer)")
	return true
}

func UnregisterAddInLocalServer() bool {
	fmt.Printf("[Registry] Unregister (HKCU + HKLM best-effort)\n")
	ok1 := deleteTree(registry.CURRENT_USER, addinsKeyPath())
	ok2 := deleteTree(registry.CURRENT_USER, clsidRoot())

	ok3 := deleteTree(registry.LOCAL_MACHINE, addinsKeyPath())
	ok4 := deleteTree(registry.LOCAL_MACHINE, clsidRoot())

	return ok1 || ok2 || ok3 || ok4
}

func setRegSZ(root registry.Key, subKey, name, value string) error {
	k, _, err := registry.CreateKey(root, subKey, registry.SET_VALUE)
	if err != nil {
		return err
	}
	defer k.Close()
	return k.SetStringValue(name, value)
}

var pRegDeleteTreeW = windows.NewLazySystemDLL("advapi32.dll").NewProc("RegDeleteTreeW")

const (
	errorSuccess      = 0
	errorFileNotFound = 2 // ERROR_FILE_NOT_FOUND - key doesn't exist, treat as success for uninstall
)

// deleteTree uses RegDeleteTreeW to recursively delete a registry key and all subkeys.
// Returns true on success or if the key doesn't exist (ERROR_FILE_NOT_FOUND).
func deleteTree(root registry.Key, subKey string) bool {
	subKeyPtr, err := windows.UTF16PtrFromString(subKey)
	if err != nil {
		return false
	}
	// RegDeleteTreeW(HKEY hKey, LPCWSTR lpSubKey) -> LSTATUS
	// registry.Key is a uintptr alias for HKEY
	r1, _, _ := pRegDeleteTreeW.Call(uintptr(root), uintptr(unsafe.Pointer(subKeyPtr)))
	return r1 == errorSuccess || r1 == errorFileNotFound
}
