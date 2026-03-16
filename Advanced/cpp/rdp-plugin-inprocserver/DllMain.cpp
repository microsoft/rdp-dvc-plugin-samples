// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <windows.h>
#include <debugapi.h>
#include <crtdbg.h>
#include <objbase.h>         // StringFromIID, CoTaskMemFree
#include <time.h>
#include <new>               // std::nothrow

#include <tsvirtualchannels.h>

#include "../rdp-plugin-common/ComClassFactory.h"
#include "../rdp-plugin-common/RdpPlugin.h"
#include "../rdp-plugin-common/RegistryHelper.h"
#include "../rdp-plugin-common/Logging.h"
#include "../rdp-plugin-common/ServerLifetime.h"

// C++/WinRT helpers (com_ptr, winrt::make, winrt::init_apartment)
#include <winrt/base.h>

using winrt::com_ptr;

// --------------------------------------------------------------------------------------
// Identity
// --------------------------------------------------------------------------------------
//
// CLSID for the RDP plugin - must match your COM registration and/or whatever the RDP client expects.
//
// CLSID registry layout / COM activation overview:
//   https://learn.microsoft.com/windows/win32/com/clsid-key-hklm
//
// NOTE: Prefer using __uuidof(SomeClassOrInterface) when possible, but for CLSIDs that
// don’t exist as a declared type in this TU, a literal is fine.
//
static const CLSID CLSID_RdpPlugin =
{ 0xD8B80669, 0xC06A, 0x4BD1, { 0x9C, 0xB1, 0x3B, 0x71, 0x68, 0xC9, 0xE3, 0xA3 } };

// Plugin-local log callback used by RdpPlugin implementation.
static void InprocLog(const char* message)
{
    Logging::Log(LogDestination::Debugger, "%s", message);
}

// --------------------------------------------------------------------------------------
// CRT “invalid parameter” suppression
// --------------------------------------------------------------------------------------
//
// In debug builds, the CRT can trigger invalid-parameter handlers when you pass unexpected
// inputs to *_s functions (often from logging / formatting across module boundaries).
// Docs: https://learn.microsoft.com/cpp/c-runtime-library/reference/set-invalid-parameter-handler
//
static void InvalidParameterHandler(const wchar_t*, const wchar_t*, const wchar_t*, unsigned int, uintptr_t)
{
    // Intentionally ignore.
}

// --------------------------------------------------------------------------------------
// Optional: module metadata logging (PE header timestamp + architecture)
// --------------------------------------------------------------------------------------
//
// PE format structures:
//   https://learn.microsoft.com/windows/win32/debug/pe-format
//
// IMPORTANT: This function must never crash. It’s diagnostic.
// We validate signatures before reading fields.
//
static void LogModuleInfo(HMODULE hModule)
{
    if (!hModule)
        return;

    auto* dos = reinterpret_cast<PIMAGE_DOS_HEADER>(hModule);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE)
    {
        Logging::Log(LogDestination::Debugger, "[InprocServer] Module: invalid DOS header\n");
        return;
    }

    auto* nt = reinterpret_cast<PIMAGE_NT_HEADERS>(
        reinterpret_cast<BYTE*>(hModule) + dos->e_lfanew);

    if (nt->Signature != IMAGE_NT_SIGNATURE)
    {
        Logging::Log(LogDestination::Debugger, "[InprocServer] Module: invalid NT header\n");
        return;
    }

    const DWORD timestamp = nt->FileHeader.TimeDateStamp;
    const WORD machine = nt->FileHeader.Machine;

    const char* arch = "Unknown";
    switch (machine)
    {
        case IMAGE_FILE_MACHINE_I386:  arch = "x86"; break;
        case IMAGE_FILE_MACHINE_AMD64: arch = "x64"; break;
        case IMAGE_FILE_MACHINE_ARM64: arch = "ARM64"; break;
        case IMAGE_FILE_MACHINE_ARMNT: arch = "ARM32"; break;
    }

    time_t buildTime = static_cast<time_t>(timestamp);
    struct tm timeInfo{};
    localtime_s(&timeInfo, &buildTime);

    char timeStr[64]{};
    strftime(timeStr, sizeof(timeStr), "%Y-%m-%d %H:%M:%S", &timeInfo);

    Logging::Log(LogDestination::Debugger,
        "[InprocServer] Module: Architecture=%s, Built=%s (timestamp=0x%08X)\n",
        arch, timeStr, timestamp);
}

