// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//go:build windows

package main

import (
	"fmt"
	"runtime"
	"sync"
	"sync/atomic"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

// Global singleton vtables - ensures lifetime outlives any COM reference
// and avoids per-instance allocations.
var (
	gIWTSPluginVtbl = IWTSPluginVtbl{
		QueryInterface: syscall.NewCallback(pluginQueryInterface),
		AddRef:         syscall.NewCallback(pluginAddRef),
		Release:        syscall.NewCallback(pluginRelease),
		Initialize:     syscall.NewCallback(pluginInitialize),
		Connected:      syscall.NewCallback(pluginConnected),
		Disconnected:   syscall.NewCallback(pluginDisconnected),
		Terminated:     syscall.NewCallback(pluginTerminated),
	}
	gIWTSListenerCallbackVtbl = IWTSListenerCallbackVtbl{
		QueryInterface:         syscall.NewCallback(pluginQueryInterface),
		AddRef:                 syscall.NewCallback(pluginAddRef),
		Release:                syscall.NewCallback(pluginRelease),
		OnNewChannelConnection: syscall.NewCallback(pluginOnNewChannelConnection),
	}
)

// comView is a generic COM view structure used for safe casting in QueryInterface.
// Both pluginComView and listenerComView have this same layout at the start.
// Vtbl is uintptr (not typed pointer) since we never dereference it here.
type comView struct {
	Vtbl uintptr
	Obj  *RdpPlugin
}

// We implement both interfaces on ONE object.
// QueryInterface returns the same "this" pointer for either IID (COM multiple inheritance pattern).
type RdpPlugin struct {
	// COM view structs - MUST be first and stable for COM to work
	pluginView   pluginComView
	listenerView listenerComView

	refCount   int32
	mu         sync.Mutex
	terminated atomic.Bool // set by Terminated; reject new connections after this

	channelManager   *IWTSVirtualChannelManager
	listener         *IWTSListener              // returned by CreateListener; Release on shutdown
	channelCallbacks map[int32]*ChannelCallback // prevent GC of callbacks
}

var gNextChannelID int32
var gPlugin *RdpPlugin // prevent GC of plugin

// pluginComView is the COM view for IWTSPlugin interface
type pluginComView struct {
	Vtbl *IWTSPluginVtbl
	Obj  *RdpPlugin
}

// listenerComView is the COM view for IWTSListenerCallback interface
type listenerComView struct {
	Vtbl *IWTSListenerCallbackVtbl
	Obj  *RdpPlugin
}

func newRdpPlugin() *RdpPlugin {
	p := &RdpPlugin{
		refCount:         1,
		channelCallbacks: make(map[int32]*ChannelCallback),
	}
	gPlugin = p // prevent GC

	// Initialize the embedded COM views with back-pointers and global vtables
	p.pluginView.Vtbl = &gIWTSPluginVtbl
	p.pluginView.Obj = p
	p.listenerView.Vtbl = &gIWTSListenerCallbackVtbl
	p.listenerView.Obj = p

	incLock()
	fmt.Printf("[RdpPlugin] RdpPlugin created\n")
	return p
}

func (p *RdpPlugin) asPluginPtr() unsafe.Pointer {
	return unsafe.Pointer(&p.pluginView)
}
func (p *RdpPlugin) asListenerPtr() unsafe.Pointer {
	return unsafe.Pointer(&p.listenerView)
}

func fromPluginThis(this uintptr) *RdpPlugin {
	return (*pluginComView)(unsafe.Pointer(this)).Obj
}
func fromListenerThis(this uintptr) *RdpPlugin {
	return (*listenerComView)(unsafe.Pointer(this)).Obj
}

func pluginQueryInterface(this, riid, ppv uintptr) uintptr {
	if ppv == 0 {
		return E_POINTER.Uintptr()
	}
	*(*uintptr)(unsafe.Pointer(ppv)) = 0

	// Use generic comView to safely extract Obj from either view type.
	// Both pluginComView and listenerComView have {Vtbl; Obj} at the same offsets.
	obj := (*comView)(unsafe.Pointer(this)).Obj
	id := (*windows.GUID)(unsafe.Pointer(riid))

	switch {
	case guidEqual(*id, IID_IUnknown), guidEqual(*id, IID_IWTSPlugin):
		*(*uintptr)(unsafe.Pointer(ppv)) = uintptr(obj.asPluginPtr())
		obj.addRef()
		return S_OK.Uintptr()
	case guidEqual(*id, IID_IWTSListenerCallback):
		*(*uintptr)(unsafe.Pointer(ppv)) = uintptr(obj.asListenerPtr())
		obj.addRef()
		return S_OK.Uintptr()
	default:
		return E_NOINTERFACE.Uintptr()
	}
}

// addRef increments the reference count directly on the object.
func (p *RdpPlugin) addRef() int32 {
	return atomic.AddInt32(&p.refCount, 1)
}

// release decrements the reference count; cleans up when it hits zero.
func (p *RdpPlugin) release() int32 {
	n := atomic.AddInt32(&p.refCount, -1)
	if n == 0 {
		fmt.Printf("[RdpPlugin] Final release\n")

		p.mu.Lock()
		// Release listener
		if p.listener != nil {
			p.listener.Release()
			p.listener = nil
		}

		// Release channelManager - we AddRef'd it in Initialize
		if p.channelManager != nil {
			p.channelManager.Release()
			p.channelManager = nil
		}

		// Don't clear channelCallbacks here.
		// Callbacks will delete themselves on OnClose while COM refs drain.

		gPlugin = nil // stop pinning after final release (under lock to avoid races)
		p.mu.Unlock()

		decLock()
	}
	return n
}

func pluginAddRef(this uintptr) uintptr {
	obj := (*comView)(unsafe.Pointer(this)).Obj
	return uintptr(uint32(obj.addRef()))
}

func pluginRelease(this uintptr) uintptr {
	obj := (*comView)(unsafe.Pointer(this)).Obj
	return uintptr(uint32(obj.release()))
}

// IWTSPlugin::Initialize(IWTSVirtualChannelManager*)
func pluginInitialize(this, channelManager uintptr) uintptr {
	obj := fromPluginThis(this)

	// Reject if already terminated (rare, but possible in edge cases)
	if obj.terminated.Load() {
		fmt.Printf("[RdpPlugin] Initialize ignored (terminated)\n")
		return S_OK.Uintptr()
	}

	obj.mu.Lock()
	defer obj.mu.Unlock()

	// Handle re-initialization: release previous resources if called twice
	if obj.listener != nil {
		obj.listener.Release()
		obj.listener = nil
	}
	if obj.channelManager != nil {
		obj.channelManager.Release()
		obj.channelManager = nil
	}

	// Store and AddRef the channel manager (COM contract: if you store it, AddRef it)
	obj.channelManager = (*IWTSVirtualChannelManager)(unsafe.Pointer(channelManager))
	obj.channelManager.AddRef()

	fmt.Printf("[RdpPlugin] Initialize: creating listener for '%s'\n", ChannelName)

	// CreateListener takes ANSI string (const char*) per IDL, NOT wide string.
	nameBytes := append([]byte(ChannelName), 0) // null-terminated ANSI
	var listener *IWTSListener

	// Pass IWTSListenerCallback* view pointer.
	cbPtr := obj.asListenerPtr()
	hr := obj.channelManager.CreateListener(&nameBytes[0], 0, cbPtr, &listener)
	runtime.KeepAlive(nameBytes) // prevent GC of backing array until syscall returns

	if !SUCCEEDED(hr) {
		fmt.Printf("[RdpPlugin] CreateListener failed: 0x%08X\n", uint32(hr))
		return uintptr(hr)
	}
	obj.listener = listener
	fmt.Printf("[RdpPlugin] Listener created successfully\n")
	return S_OK.Uintptr()
}

func pluginConnected(this uintptr) uintptr {
	fmt.Printf("[RdpPlugin] Connected\n")
	return S_OK.Uintptr()
}

func pluginDisconnected(this uintptr, disconnectCode uintptr) uintptr {
	fmt.Printf("[RdpPlugin] Disconnected (code=%d)\n", uint32(disconnectCode))
	return S_OK.Uintptr()
}

func pluginTerminated(this uintptr) uintptr {
	obj := fromPluginThis(this)
	fmt.Printf("[RdpPlugin] Terminated\n")

	// Flip immediately so OnNewChannelConnection rejects ASAP
	obj.terminated.Store(true)

	obj.mu.Lock()
	defer obj.mu.Unlock()

	// Release the listener we received from CreateListener
	if obj.listener != nil {
		obj.listener.Release()
		obj.listener = nil
	}

	// Release channelManager - the RDP client is done with us
	if obj.channelManager != nil {
		obj.channelManager.Release()
		obj.channelManager = nil
	}

	// DO NOT post WM_QUIT here; decLock() will do it when lock count hits 0.
	// Posting here could exit while channel callbacks still hold references.
	return S_OK.Uintptr()
}

// IWTSListenerCallback::OnNewChannelConnection(IWTSVirtualChannel*, BSTR, BOOL*, IWTSVirtualChannelCallback**)
func pluginOnNewChannelConnection(this, pChannel, data, pbAccept, ppCallback uintptr) uintptr {
	obj := fromListenerThis(this)

	if pbAccept == 0 || ppCallback == 0 {
		return E_POINTER.Uintptr()
	}

	// Early reject if terminated (fast path, no lock)
	if obj.terminated.Load() {
		*(*int32)(unsafe.Pointer(pbAccept)) = 0 // FALSE
		*(*uintptr)(unsafe.Pointer(ppCallback)) = 0
		fmt.Printf("[RdpPlugin] OnNewChannelConnection rejected (terminated)\n")
		return S_OK.Uintptr()
	}

	channelID := atomic.AddInt32(&gNextChannelID, 1)
	fmt.Printf("[RdpPlugin] OnNewChannelConnection: channelId=%d\n", channelID)

	ch := (*IWTSVirtualChannel)(unsafe.Pointer(pChannel))
	cb := newChannelCallback(ch, channelID)

	// Store callback under lock, with terminated re-check to avoid storing after final release
	obj.mu.Lock()
	if obj.terminated.Load() {
		obj.mu.Unlock()
		// Undo: release the callback we just created
		channelCbRelease(uintptr(cb.asCallbackPtr()))
		*(*int32)(unsafe.Pointer(pbAccept)) = 0
		*(*uintptr)(unsafe.Pointer(ppCallback)) = 0
		fmt.Printf("[RdpPlugin] OnNewChannelConnection rejected (terminated, under lock)\n")
		return S_OK.Uintptr()
	}
	obj.channelCallbacks[channelID] = cb
	obj.mu.Unlock()

	// Accept and return callback
	*(*int32)(unsafe.Pointer(pbAccept)) = 1 // TRUE
	*(*uintptr)(unsafe.Pointer(ppCallback)) = uintptr(cb.asCallbackPtr())
	channelCbAddRef(uintptr(cb.asCallbackPtr())) // caller owns a ref

	fmt.Printf("[RdpPlugin] Channel %d accepted\n", channelID)
	_ = data // unused
	return S_OK.Uintptr()
}

// Global singleton vtable for channel callbacks.
var gIWTSVirtualChannelCallbackVtbl = IWTSVirtualChannelCallbackVtbl{
	QueryInterface: syscall.NewCallback(channelCbQueryInterface),
	AddRef:         syscall.NewCallback(channelCbAddRef),
	Release:        syscall.NewCallback(channelCbRelease),
	OnDataReceived: syscall.NewCallback(channelCbOnDataReceived),
	OnClose:        syscall.NewCallback(channelCbOnClose),
}

type ChannelCallback struct {
	// COM view - MUST be first and stable for COM to work
	cbView channelCbView

	refCount  int32
	mu        sync.Mutex // guards channel access between OnDataReceived and OnClose
	channel   *IWTSVirtualChannel
	channelID int32
	closed    atomic.Bool // set on OnClose to avoid races with OnDataReceived
}

type channelCbView struct {
	Vtbl *IWTSVirtualChannelCallbackVtbl
	Obj  *ChannelCallback
}

func (c *ChannelCallback) asCallbackPtr() unsafe.Pointer {
	return unsafe.Pointer(&c.cbView)
}

func fromCbThis(this uintptr) *ChannelCallback {
	return (*channelCbView)(unsafe.Pointer(this)).Obj
}

func newChannelCallback(ch *IWTSVirtualChannel, channelID int32) *ChannelCallback {
	// AddRef the channel - we're keeping a reference to it
	ch.AddRef()

	cb := &ChannelCallback{
		refCount:  1,
		channel:   ch,
		channelID: channelID,
	}

	// Initialize the embedded COM view with back-pointer and global vtable
	cb.cbView.Vtbl = &gIWTSVirtualChannelCallbackVtbl
	cb.cbView.Obj = cb

	incLock()
	fmt.Printf("[Channel-%d] RdpChannelCallback created\n", channelID)
	return cb
}

func channelCbQueryInterface(this, riid, ppv uintptr) uintptr {
	if ppv == 0 {
		return E_POINTER.Uintptr()
	}
	*(*uintptr)(unsafe.Pointer(ppv)) = 0

	id := (*windows.GUID)(unsafe.Pointer(riid))
	if guidEqual(*id, IID_IUnknown) || guidEqual(*id, IID_IWTSVirtualChannelCallback) {
		*(*uintptr)(unsafe.Pointer(ppv)) = this
		channelCbAddRef(this)
		return S_OK.Uintptr()
	}
	return E_NOINTERFACE.Uintptr()
}

func channelCbAddRef(this uintptr) uintptr {
	obj := fromCbThis(this)
	n := atomic.AddInt32(&obj.refCount, 1)
	return uintptr(uint32(n))
}

func channelCbRelease(this uintptr) uintptr {
	obj := fromCbThis(this)
	n := atomic.AddInt32(&obj.refCount, -1)
	if n == 0 {
		decLock()
	}
	return uintptr(uint32(n))
}

// OnDataReceived(ULONG cbSize, BYTE* pBuffer)
func channelCbOnDataReceived(this, cbSize, pBuffer uintptr) uintptr {
	obj := fromCbThis(this)

	// Early out if already closed
	if obj.closed.Load() {
		return S_OK.Uintptr()
	}

	n := int(cbSize)
	fmt.Printf("[Channel-%d] OnDataReceived: %d bytes\n", obj.channelID, n)
	if n > 0 && pBuffer != 0 {
		// NOTE: pBuffer memory is owned by the RDP client and only valid for this call.
		// For async processing, deep-copy first. Echo is synchronous, so zero-copy is safe.
		buf := unsafe.Slice((*byte)(unsafe.Pointer(pBuffer)), n)

		// Grab channel under lock to avoid race with OnClose setting it to nil
		obj.mu.Lock()
		ch := obj.channel
		obj.mu.Unlock()

		// Double-check after lock in case OnClose ran concurrently
		if ch == nil || obj.closed.Load() {
			return S_OK.Uintptr()
		}

		// Simple echo back
		hr := ch.Write(buf)
		if SUCCEEDED(hr) {
			fmt.Printf("[Channel-%d] Echo sent: %d bytes\n", obj.channelID, n)
		} else {
			fmt.Printf("[Channel-%d] Write failed: 0x%08X\n", obj.channelID, uint32(hr))
		}
	}
	return S_OK.Uintptr()
}

func channelCbOnClose(this uintptr) uintptr {
	obj := fromCbThis(this)
	fmt.Printf("[Channel-%d] OnClose\n", obj.channelID)

	// Mark as closed to prevent OnDataReceived from racing
	obj.closed.Store(true)

	// Release the channel we AddRef'd in newChannelCallback (under lock)
	obj.mu.Lock()
	ch := obj.channel
	obj.channel = nil
	obj.mu.Unlock()

	if ch != nil {
		ch.Release()
	}

	// Remove from plugin's map to allow GC after COM releases.
	// Use local snapshot to avoid race with gPlugin being set to nil.
	p := gPlugin
	if p != nil {
		p.mu.Lock()
		delete(p.channelCallbacks, obj.channelID)
		p.mu.Unlock()
	}
	return S_OK.Uintptr()
}
