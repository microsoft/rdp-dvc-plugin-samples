// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include <windows.h>
#include <combaseapi.h>
#include <objbase.h>         // StringFromCLSID, CoTaskMemFree
#include <iostream>
#include <stdexcept>
#include <vector>

#include "../rdp-plugin-common/ComClassFactory.h"
#include "../rdp-plugin-common/RdpPlugin.h"
#include "../rdp-plugin-common/RegistryHelper.h"
#include "../rdp-plugin-common/Logging.h"
#include "../rdp-plugin-common/ServerLifetime.h"

// If you include <initguid.h> in multiple translation units you can get ODR/link noise.
// Prefer to avoid it unless you *need* to instantiate GUIDs from headers.
 // #include <initguid.h>

using winrt::com_ptr;

// --------------------------------------------------------------------------------------
// CLSID for the COM class implemented by this LocalServer EXE.
// Must match the CLSID you register under ...\Software\Classes\CLSID\{...}\LocalServer32
// and what the RDP client will CoCreateInstance.
//
// COM CLSID registration overview:
//   https://learn.microsoft.com/windows/win32/com/clsid-key-hklm
//
static const GUID CLSID_RdpPlugin =
{ 0xD8B80669, 0xC06A, 0x4BD1, { 0x9C, 0xB1, 0x3B, 0x71, 0x68, 0xC9, 0xE3, 0xA3 } };

// Shutdown event shared with Ctrl handler.
static HANDLE g_shutdownEvent = nullptr;

// Server lifetime tracking for LockServer.
static ServerLifetime g_serverLifetime;

// Console logging helpers.
static void ProgramLog(const char* message) { std::cout << "[Program] " << message; }
static void PluginLog(const char* message)  { std::cout << message; }

