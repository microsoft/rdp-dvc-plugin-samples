// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// rdp-plugin-loadlibrary-cpp
//
// This project implements an *in-process* RDP Dynamic Virtual Channel (DVC) plugin
// entry point that the RDP client loads via LoadLibrary.
//
// Key exports:
//   - VirtualChannelGetInstance: Called by the RDP client to obtain an IWTSPlugin
//     instance (two-phase pattern: query object count, then create objects).
//   - DllRegisterServer / DllUnregisterServer: Convenience hooks for regsvr32.
//
// References (MS Docs):
//   - DllMain best practices: https://learn.microsoft.com/windows/win32/dlls/dllmain
//   - DisableThreadLibraryCalls: https://learn.microsoft.com/windows/win32/api/libloaderapi/nf-libloaderapi-disablethreadlibrarycalls
//   - VirtualChannelGetInstance contract: https://learn.microsoft.com/windows/win32/termserv/virtualchannelgetinstance
//   - IWTSPlugin interface: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsplugin

#include <windows.h>

// C++/WinRT helpers
#include <cchannel.h>

// Debugging/logging helpers
#include <crtdbg.h>

// GUID formatting helpers
#include <objbase.h>

#include <time.h>

#include "../rdp-plugin-common/Logging.h"
#include "../rdp-plugin-common/RegistryHelper.h"
#include "../rdp-plugin-common/RdpPlugin.h"

// RDP Virtual Channel interfaces (IWTSPlugin, etc.)
#include <tsvirtualchannels.h>

using winrt::com_ptr;

// Callback passed into the common plugin implementation so it can log without
// depending on a specific executable (RDP client, test harness, etc.).
static void LoadLibLog(const char* message)
{
    Logging::Log(LogDestination::Debugger, "%s", message);
}

// Suppress CRT "invalid parameter" reports (they can be noisy when debug builds
// cross module boundaries and invoke *_s functions from multiple CRT instances).
// Docs: https://learn.microsoft.com/cpp/c-runtime-library/reference/set-invalid-parameter-handler
static void InvalidParameterHandler(const wchar_t*, const wchar_t*, const wchar_t*, unsigned int, uintptr_t)
{
    // Silently ignore - these are non-fatal warnings from sprintf_s in logging code
}

static void LogModuleInfo(HMODULE hModule)
{
    // NOTE: This is purely diagnostic. Keep it *read-only* and avoid allocations.
    // PE format structures: https://learn.microsoft.com/windows/win32/debug/pe-format

    auto* dosHeader = reinterpret_cast<PIMAGE_DOS_HEADER>(hModule);
    if (!dosHeader || dosHeader->e_magic != IMAGE_DOS_SIGNATURE)
    {
        Logging::Log(LogDestination::Debugger, "[DLL] Module info: invalid DOS header\n");
        return;
    }

    auto* ntHeaders = reinterpret_cast<PIMAGE_NT_HEADERS>(
        reinterpret_cast<BYTE*>(hModule) + dosHeader->e_lfanew);
    if (!ntHeaders || ntHeaders->Signature != IMAGE_NT_SIGNATURE)
    {
        Logging::Log(LogDestination::Debugger, "[DLL] Module info: invalid NT header\n");
        return;
    }

    DWORD timestamp = ntHeaders->FileHeader.TimeDateStamp;
    WORD machine = ntHeaders->FileHeader.Machine;

    const char* arch = "Unknown";
    switch (machine)
    {
        case IMAGE_FILE_MACHINE_I386:  arch = "x86"; break;
        case IMAGE_FILE_MACHINE_AMD64: arch = "x64"; break;
        case IMAGE_FILE_MACHINE_ARM64: arch = "ARM64"; break;
        case IMAGE_FILE_MACHINE_ARMNT: arch = "ARM32"; break;
    }

    time_t buildTime = (time_t)timestamp;
    struct tm timeInfo;
    localtime_s(&timeInfo, &buildTime);

    char timeStr[64];
    strftime(timeStr, sizeof(timeStr), "%Y-%m-%d %H:%M:%S", &timeInfo);

    Logging::Log(LogDestination::Debugger,
        "[DLL] Module: Architecture=%s, Built=%s (timestamp=0x%08X)\n",
        arch, timeStr, timestamp);
}

