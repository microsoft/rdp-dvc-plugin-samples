// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//go:build windows

package main

import (
	"fmt"
	"os"
	"strings"
	"unsafe"

	"golang.org/x/sys/windows"
)

var CLSID_RdpPlugin = windows.GUID{Data1: 0xD9B80669, Data2: 0xC06A, Data3: 0x4BD1, Data4: [8]byte{0x9C, 0xB1, 0x3B, 0x71, 0x68, 0xC9, 0xE3, 0xA3}}

func showHelp() {
	fmt.Println("Usage: rdp-simple-plugin-client-go [options]")
	fmt.Println()
	fmt.Println("Options:")
	fmt.Println("  /register, -register       Register the plugin (per-user)")
	fmt.Println("  /unregister, -unregister   Unregister the plugin")
	fmt.Println("  /machine, -machine         Use HKLM instead of HKCU (requires admin)")
	fmt.Println("  /help, -help, /?, -?       Show this help message")
	fmt.Println()
	fmt.Println("Note: Both / and - prefixes are supported for all options.")
	fmt.Println("Without arguments (or with -Embedding), runs as COM LocalServer.")
}

func main() {
	args := os.Args[1:]

	normalize := func(arg string) string {
		if strings.HasPrefix(arg, "/") || strings.HasPrefix(arg, "-") {
			arg = arg[1:]
		}
		return strings.ToLower(arg)
	}

	hasArg := func(arg string) bool {
		for _, a := range args {
			if normalize(a) == arg {
				return true
			}
		}
		return false
	}

	// Help
	if hasArg("help") || hasArg("h") || hasArg("?") {
		showHelp()
		return
	}

	// Registration flags
	shouldRegister := hasArg("register")
	shouldUnregister := hasArg("unregister")
	perUser := !hasArg("machine")

	if shouldRegister {
		ok := RegisterAddInLocalServer(perUser)
		if !ok {
			os.Exit(1)
		}
		return
	}

	if shouldUnregister {
		ok := UnregisterAddInLocalServer()
		if !ok {
			os.Exit(1)
		}
		return
	}

	// Check for -Embedding (COM activation)
	if hasArg("embedding") {
		fmt.Printf("[Program] Launched with -Embedding (COM activation)\n")
	}

	if err := windows.CoInitializeEx(0, windows.COINIT_MULTITHREADED); err != nil {
		fmt.Printf("[Program] CoInitializeEx failed: %v\n", err)
		os.Exit(1)
	}
	defer windows.CoUninitialize()

	mainTID := windows.GetCurrentThreadId()

	// Ensure this thread has a message queue before anyone PostThreadMessage()s to it.
	ensureMessageQueue()

	// Store thread ID for decLock() auto-quit when lock count hits zero
	gServerTID = mainTID

	// Ctrl+C -> post WM_QUIT to the message loop thread
	installCtrlCHandler(mainTID)

	factory := newClassFactory()

	var cookie uint32
	r1, _, _ := pCoRegisterClassObject.Call(
		uintptr(unsafe.Pointer(&CLSID_RdpPlugin)),
		uintptr(unsafe.Pointer(factory)),
		uintptr(windows.CLSCTX_LOCAL_SERVER),
		REGCLS_MULTIPLEUSE|REGCLS_SUSPENDED,
		uintptr(unsafe.Pointer(&cookie)),
	)
	hr := hrFromCall(r1)
	if !SUCCEEDED(hr) {
		fmt.Printf("[Program] CoRegisterClassObject failed: 0x%08X\n", uint32(hr))
		os.Exit(1)
	}

	_, _, _ = pCoResumeClassObjects.Call()
	fmt.Printf("[Program] LocalServer running. lockCount=%d cookie=%d\n", gLockCount, cookie)

	messageLoop()

	_, _, _ = pCoRevokeClassObject.Call(uintptr(cookie))
	fmt.Printf("[Program] Exiting. lockCount=%d\n", gLockCount)
}
