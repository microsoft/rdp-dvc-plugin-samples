// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//go:build windows

package main

import "golang.org/x/sys/windows"

// -----------------------------------------------------------------------------------------------
// COM base types and utilities
// -----------------------------------------------------------------------------------------------

// HRESULT is a signed 32-bit COM result code (matches Windows ABI).
type HRESULT int32

// hresultFromHandle converts a windows.Handle HRESULT to signed int32.
// Done at runtime to avoid compile-time overflow for negative HRESULTs.
func hresultFromHandle(h windows.Handle) HRESULT { return HRESULT(int32(h)) }

// COM HRESULT values derived from windows package.
var (
	S_OK                  = hresultFromHandle(windows.S_OK)
	E_NOINTERFACE         = hresultFromHandle(windows.E_NOINTERFACE)
	E_POINTER             = hresultFromHandle(windows.E_POINTER)
	CLASS_E_NOAGGREGATION = hresultFromHandle(windows.CLASS_E_NOAGGREGATION)
)

// SUCCEEDED returns true if the HRESULT indicates success.
func SUCCEEDED(hr HRESULT) bool { return hr >= 0 }

// FAILED returns true if the HRESULT indicates failure.
func FAILED(hr HRESULT) bool { return hr < 0 }

// Uintptr converts HRESULT to uintptr for COM callback returns.
func (hr HRESULT) Uintptr() uintptr { return uintptr(uint32(hr)) }

// hrFromCall extracts an HRESULT from a syscall return value.
func hrFromCall(r1 uintptr) HRESULT { return HRESULT(int32(uint32(r1))) }

// BSTR is an opaque wide-string pointer passed by the RDP client.
// Do NOT call SysFreeString - the RDP client owns the memory.
type BSTR = *uint16

// guidEqual compares two GUIDs for equality.
func guidEqual(a, b windows.GUID) bool { return a == b }