// --------------------------------------------------------------------------------------
// DLL lifetime / unload coordination
// --------------------------------------------------------------------------------------
//
// Standard COM servers use ServerLifetime to answer DllCanUnloadNow.
// Docs:
//   - DllCanUnloadNow: https://learn.microsoft.com/windows/win32/api/unknwn/nf-unknwn-dllcanunloadnow
//   - Reference counting pattern: https://learn.microsoft.com/windows/win32/com/the-com-library
//
static ServerLifetime g_serverLifetime;

// One-time init guard. We initialize on first DllGetClassObject call (outside loader lock).
static volatile LONG g_initialized = 0;

// Store HMODULE for diagnostics.
static HMODULE g_hModule = nullptr;

// --------------------------------------------------------------------------------------
// DllMain
// --------------------------------------------------------------------------------------
//
// Keep minimal. You’re under the loader lock.
// Docs: https://learn.microsoft.com/windows/win32/dlls/dllmain
//
BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID /*lpReserved*/)
{
    switch (reason)
    {
    case DLL_PROCESS_ATTACH:
        g_hModule = hModule;
        OutputDebugStringA("[InprocServer] Process attach\n");

        // Avoid thread attach/detach notifications.
        // Docs: https://learn.microsoft.com/windows/win32/api/libloaderapi/nf-libloaderapi-disablethreadlibrarycalls
        DisableThreadLibraryCalls(hModule);
        break;

    case DLL_PROCESS_DETACH:
        OutputDebugStringA("[InprocServer] Process detach\n");
        break;
    }
    return TRUE;
}

// --------------------------------------------------------------------------------------
// Plugin creation
// --------------------------------------------------------------------------------------
//
// Creates the COM object implementing IWTSPlugin.
// IWTSPlugin docs:
//   https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsplugin
//
static HRESULT RdpPlugin_CreateInstance(_Outptr_ IWTSPlugin** ppPlugin)
{
    const DWORD tid = GetCurrentThreadId();
    Logging::Log(LogDestination::Debugger,
        "[RdpPluginInproc][TID:%lu] RdpPlugin_CreateInstance\n", tid);

    if (!ppPlugin)
        return E_POINTER;

    *ppPlugin = nullptr;

    // Ensure apartment is initialized for C++/WinRT usage.
    // init_apartment is safe to call multiple times on the same thread.
    // Docs: https://learn.microsoft.com/windows/uwp/cpp-ref-for-winrt/winrt-init-apartment
    winrt::init_apartment(winrt::apartment_type::multi_threaded);

    // winrt::make constructs a COM object implementing the projected interfaces.
    // Docs: https://learn.microsoft.com/windows/uwp/cpp-ref-for-winrt/winrt-make
    auto plugin = winrt::make<RdpPlugin>(
        InprocLog,
        "[RdpPluginInproc]",
        []() { g_serverLifetime.AddLock(); },
        []() { g_serverLifetime.ReleaseLock(); });

    // winrt::make generally throws on failure; if exceptions are disabled, defensive check is ok.
    if (!plugin)
        return E_OUTOFMEMORY;

    plugin.as<IWTSPlugin>().copy_to(ppPlugin);

    Logging::Log(LogDestination::Debugger,
        "[RdpPluginInproc][TID:%lu] Plugin created at 0x%p\n", tid, *ppPlugin);

    return S_OK;
}

