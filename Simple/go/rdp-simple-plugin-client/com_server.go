// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//go:build windows

package main

import (
	"fmt"
	"sync/atomic"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
)

const (
	REGCLS_MULTIPLEUSE = 0x1
	REGCLS_SUSPENDED   = 0x4

	WM_QUIT = 0x0012
)

var (
	modOle32               = windows.NewLazySystemDLL("ole32.dll")
	pCoRegisterClassObject = modOle32.NewProc("CoRegisterClassObject")
	pCoRevokeClassObject   = modOle32.NewProc("CoRevokeClassObject")
	pCoResumeClassObjects  = modOle32.NewProc("CoResumeClassObjects")

	modUser32           = windows.NewLazySystemDLL("user32.dll")
	pGetMessageW        = modUser32.NewProc("GetMessageW")
	pTranslateMessage   = modUser32.NewProc("TranslateMessage")
	pDispatchMessageW   = modUser32.NewProc("DispatchMessageW")
	pPostThreadMessageW = modUser32.NewProc("PostThreadMessageW")
	pPeekMessageW       = modUser32.NewProc("PeekMessageW")
)

const PM_NOREMOVE = 0x0000

// -----------------------------------------------------------------------------------------------
// Server lock count - controls when the COM server shuts down
// -----------------------------------------------------------------------------------------------

var (
	gLockCount           int32
	gServerTID           uint32      // set by main() once
	gQuitPosted          atomic.Bool // ensures we post WM_QUIT only once
	gLockUnderflowLogged atomic.Bool // log underflow only once
)

func incLock() { atomic.AddInt32(&gLockCount, 1) }

// decLock decrements lock count; when it hits 0, posts WM_QUIT to shut down the server.
func decLock() {
	n := atomic.AddInt32(&gLockCount, -1)
	if n < 0 {
		// Bug: mismatched inc/dec. Clamp to 0 so quit logic isn't poisoned.
		if gLockUnderflowLogged.CompareAndSwap(false, true) {
			fmt.Printf("[Lock] underflow detected - mismatched inc/dec\n")
		}
		atomic.StoreInt32(&gLockCount, 0)
		return
	}
	if n == 0 && gServerTID != 0 && gQuitPosted.CompareAndSwap(false, true) {
		postQuitToThread(gServerTID)
	}
}

type MSG struct {
	Hwnd     uintptr
	Message  uint32
	WParam   uintptr
	LParam   uintptr
	Time     uint32
	Pt       struct{ X, Y int32 }
	LPrivate uint32
}

func messageLoop() {
	var msg MSG
	for {
		r1, _, _ := pGetMessageW.Call(uintptr(unsafe.Pointer(&msg)), 0, 0, 0)
		switch int32(r1) {
		case -1:
			fmt.Printf("[Program] GetMessageW failed: %v\n", windows.GetLastError())
			return
		case 0:
			return // WM_QUIT
		default:
			_, _, _ = pTranslateMessage.Call(uintptr(unsafe.Pointer(&msg)))
			_, _, _ = pDispatchMessageW.Call(uintptr(unsafe.Pointer(&msg)))
		}
	}
}

func postQuitToThread(tid uint32) {
	r1, _, err := pPostThreadMessageW.Call(uintptr(tid), WM_QUIT, 0, 0)
	if r1 == 0 {
		// err is often syscall.Errno(0) here; GetLastError is more reliable.
		if err == syscall.Errno(0) {
			err = windows.GetLastError()
		}
		fmt.Printf("[Program] PostThreadMessageW(WM_QUIT) failed tid=%d: %v\n", tid, err)
	}
}

// ensureMessageQueue creates a message queue for the calling thread if it doesn't exist.
// PostThreadMessageW only works if the target thread has a message queue.
func ensureMessageQueue() {
	var msg MSG
	_, _, _ = pPeekMessageW.Call(uintptr(unsafe.Pointer(&msg)), 0, 0, 0, PM_NOREMOVE)
}

// --- IClassFactory implementation (manual vtable) ---

type IClassFactoryVtbl struct {
	QueryInterface uintptr // func(this, riid, ppv uintptr) HRESULT
	AddRef         uintptr // func(this uintptr) ULONG
	Release        uintptr // func(this uintptr) ULONG
	CreateInstance uintptr // func(this, pUnkOuter, riid, ppv uintptr) HRESULT
	LockServer     uintptr // func(this, fLock uintptr) HRESULT
}

type ClassFactory struct {
	Vtbl     *IClassFactoryVtbl
	refCount int32
}

