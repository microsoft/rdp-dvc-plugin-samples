// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
#include <windows.h>     // IUnknown/IClassFactory, HRESULT, REFIID, etc.
#include <functional>
#include <cstdarg>

#include "Logging.h"

/// Log function type used by this component.
/// Contract: must be safe to call from arbitrary COM threads.
/// (If it writes to std::cout, it should internally synchronize.)
using LogFunction = std::function<void(const char*)>;

/// Lock callbacks used for server lifetime management.
/// In an in-proc server, LockServer usually maps to DllAddRef/DllRelease
/// to prevent the DLL from unloading while COM objects are alive.
/// Docs:
/// - IClassFactory::LockServer:
///   https://learn.microsoft.com/windows/win32/api/unknwn/nf-unknwn-iclassfactory-lockserver
using LockCallback = std::function<void()>;

/// <summary>
/// Minimal generic COM class factory.
///
/// Use cases:
///  - LocalServer: pass to CoRegisterClassObject so COM can activate your class. Docs:
///    https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
///
///  - InprocServer: can be returned by DllGetClassObject. Docs:
///    https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-dllgetclassobject
///
/// Interfaces:
///  - IClassFactory:
///    https://learn.microsoft.com/windows/win32/api/unknwn/nn-unknwn-iclassfactory
///  - IClassFactory::CreateInstance:
///    https://learn.microsoft.com/windows/win32/api/unknwn/nf-unknwn-iclassfactory-createinstance
///  - IUnknown (QI/AddRef/Release rules):
///    https://learn.microsoft.com/windows/win32/com/iunknown
/// </summary>
class ComClassFactory final : public IClassFactory
{
public:
    /// createFunc:
    ///  - must create an object that supports the requested interface (riid)
    ///  - must set *ppvObject on success (S_OK) and leave it null on failure
    ///
    /// logFunc:
    ///  - optional; if null, logging becomes a no-op
    ///
    /// incrementLock/decrementLock:
    ///  - optional; used by LockServer and also by factory lifetime (constructor/destructor)
    ///  - typically incrementLock = DllAddRef, decrementLock = DllRelease in an inproc server
    ComClassFactory(std::function<HRESULT(REFIID, void**)> createFunc,
                    LogFunction logFunc,
                    LockCallback incrementLock = nullptr,
                    LockCallback decrementLock = nullptr) noexcept;

    ~ComClassFactory();

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override;
    IFACEMETHODIMP_(ULONG) AddRef() override;
    IFACEMETHODIMP_(ULONG) Release() override;

    // IClassFactory
    IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override;
    IFACEMETHODIMP LockServer(BOOL fLock) override;

private:
    void Logf(const char* format, ...) noexcept;

    // Refcounting for COM objects is typically done with Interlocked* APIs.
    // Docs:
    // - InterlockedIncrement:
    //   https://learn.microsoft.com/windows/win32/api/winnt/nf-winnt-interlockedincrement
    volatile LONG m_refCount{ 1 };

    std::function<HRESULT(REFIID, void**)> m_createFunc;
    LogFunction m_log;
    LockCallback m_incrementLock;
    LockCallback m_decrementLock;
};