// --------------------------------------------------------------------------------------
// DllGetClassObject
// --------------------------------------------------------------------------------------
//
// Standard COM entry point for retrieving an IClassFactory for a CLSID.
// Docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-dllgetclassobject
//
STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv)
{
    // One-time initialization (outside loader lock).
    if (InterlockedCompareExchange(&g_initialized, 1, 0) == 0)
    {
        _set_invalid_parameter_handler(InvalidParameterHandler);

#ifdef _DEBUG
        _CrtSetReportMode(_CRT_ASSERT, 0);
        _CrtSetReportMode(_CRT_ERROR, 0);
        _CrtSetReportMode(_CRT_WARN, 0);
#endif

        if (g_hModule)
            LogModuleInfo(g_hModule);
    }

    const DWORD tid = GetCurrentThreadId();
    Logging::Log(LogDestination::Debugger, "[RdpPluginInproc][TID:%lu] DllGetClassObject\n", tid);

    if (!ppv)
        return E_INVALIDARG;

    *ppv = nullptr;

    // Only one CLSID supported by this DLL.
    if (rclsid != CLSID_RdpPlugin)
        return CLASS_E_CLASSNOTAVAILABLE;

    // Log requested interface IID for debugging.
    // StringFromIID docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-stringfromiid
    LPOLESTR guidStr = nullptr;
    if (SUCCEEDED(StringFromIID(riid, &guidStr)) && guidStr)
    {
        char guidBuf[128]{};
        WideCharToMultiByte(CP_ACP, 0, guidStr, -1, guidBuf, (int)sizeof(guidBuf), nullptr, nullptr);
        Logging::Log(LogDestination::Debugger, "[RdpPluginInproc][TID:%lu] riid=%s\n", tid, guidBuf);
        CoTaskMemFree(guidStr);
    }

    // Most COM clients ask for IClassFactory.
    // IClassFactory docs: https://learn.microsoft.com/windows/win32/api/unknwn/nn-unknwn-iclassfactory
    if (riid == IID_IClassFactory || riid == IID_IUnknown)
    {
        // Factory callback: create the plugin, then QI to the requested iid.
        auto createPlugin = [](REFIID iid, void** out) -> HRESULT
        {
            if (!out)
                return E_POINTER;

            *out = nullptr;

            com_ptr<IWTSPlugin> plugin;
            HRESULT hr = RdpPlugin_CreateInstance(plugin.put());
            if (FAILED(hr))
                return hr;

            return plugin->QueryInterface(iid, out);
        };

        // ComClassFactory must implement IClassFactory and IUnknown correctly,
        // including AddRef/Release and lock counting if you want accurate unload behavior.
        ComClassFactory* factory = new (std::nothrow) ComClassFactory(
            createPlugin,
            InprocLog,
            []() { g_serverLifetime.AddLock(); },
            []() { g_serverLifetime.ReleaseLock(); });

        if (!factory)
            return E_OUTOFMEMORY;

        // QI transfers the requested interface pointer to caller.
        HRESULT hr = factory->QueryInterface(riid, ppv);

        // Release our construction ref (the caller holds a ref if QI succeeded).
        factory->Release();

        return hr;
    }

   

    return E_NOINTERFACE;
}

// --------------------------------------------------------------------------------------
// DllCanUnloadNow
// --------------------------------------------------------------------------------------
//
// Used by COM to decide if it is safe to unload the DLL.
// Returning S_OK means “yes, you may unload”.
// Returning S_FALSE means “no, still in use”.
// Docs: https://learn.microsoft.com/windows/win32/api/unknwn/nf-unknwn-dllcanunloadnow
//
STDAPI DllCanUnloadNow()
{
    const HRESULT hr = g_serverLifetime.CanShutdown() ? S_OK : S_FALSE;
    Logging::Log(LogDestination::Debugger,
        "[RdpPluginInproc] DllCanUnloadNow: lockCount=%ld -> %s\n",
        g_serverLifetime.GetLockCount(), (hr == S_OK) ? "S_OK" : "S_FALSE");
    return hr;
}

// --------------------------------------------------------------------------------------
// Self-registration helpers
// --------------------------------------------------------------------------------------
//
// These are used by regsvr32.exe.
// Docs:
//   - DllRegisterServer / DllUnregisterServer: https://learn.microsoft.com/windows/win32/com/registering-servers
//
STDAPI DllRegisterServer()
{
    Logging::Log(LogDestination::Debugger, "[RdpPluginInproc] DllRegisterServer\n");

    // perUser=false => try HKLM first, fallback to HKCU (based on your helper).
    const bool success = RegistryHelper::RegisterAddInInprocServer(false);

    return success ? S_OK : E_FAIL;
}

STDAPI DllUnregisterServer()
{
    Logging::Log(LogDestination::Debugger, "[RdpPluginInproc] DllUnregisterServer\n");

    const bool success = RegistryHelper::UnregisterAddInInprocServer();

    return success ? S_OK : E_FAIL;
}
