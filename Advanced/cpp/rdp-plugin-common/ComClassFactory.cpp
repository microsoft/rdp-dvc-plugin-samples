// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "ComClassFactory.h"

#include <combaseapi.h>   // CoTaskMemFree, StringFromIID (also in objbase.h transitively)
#include <cstdio>         // vsnprintf_s
#include <cstring>        // strlen
#include <windows.h>      // WideCharToMultiByte, Interlocked*

namespace
{
    /// Helper: format an IID into ASCII for logs.
    ///
    /// StringFromIID allocates with CoTaskMemAlloc; you must free with CoTaskMemFree.
    /// Docs:
    /// - StringFromIID:
    ///   https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-stringfromiid
    /// - CoTaskMemFree:
    ///   https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-cotaskmemfree
    /// - WideCharToMultiByte:
    ///   https://learn.microsoft.com/windows/win32/api/stringapiset/nf-stringapiset-widechartomultibyte
    inline void IidToAnsi(REFIID riid, char* outBuf, size_t outBufSize)
    {
        if (!outBuf || outBufSize == 0)
            return;

        outBuf[0] = '\0';

        LPOLESTR wide = nullptr;
        if (FAILED(StringFromIID(riid, &wide)) || !wide)
            return;

        WideCharToMultiByte(CP_ACP, 0, wide, -1, outBuf, (int)outBufSize, nullptr, nullptr);
        CoTaskMemFree(wide);
    }
}

ComClassFactory::ComClassFactory(std::function<HRESULT(REFIID, void**)> createFunc,
                                 LogFunction logFunc,
                                 LockCallback incrementLock,
                                 LockCallback decrementLock) noexcept
    : m_refCount(1),
      m_createFunc(std::move(createFunc)),
      m_log(std::move(logFunc)),
      m_incrementLock(std::move(incrementLock)),
      m_decrementLock(std::move(decrementLock))
{
    // COM constructors should not throw.
    // If logger is absent, we become a silent factory.
    if (!m_log)
        m_log = [](const char*) {};

    Logf("[ComClassFactory] Constructor\n");

    // Optional: hold a module lock while the factory exists.
    // For in-proc servers this helps prevent unload while COM has a live class factory.
    if (m_incrementLock)
    {
        m_incrementLock();
        Logf("[ComClassFactory] Module lock incremented (factory lifetime)\n");
    }
}

ComClassFactory::~ComClassFactory()
{
    Logf("[ComClassFactory] Destructor\n");

    if (m_decrementLock)
    {
        m_decrementLock();
        Logf("[ComClassFactory] Module lock decremented (factory lifetime)\n");
    }
}

void ComClassFactory::Logf(const char* format, ...) noexcept
{
    if (!m_log || !format)
        return;

    char buffer[1024]{};

    va_list args;
    va_start(args, format);

    // vsnprintf_s guarantees NUL-termination and supports _TRUNCATE.
    // Docs:
    // https://learn.microsoft.com/cpp/c-runtime-library/reference/vsnprintf-s-vsnprintf-s-l-vsnwprintf-s-vsnwprintf-s-l?view=msvc-170
    vsnprintf_s(buffer, _countof(buffer), _TRUNCATE, format, args);

    va_end(args);

    m_log(buffer);
}

HRESULT ComClassFactory::QueryInterface(REFIID riid, void** ppvObject)
{
    // COM rule: must validate output pointer. Docs:
    // https://learn.microsoft.com/windows/win32/com/iunknown#queryinterface
    if (!ppvObject)
        return E_POINTER;

    *ppvObject = nullptr;

    char iidBuf[128];
    IidToAnsi(riid, iidBuf, sizeof(iidBuf));
    Logf("[ComClassFactory] QueryInterface riid=%s\n", iidBuf);

    if (riid == IID_IUnknown || riid == IID_IClassFactory)
    {
        *ppvObject = static_cast<IClassFactory*>(this);
        AddRef();
        return S_OK;
    }

    return E_NOINTERFACE;
}

ULONG ComClassFactory::AddRef()
{
    // InterlockedIncrement returns the incremented value.
    // Docs:
    // https://learn.microsoft.com/windows/win32/api/winnt/nf-winnt-interlockedincrement
    const ULONG count = static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    Logf("[ComClassFactory] AddRef -> %lu\n", count);
    return count;
}

ULONG ComClassFactory::Release()
{
    const ULONG count = static_cast<ULONG>(InterlockedDecrement(&m_refCount));
    Logf("[ComClassFactory] Release -> %lu\n", count);

    if (count == 0)
    {
        // IMPORTANT: do not touch members after delete this.
        delete this;
    }

    return count;
}

HRESULT ComClassFactory::CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject)
{
    if (!ppvObject)
        return E_POINTER;

    *ppvObject = nullptr;

    // Defensive check: GUID_NULL is never a valid interface to request.
    // Docs:
    // https://learn.microsoft.com/windows/win32/api/guiddef/ns-guiddef-guid
    if (riid == GUID_NULL)
    {
        Logf("[ComClassFactory] CreateInstance riid=GUID_NULL -> E_NOINTERFACE\n");
        return E_NOINTERFACE;
    }

    char iidBuf[128];
    IidToAnsi(riid, iidBuf, sizeof(iidBuf));
    Logf("[ComClassFactory] CreateInstance riid=%s\n", iidBuf);

    // COM aggregation rule:
    // - If pUnkOuter != nullptr, aggregation is requested.
    // - Then, the only legal riid is IID_IUnknown.
    // - If you don't support aggregation, return CLASS_E_NOAGGREGATION.
    // Docs:
    // https://learn.microsoft.com/windows/win32/com/aggregation
    if (pUnkOuter != nullptr)
    {
        Logf("[ComClassFactory] Aggregation requested (pUnkOuter != nullptr) -> not supported\n");
        return CLASS_E_NOAGGREGATION;
    }

    if (!m_createFunc)
    {
        Logf("[ComClassFactory] No create callback installed\n");
        return E_UNEXPECTED;
    }

    // Delegate creation to the supplied callback.
    // The callback should:
    //  1. Create the COM object instance
    //  2. Call QueryInterface(riid, ppvObject) on it to get the requested interface
    //  3. Return S_OK and set *ppvObject for success
    //  4. Return a failure HRESULT and leave *ppvObject null for failure
    // This ensures QI-based interface retrieval rather than type reflection.
    const HRESULT hr = m_createFunc(riid, ppvObject);
    Logf("[ComClassFactory] CreateInstance hr=0x%08X\n", (unsigned)hr);

    return hr;
}

HRESULT ComClassFactory::LockServer(BOOL fLock)
{
    // LockServer is used by COM to tell the server to keep itself loaded.
    // Many local servers ignore it; in-proc servers usually map this to DllAddRef/DllRelease.
    // Docs:
    // https://learn.microsoft.com/windows/win32/api/unknwn/nf-unknwn-iclassfactory-lockserver
    Logf("[ComClassFactory] LockServer fLock=%s\n", fLock ? "TRUE" : "FALSE");

    if (fLock)
    {
        if (m_incrementLock)
        {
            m_incrementLock();
            Logf("[ComClassFactory] LockServer -> lock increment\n");
        }
    }
    else
    {
        if (m_decrementLock)
        {
            m_decrementLock();
            Logf("[ComClassFactory] LockServer -> lock decrement\n");
        }
    }

    return S_OK;
}