// --------------------------------------------------------------------------------------
// LocalServer: minimal out-of-proc COM server pattern
// --------------------------------------------------------------------------------------
//
// Canonical steps for EXE COM servers:
//   1) CoInitializeEx (choose apartment model)
//   2) CoRegisterClassObject for each CLSID (often with REGCLS_SUSPENDED)
//   3) CoResumeClassObjects once after all registrations
//   4) Keep process alive (message pump or wait on event)
//   5) CoRevokeClassObject for each cookie
//   6) CoUninitialize
//
// Docs:
//   - CoInitializeEx:         https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-coinitializeex
//   - CoRegisterClassObject:  https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
//   - CoResumeClassObjects:   https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
//   - CoRevokeClassObject:    https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-corevokeclassobject
//
class LocalServer
{
public:
    LocalServer()
    {
        // Most DVC plugin local servers are fine as MTA.
        // If you need an STA, use COINIT_APARTMENTTHREADED instead.
        const HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        if (FAILED(hr))
            throw std::runtime_error("CoInitializeEx failed");

        m_shutdownEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!m_shutdownEvent)
        {
            CoUninitialize();
            throw std::runtime_error("CreateEvent failed");
        }
    }

    ~LocalServer()
    {
        // Revoke all class registrations (if any).
        for (DWORD cookie : m_cookies)
        {
            CoRevokeClassObject(cookie);
        }
        m_cookies.clear();

        if (m_shutdownEvent)
        {
            CloseHandle(m_shutdownEvent);
            m_shutdownEvent = nullptr;
        }

        CoUninitialize();
    }

    // Register a CLSID (suspended). Call Start() once after all RegisterClass calls.
    void RegisterClass(const GUID& clsid)
    {
        LogClsid("Registering class object", clsid);

        // Factory callback: create an IWTSPlugin object and QI to requested iid.
        // IWTSPlugin docs:
        //   https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsplugin
        auto createPlugin = [](REFIID riid, void** ppvObject) -> HRESULT
        {
            if (!ppvObject) return E_POINTER;
            *ppvObject = nullptr;

            // C++/WinRT: winrt::make constructs the COM object.
            // Docs: https://learn.microsoft.com/windows/uwp/cpp-ref-for-winrt/winrt-make
            auto plugin = winrt::make<RdpPlugin>(PluginLog, "[RdpPlugin]", nullptr, nullptr);
            if (!plugin)
                return E_OUTOFMEMORY;

            return plugin->QueryInterface(riid, ppvObject);
        };

        // ComClassFactory must implement IClassFactory correctly.
        // IClassFactory docs:
        //   https://learn.microsoft.com/windows/win32/api/unknwn/nn-unknwn-iclassfactory
        // Wire ServerLifetime callbacks for LockServer.
        ComClassFactory* classFactory =
            new (std::nothrow) ComClassFactory(
                createPlugin,
                ProgramLog,
                []() { g_serverLifetime.AddLock(); },
                []() { g_serverLifetime.ReleaseLock(); });
        if (!classFactory)
            throw std::runtime_error("Failed to create class factory");

        DWORD cookie = 0;

        // Register as LocalServer class object.
        //
        // CLSCTX_LOCAL_SERVER: activation launches/uses an EXE server.
        // REGCLS_MULTIPLEUSE: allow multiple clients.
        // REGCLS_SUSPENDED: delay exposure until CoResumeClassObjects.
        //
        // Docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
        const HRESULT hr = CoRegisterClassObject(
            clsid,
            classFactory,
            CLSCTX_LOCAL_SERVER,
            REGCLS_MULTIPLEUSE | REGCLS_SUSPENDED,
            &cookie);

        // CoRegisterClassObject AddRefs the factory; we can drop our ref.
        classFactory->Release();

        if (FAILED(hr))
            throw std::runtime_error("CoRegisterClassObject failed");

        m_cookies.push_back(cookie);

        char buf[96];
        sprintf_s(buf, "  Cookie: %lu\n", cookie);
        ProgramLog(buf);
    }

    // Expose all registered classes to the SCM (once per process).
    void Start()
    {
        // Docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
        const HRESULT hr = CoResumeClassObjects();
        if (FAILED(hr))
            throw std::runtime_error("CoResumeClassObjects failed");
    }

    // Keep server alive until Ctrl+C / close event or idle timeout.
    void Run()
    {
        InstallCtrlHandler(m_shutdownEvent);

        ProgramLog("LocalServer running. Press Ctrl+C to stop.\n");

        // Periodically check if we can shut down when idle.
        // COM's LockServer mechanism tells us when clients want us alive.
        // When lockCount hits 0 and we're idle, we can exit gracefully.
        const DWORD idleCheckInterval = 5000; // 5 seconds

        while (true)
        {
            const DWORD waitResult = WaitForSingleObject(m_shutdownEvent, idleCheckInterval);

            if (waitResult == WAIT_OBJECT_0)
            {
                // Ctrl+C or close event
                ProgramLog("Shutdown event signaled\n");
                break;
            }

            // Periodic idle check: if no locks and we're idle, shut down.
            // For LocalServer, "idle" means COM has no active locks.
            if (g_serverLifetime.CanShutdown())
            {
                char buf[128];
                sprintf_s(buf, "No active locks (lockCount=%ld), shutting down\n",
                    g_serverLifetime.GetLockCount());
                ProgramLog(buf);
                break;
            }
        }

        ProgramLog("Shutting down\n");
    }

private:
    static void LogClsid(const char* prefix, const GUID& clsid)
    {
        ProgramLog(prefix);
        ProgramLog(":\n");

        LPOLESTR guidStr = nullptr;
        // StringFromCLSID docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-stringfromclsid
        if (SUCCEEDED(StringFromCLSID(clsid, &guidStr)) && guidStr)
        {
            char buf[160];
            sprintf_s(buf, "  CLSID: %ls\n", guidStr);
            ProgramLog(buf);
            CoTaskMemFree(guidStr);
        }
    }

    static void InstallCtrlHandler(HANDLE shutdownEvent)
    {
        g_shutdownEvent = shutdownEvent;

        // SetConsoleCtrlHandler docs:
        //   https://learn.microsoft.com/windows/console/setconsolectrlhandler
        SetConsoleCtrlHandler([](DWORD ctrlType) -> BOOL {
            switch (ctrlType)
            {
                case CTRL_C_EVENT:
                case CTRL_CLOSE_EVENT:
                case CTRL_BREAK_EVENT:
                case CTRL_SHUTDOWN_EVENT:
                {
                    if (g_shutdownEvent)
                        SetEvent(g_shutdownEvent);
                    return TRUE;
                }
                default:
                    return FALSE;
            }
        }, TRUE);
    }

