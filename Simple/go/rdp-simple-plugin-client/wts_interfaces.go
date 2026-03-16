// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//go:build windows

package main

import (
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

// -----------------------------------------------------------------------------------------------
// Interface IIDs (from the RDP DVC plugin IDL / Windows SDK headers)
//
// NOTE: These GUIDs are stable across implementations; keep them as value types (not pointers).
// -----------------------------------------------------------------------------------------------

// IWTSPlugin IID: {A1230201-1439-4E62-A414-190D0AC3D40E}
var IID_IWTSPlugin = windows.GUID{
	Data1: 0xA1230201, Data2: 0x1439, Data3: 0x4E62,
	Data4: [8]byte{0xA4, 0x14, 0x19, 0x0D, 0x0A, 0xC3, 0xD4, 0x0E},
}

// IWTSListenerCallback IID: {A1230203-D6A7-11D8-B9FD-000BDBD1F198}
var IID_IWTSListenerCallback = windows.GUID{
	Data1: 0xA1230203, Data2: 0xD6A7, Data3: 0x11D8,
	Data4: [8]byte{0xB9, 0xFD, 0x00, 0x0B, 0xDB, 0xD1, 0xF1, 0x98},
}

// IWTSVirtualChannelCallback IID: {A1230204-D6A7-11D8-B9FD-000BDBD1F198}
var IID_IWTSVirtualChannelCallback = windows.GUID{
	Data1: 0xA1230204, Data2: 0xD6A7, Data3: 0x11D8,
	Data4: [8]byte{0xB9, 0xFD, 0x00, 0x0B, 0xDB, 0xD1, 0xF1, 0x98},
}

// -----------------------------------------------------------------------------------------------
// Vtable structs for interfaces WE IMPLEMENT (called by the RDP client).
// -----------------------------------------------------------------------------------------------

// IWTSPluginVtbl is the vtable for our IWTSPlugin implementation.
type IWTSPluginVtbl struct {
	QueryInterface uintptr // func(this, riid, ppv uintptr) HRESULT
	AddRef         uintptr // func(this uintptr) ULONG
	Release        uintptr // func(this uintptr) ULONG
	Initialize     uintptr // func(this, pChannelMgr uintptr) HRESULT
	Connected      uintptr // func(this uintptr) HRESULT
	Disconnected   uintptr // func(this, dwDisconnectCode uintptr) HRESULT
	Terminated     uintptr // func(this uintptr) HRESULT
}

// IWTSListenerCallbackVtbl is the vtable for our IWTSListenerCallback implementation.
type IWTSListenerCallbackVtbl struct {
	QueryInterface         uintptr // func(this, riid, ppv uintptr) HRESULT
	AddRef                 uintptr // func(this uintptr) ULONG
	Release                uintptr // func(this uintptr) ULONG
	OnNewChannelConnection uintptr // func(this, pChannel, data, pbAccept, ppCallback uintptr) HRESULT
}

// IWTSVirtualChannelCallbackVtbl is the vtable for our IWTSVirtualChannelCallback implementation.
type IWTSVirtualChannelCallbackVtbl struct {
	QueryInterface uintptr // func(this, riid, ppv uintptr) HRESULT
	AddRef         uintptr // func(this uintptr) ULONG
	Release        uintptr // func(this uintptr) ULONG
	OnDataReceived uintptr // func(this, cbSize, pBuffer uintptr) HRESULT
	OnClose        uintptr // func(this uintptr) HRESULT
}

// -----------------------------------------------------------------------------------------------
// Minimal COM types for interfaces we CALL INTO (implemented by the RDP client).
//
// These are not our exported interfaces; these are pointers passed into our plugin.
// Use syscall.SyscallN to invoke vtable methods (stdcall-style).
// -----------------------------------------------------------------------------------------------

// IWTSVirtualChannelManager is provided by the RDP client and passed to IWTSPlugin::Initialize.
// We call CreateListener to bind a listener for our dynamic virtual channel name.
type IWTSVirtualChannelManagerVtbl struct {
	QueryInterface uintptr
	AddRef         uintptr
	Release        uintptr

	// HRESULT CreateListener(
	//     const char* pszChannelName,   // ANSI byte string, null-terminated
	//     ULONG       ulFlags,
	//     IWTSListenerCallback* pListenerCallback,
	//     IWTSListener** ppListener
	// );
	//
	// IMPORTANT:
	// - Despite many WTS APIs using wide strings, this channel name is ANSI in the plugin IDL.
	// - Your code must pass a null-terminated byte string ("dvc::... \x00").
	CreateListener uintptr
}

type IWTSVirtualChannelManager struct {
	Vtbl *IWTSVirtualChannelManagerVtbl
}

// AddRef increments reference count (delegates to IUnknown).
func (m *IWTSVirtualChannelManager) AddRef() uint32 {
	return cast[IUnknown](unsafe.Pointer(m)).AddRef()
}

// Release decrements reference count (delegates to IUnknown).
func (m *IWTSVirtualChannelManager) Release() uint32 {
	return cast[IUnknown](unsafe.Pointer(m)).Release()
}

// CreateListener: pszChannelName is ANSI (const char*) per IDL, NOT LPCWSTR.
// name must be null-terminated.
func (m *IWTSVirtualChannelManager) CreateListener(
	name *byte,
	flags uint32,
	cb unsafe.Pointer, // IWTSListenerCallback*
	outListener **IWTSListener, // IWTSListener**
) HRESULT {
	r1, _, _ := syscall.SyscallN(
		m.Vtbl.CreateListener,
		uintptr(unsafe.Pointer(m)),
		uintptr(unsafe.Pointer(name)),
		uintptr(flags),
		uintptr(cb),
		uintptr(unsafe.Pointer(outListener)),
	)
	return hrFromCall(r1)
}

// IWTSListener is returned by CreateListener (RDP client implementation).
// It's IUnknown-only for our purposes - we just need Release() on shutdown.
type IWTSListener = IUnknown

// IWTSVirtualChannel is provided by the RDP client on OnNewChannelConnection.
// We call Write() to send data and Release() when done.
type IWTSVirtualChannelVtbl struct {
	QueryInterface uintptr
	AddRef         uintptr
	Release        uintptr

	// HRESULT Write(ULONG cbSize, BYTE* pBuffer, IUnknown* pReserved);
	// pReserved must be NULL.
	Write uintptr

	// HRESULT Close();
	Close uintptr
}

type IWTSVirtualChannel struct{ Vtbl *IWTSVirtualChannelVtbl }

func (c *IWTSVirtualChannel) AddRef() uint32 {
	r1, _, _ := syscall.SyscallN(c.Vtbl.AddRef, uintptr(unsafe.Pointer(c)))
	return uint32(r1)
}

func (c *IWTSVirtualChannel) Release() uint32 {
	r1, _, _ := syscall.SyscallN(c.Vtbl.Release, uintptr(unsafe.Pointer(c)))
	return uint32(r1)
}

func (c *IWTSVirtualChannel) Write(buf []byte) HRESULT {
	var p unsafe.Pointer
	if len(buf) > 0 {
		p = unsafe.Pointer(&buf[0])
	}
	r1, _, _ := syscall.SyscallN(
		c.Vtbl.Write,
		uintptr(unsafe.Pointer(c)),
		uintptr(uint32(len(buf))),
		uintptr(p),
		0, // pReserved must be NULL
	)
	return hrFromCall(r1)
}

func (c *IWTSVirtualChannel) Close() HRESULT {
	r1, _, _ := syscall.SyscallN(c.Vtbl.Close, uintptr(unsafe.Pointer(c)))
	return hrFromCall(r1)
}