// DllMain should do the bare minimum. Avoid any work that could:
//   - take locks
//   - call into COM
//   - allocate memory
//   - call LoadLibrary / FreeLibrary
// See "General Best Practices" in the DllMain docs.
// https://learn.microsoft.com/windows/win32/dlls/dllmain
BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved)
{
    DWORD tid = GetCurrentThreadId();

    switch (ul_reason_for_call)
    {
    case DLL_PROCESS_ATTACH:
        // Install custom invalid parameter handler to suppress CRT warnings.
        _set_invalid_parameter_handler(InvalidParameterHandler);

        // Disable CRT debug reports for invalid parameters.
        // Docs: https://learn.microsoft.com/cpp/c-runtime-library/reference/crtsetreportmode
#ifdef _DEBUG
        _CrtSetReportMode(_CRT_ASSERT, 0);
        _CrtSetReportMode(_CRT_ERROR, 0);
        _CrtSetReportMode(_CRT_WARN, 0);
#endif

        Logging::Log(LogDestination::Debugger, "[DLL][TID:%lu] Process attach\n", tid);
        LogModuleInfo(hModule);

        // Performance: we don't care about per-thread callbacks in this DLL.
        // Docs: https://learn.microsoft.com/windows/win32/api/libloaderapi/nf-libloaderapi-disablethreadlibrarycalls
        DisableThreadLibraryCalls(hModule);
        break;

    case DLL_PROCESS_DETACH:
        Logging::Log(LogDestination::Debugger,
            "[DLL][TID:%lu] Process detach (lpReserved=0x%p)\n", tid, lpReserved);
        break;

    case DLL_THREAD_ATTACH:
        Logging::Log(LogDestination::Debugger, "[DLL][TID:%lu] Thread attach\n", tid);
        break;

    case DLL_THREAD_DETACH:
        Logging::Log(LogDestination::Debugger, "[DLL][TID:%lu] Thread detach\n", tid);
        break;
    }

    return TRUE;
}

// Factory function to create a single IWTSPlugin instance.
//
// The common implementation uses C++/WinRT (winrt::make) to build a COM object.
// COM lifetime and QI semantics follow IUnknown rules:
//   https://learn.microsoft.com/windows/win32/api/unknwn/nn-unknwn-iunknown
static HRESULT RdpPlugin_CreateInstance(_Outptr_ IWTSPlugin** ppPlugin)
{
    if (ppPlugin == nullptr)
    {
        return E_POINTER;
    }

    *ppPlugin = nullptr;

    // In the LoadLibrary path we don't do explicit DLL lock counting (unlike the
    // classic COM DllGetClassObject pattern). That is OK here because the RDP client keeps
    // the module loaded for the session.

    // C++/WinRT object creation:
    // https://learn.microsoft.com/windows/uwp/cpp-ref-for-winrt/winrt-make
    auto plugin = winrt::make<RdpPlugin>(LoadLibLog, "[RdpPluginLoadLib]", nullptr, nullptr);
    if (plugin == nullptr)
    {
        return E_OUTOFMEMORY;
    }

    plugin.as<IWTSPlugin>().copy_to(ppPlugin);
    return S_OK;
}

