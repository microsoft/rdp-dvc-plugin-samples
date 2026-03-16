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
// IUnknown - COM base interface
// -----------------------------------------------------------------------------------------------

// IUnknown IID: {00000000-0000-0000-C000-000000000046}
var IID_IUnknown = windows.GUID{
	Data1: 0x00000000, Data2: 0x0000, Data3: 0x0000,
	Data4: [8]byte{0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46},
}

// IClassFactory IID: {00000001-0000-0000-C000-000000000046}
var IID_IClassFactory = windows.GUID{
	Data1: 0x00000001, Data2: 0x0000, Data3: 0x0000,
	Data4: [8]byte{0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46},
}

// IUnknownVtbl is the COM base vtable.
type IUnknownVtbl struct {
	QueryInterface uintptr // func(this, riid, ppv uintptr) HRESULT
	AddRef         uintptr // func(this uintptr) ULONG
	Release        uintptr // func(this uintptr) ULONG
}

// IUnknown wraps a COM IUnknown pointer for calling QueryInterface/AddRef/Release.
// This matches the COM object layout: first field is a pointer to the vtable.
type IUnknown struct {
	Vtbl *IUnknownVtbl
}

func (u *IUnknown) QueryInterface(riid *windows.GUID, ppv *unsafe.Pointer) HRESULT {
	r1, _, _ := syscall.SyscallN(
		u.Vtbl.QueryInterface,
		uintptr(unsafe.Pointer(u)),
		uintptr(unsafe.Pointer(riid)),
		uintptr(unsafe.Pointer(ppv)),
	)
	return hrFromCall(r1)
}

func (u *IUnknown) AddRef() uint32 {
	r1, _, _ := syscall.SyscallN(u.Vtbl.AddRef, uintptr(unsafe.Pointer(u)))
	return uint32(r1)
}

func (u *IUnknown) Release() uint32 {
	r1, _, _ := syscall.SyscallN(u.Vtbl.Release, uintptr(unsafe.Pointer(u)))
	return uint32(r1)
}

// cast is a helper to cast COM pointers with less unsafe.Pointer spellcasting.
func cast[T any](p unsafe.Pointer) *T { return (*T)(p) }

// releaseIfNotNil releases a COM object if the pointer is non-nil.
// Assumes p points to a COM interface whose first three vtable slots are IUnknown.
func releaseIfNotNil(p unsafe.Pointer) {
	if p != nil {
		cast[IUnknown](p).Release()
	}
}