private:
    std::vector<DWORD> m_cookies;
    HANDLE m_shutdownEvent = nullptr;
};

// --------------------------------------------------------------------------------------
// Command-line registration helpers
// --------------------------------------------------------------------------------------
//
// Note: /machine affects registration (HKLM vs HKCU). Unregister in your helper
// currently tries BOTH roots for cleanup, so /machine is informational only.
//
static int HandleRegistrationArgs(int argc, char* argv[])
{
    bool shouldRegister = false;
    bool shouldUnregister = false;
    bool perUser = true;

    for (int i = 1; i < argc; i++)
    {
        if (_stricmp(argv[i], "/register") == 0 || _stricmp(argv[i], "-register") == 0)
            shouldRegister = true;
        else if (_stricmp(argv[i], "/unregister") == 0 || _stricmp(argv[i], "-unregister") == 0)
            shouldUnregister = true;
        else if (_stricmp(argv[i], "/machine") == 0 || _stricmp(argv[i], "-machine") == 0)
            perUser = false;
        else if (_stricmp(argv[i], "-Embedding") == 0 || _stricmp(argv[i], "/Embedding") == 0)
        {
            ProgramLog("COM embedding mode\n");
            return -1; // Run server
        }
        else if (_stricmp(argv[i], "/?") == 0 || _stricmp(argv[i], "-?") == 0 ||
                 _stricmp(argv[i], "/help") == 0 || _stricmp(argv[i], "-help") == 0 ||
                 _stricmp(argv[i], "/h") == 0 || _stricmp(argv[i], "-h") == 0)
        {
            std::cout << "Usage: rdp-plugin-localserver-cpp.exe [options]\n";
            std::cout << "\n";
            std::cout << "Options:\n";
            std::cout << "  /register, -register       Register the plugin (per-user)\n";
            std::cout << "  /unregister, -unregister   Unregister the plugin\n";
            std::cout << "  /machine, -machine         Use HKLM instead of HKCU (requires admin)\n";
            std::cout << "  /help, -help, /?, -?       Show this help message\n";
            std::cout << "\n";
            std::cout << "Note: Both / and - prefixes are supported for all options.\n";
            return 0;
        }
        else
        {
            std::cerr << "Usage: rdp-plugin-localserver-cpp.exe [/register|/unregister] [/machine]\n";
            return 2;
        }
    }

    if (shouldRegister)
    {
        std::cout << "Registering plugin " << (perUser ? "(per-user)" : "(machine)") << "...\n";

        // RegisterAddInLocalServer should:
        //  - create AddIns\<name>\Name = "{CLSID}"
        //  - create Software\Classes\CLSID\{CLSID}\LocalServer32 = <path to this exe>
        const bool ok = RegistryHelper::RegisterAddInLocalServer(perUser);
        std::cout << (ok ? "Registration successful!\n" : "Registration failed!\n");
        if (!ok && !perUser)
            std::cout << "Try running as administrator.\n";
        return ok ? 0 : 1;
    }

    if (shouldUnregister)
    {
        std::cout << "Unregistering plugin...\n";

        // Your helper is “belt and suspenders”: it tries to delete keys under HKLM and HKCU.
        const bool ok = RegistryHelper::UnregisterAddInLocalServer();
        std::cout << (ok ? "Unregistration successful!\n" : "Unregistration failed!\n");
        if (!ok && !perUser)
            std::cout << "Try running as administrator.\n";
        return ok ? 0 : 1;
    }

    return -1; // Run server
}

int main(int argc, char* argv[])
{
    try
    {
        if (argc > 0)
        {
            int exitCode = HandleRegistrationArgs(argc, argv);
            if (exitCode >= 0)
                return exitCode;
        }

        LocalServer server;
        server.RegisterClass(CLSID_RdpPlugin);
        server.Start();
        server.Run();
        return 0;
    }
    catch (const std::exception& ex)
    {
        std::cerr << "Fatal error: " << ex.what() << "\n";
        return 1;
    }
}