// gClassFactoryVtbl is a global singleton vtable to avoid per-instance allocations
// and ensure the vtable outlives any COM reference.
var gClassFactoryVtbl = IClassFactoryVtbl{
	QueryInterface: syscall.NewCallback(cfQueryInterface),
	AddRef:         syscall.NewCallback(cfAddRef),
	Release:        syscall.NewCallback(cfRelease),
	CreateInstance: syscall.NewCallback(cfCreateInstance),
	LockServer:     syscall.NewCallback(cfLockServer),
}

func newClassFactory() *ClassFactory {
	cf := &ClassFactory{refCount: 1}
	cf.Vtbl = &gClassFactoryVtbl
	incLock()
	return cf
}

func cfQueryInterface(this, riid, ppv uintptr) uintptr {
	if ppv == 0 {
		return E_POINTER.Uintptr()
	}
	*(*uintptr)(unsafe.Pointer(ppv)) = 0

	id := (*windows.GUID)(unsafe.Pointer(riid))
	if guidEqual(*id, IID_IUnknown) || guidEqual(*id, IID_IClassFactory) {
		*(*uintptr)(unsafe.Pointer(ppv)) = this
		cfAddRef(this)
		return S_OK.Uintptr()
	}
	return E_NOINTERFACE.Uintptr()
}

func cfAddRef(this uintptr) uintptr {
	cf := (*ClassFactory)(unsafe.Pointer(this))
	n := atomic.AddInt32(&cf.refCount, 1)
	return uintptr(uint32(n))
}

func cfRelease(this uintptr) uintptr {
	cf := (*ClassFactory)(unsafe.Pointer(this))
	n := atomic.AddInt32(&cf.refCount, -1)
	if n == 0 {
		decLock()
	}
	return uintptr(uint32(n))
}

func cfCreateInstance(this, pUnkOuter, riid, ppv uintptr) uintptr {
	if ppv == 0 {
		return E_POINTER.Uintptr()
	}
	*(*uintptr)(unsafe.Pointer(ppv)) = 0
	if pUnkOuter != 0 {
		return CLASS_E_NOAGGREGATION.Uintptr()
	}

	id := (*windows.GUID)(unsafe.Pointer(riid))
	fmt.Printf("[ClassFactory] CreateInstance riid={%08X-%04X-%04X-%02X%02X-%02X%02X%02X%02X%02X%02X}\n",
		id.Data1, id.Data2, id.Data3,
		id.Data4[0], id.Data4[1], id.Data4[2], id.Data4[3],
		id.Data4[4], id.Data4[5], id.Data4[6], id.Data4[7])

	plugin := newRdpPlugin()
	hr := pluginQueryInterface(uintptr(plugin.asPluginPtr()), riid, ppv)
	pluginRelease(uintptr(plugin.asPluginPtr())) // balance initial ref; QI AddRef owns returned pointer

	fmt.Printf("[ClassFactory] CreateInstance hr=0x%08X ppv=0x%X\n", uint32(hr), *(*uintptr)(unsafe.Pointer(ppv)))
	return hr
}

func cfLockServer(this uintptr, fLock uintptr) uintptr {
	if fLock != 0 {
		incLock()
	} else {
		decLock()
	}
	return S_OK.Uintptr()
}

// installCtrlCHandler sets up Ctrl+C to post WM_QUIT to the message loop
func installCtrlCHandler(mainTID uint32) {
	// Store the thread ID in a package-level variable for the handler
	ctrlHandlerTID = mainTID

	// Use SetConsoleCtrlHandler for reliable Ctrl+C handling on Windows
	pSetConsoleCtrlHandler := windows.NewLazySystemDLL("kernel32.dll").NewProc("SetConsoleCtrlHandler")
	cb := syscall.NewCallback(ctrlHandler)
	r1, _, _ := pSetConsoleCtrlHandler.Call(cb, 1) // 1 = add handler
	if r1 == 0 {
		fmt.Printf("[Program] SetConsoleCtrlHandler failed: %v\n", windows.GetLastError())
	}
}

var ctrlHandlerTID uint32

func ctrlHandler(ctrlType uint32) uintptr {
	const CTRL_C_EVENT = 0
	const CTRL_BREAK_EVENT = 1
	const CTRL_CLOSE_EVENT = 2

	if ctrlType == CTRL_C_EVENT || ctrlType == CTRL_BREAK_EVENT || ctrlType == CTRL_CLOSE_EVENT {
		fmt.Printf("[Program] Ctrl+C -> WM_QUIT\n")
		postQuitToThread(ctrlHandlerTID)
		return 1 // handled
	}
	return 0 // not handled
}