// Export VirtualChannelGetInstance for in-process loading.
//
// Contract (two-phase pattern):
//   1) ppObjArray == nullptr  -> return how many objects are available (pNumObjs).
//   2) ppObjArray != nullptr  -> create/fill ppObjArray[0..pNumObjs-1].
//
// Docs: https://learn.microsoft.com/windows/win32/termserv/virtualchannelgetinstance
extern "C" __declspec(dllexport) HRESULT VCAPITYPE VirtualChannelGetInstance(
    _In_ REFIID refiid,
    _Inout_ ULONG* pNumObjs,
    _Out_opt_ VOID** ppObjArray)
{
    DWORD tid = GetCurrentThreadId();
    Logging::Log(LogDestination::Debugger, "[DLL][TID:%lu] VirtualChannelGetInstance called\n", tid);

    // pNumObjs is required for both phases.
    if (pNumObjs == nullptr)
    {
        return E_POINTER;
    }

    // Check if the requested interface is IWTSPlugin
    if (refiid != __uuidof(IWTSPlugin))
    {
        Logging::Log(LogDestination::Debugger,
            "[DLL][TID:%lu] Requested interface is not IWTSPlugin\n", tid);
        return E_NOINTERFACE;
    }

    // Log the requested interface. StringFromIID allocates with CoTaskMemAlloc,
    // so always free with CoTaskMemFree.
    // Docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-stringfromiid
    LPOLESTR guidStr = nullptr;
    if (SUCCEEDED(StringFromIID(refiid, &guidStr)) && guidStr)
    {
        char guidBuf[256];
        WideCharToMultiByte(CP_ACP, 0, guidStr, -1, guidBuf, sizeof(guidBuf), nullptr, nullptr);
        Logging::Log(LogDestination::Debugger,
            "[DLL][TID:%lu] Requested interface: %s\n", tid, guidBuf);
        CoTaskMemFree(guidStr);
    }

    // First call: query for number of objects.
    if (ppObjArray == nullptr)
    {
        *pNumObjs = 1;
        Logging::Log(LogDestination::Debugger,
            "[DLL][TID:%lu] Query call - returning count: %lu\n", tid, *pNumObjs);
        return S_OK;
    }

    // Second call: create and return the plugin instance.
    //
    // C++/WinRT expects an apartment to be initialized on the calling thread.
    // init_apartment is idempotent (it returns when already initialized).
    // Docs: https://learn.microsoft.com/windows/uwp/cpp-ref-for-winrt/winrt-init-apartment
    winrt::init_apartment(winrt::apartment_type::multi_threaded);

    Logging::Log(LogDestination::Debugger,
        "[DLL][TID:%lu] Create call - creating plugin\n", tid);

    com_ptr<IWTSPlugin> spPlugin;
    HRESULT hr = RdpPlugin_CreateInstance(spPlugin.put());
    if (SUCCEEDED(hr))
    {
        *pNumObjs = 1;

        // detach transfers the reference to the caller (refcount remains owned by the RDP client).
        ppObjArray[0] = spPlugin.detach();

        Logging::Log(LogDestination::Debugger,
            "[DLL][TID:%lu] Plugin created successfully at 0x%p\n", tid, ppObjArray[0]);
    }
    else
    {
        Logging::Log(LogDestination::Debugger,
            "[DLL][TID:%lu] Failed to create plugin, hr=0x%08X\n", tid, (unsigned)hr);
    }

    return hr;
}

// Export DllRegisterServer for regsvr32 support.
// Docs: https://learn.microsoft.com/windows/win32/com/registering-servers
extern "C" __declspec(dllexport) HRESULT WINAPI DllRegisterServer()
{
    Logging::Log(LogDestination::Debugger, "[DLL] DllRegisterServer called\n");

    // false => machine-wide registration (HKLM), suitable for regsvr32 running elevated.
    bool success = RegistryHelper::RegisterAddInVCGI(false);

    if (success)
    {
        Logging::Log(LogDestination::Debugger, "[DLL] DllRegisterServer succeeded\n");
        return S_OK;
    }

    Logging::Log(LogDestination::Debugger, "[DLL] DllRegisterServer failed\n");
    return E_FAIL;
}

// Export DllUnregisterServer for regsvr32 support.
// Docs: https://learn.microsoft.com/windows/win32/com/registering-servers
extern "C" __declspec(dllexport) HRESULT WINAPI DllUnregisterServer()
{
    Logging::Log(LogDestination::Debugger, "[DLL] DllUnregisterServer called\n");

    // false => machine-wide unregistration (HKLM), suitable for regsvr32 running elevated.
    bool success = RegistryHelper::UnregisterAddInVCGI();

    if (success)
    {
        Logging::Log(LogDestination::Debugger, "[DLL] DllUnregisterServer succeeded\n");
        return S_OK;
    }

    Logging::Log(LogDestination::Debugger, "[DLL] DllUnregisterServer failed\n");
    return E_FAIL;
}
