// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX

#include <windows.h>
#include <combaseapi.h>
#include <objbase.h>
#include <iostream>
#include <stdexcept>
#include <vector>

#include "RdpPlugin.h"
#include "RegistryHelper.h"

using winrt::com_ptr;

// --------------------------------------------------------------------------------------
// CLSID for the COM class implemented by this LocalServer EXE.
// --------------------------------------------------------------------------------------
static const GUID CLSID_RdpPlugin =
{ 0xD9B80669, 0xC06A, 0x4BD1, { 0x9C, 0xB1, 0x3B, 0x71, 0x68, 0xC9, 0xE3, 0xA3 } };

// --------------------------------------------------------------------------------------
// Global state
// --------------------------------------------------------------------------------------
static HANDLE g_shutdownEvent = nullptr;
static volatile LONG g_lockCount = 0;

// Console logging helpers
static void ProgramLog(const char* message) { std::cout << "[Program] " << message; }
static void PluginLog(std::string_view message) { std::cout << message; }

// --------------------------------------------------------------------------------------
// Minimal inline class factory
// --------------------------------------------------------------------------------------
class SimpleClassFactory final : public IClassFactory
{
public:
    SimpleClassFactory() : m_refCount(1)
    {
        InterlockedIncrement(&g_lockCount);
    }

    ~SimpleClassFactory()
    {
        InterlockedDecrement(&g_lockCount);
    }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppvObject) override
    {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;

        if (riid == IID_IUnknown || riid == IID_IClassFactory)
        {
            *ppvObject = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }

        return E_NOINTERFACE;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
    }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        const ULONG count = static_cast<ULONG>(InterlockedDecrement(&m_refCount));
        if (count == 0)
        {
            delete this;
        }
        return count;
    }

    // IClassFactory
    IFACEMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override
    {
        if (!ppvObject) return E_POINTER;
        *ppvObject = nullptr;

        if (pUnkOuter != nullptr)
            return CLASS_E_NOAGGREGATION;

        // Create RdpPlugin instance
        auto plugin = winrt::make<RdpPlugin>(PluginLog, "[RdpPlugin]", nullptr, nullptr);
        if (!plugin)
            return E_OUTOFMEMORY;

        return plugin->QueryInterface(riid, ppvObject);
    }

    IFACEMETHODIMP LockServer(BOOL fLock) override
    {
        if (fLock)
        {
            InterlockedIncrement(&g_lockCount);
        }
        else
        {
            InterlockedDecrement(&g_lockCount);
        }
        return S_OK;
    }

private:
    volatile LONG m_refCount;
};

// --------------------------------------------------------------------------------------
// LocalServer
// --------------------------------------------------------------------------------------
class LocalServer
{
public:
    LocalServer()
    {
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

    void RegisterClass(const GUID& clsid)
    {
        LogClsid("Registering class object", clsid);

        SimpleClassFactory* classFactory = new (std::nothrow) SimpleClassFactory();
        if (!classFactory)
            throw std::runtime_error("Failed to create class factory");

        DWORD cookie = 0;
        const HRESULT hr = CoRegisterClassObject(
            clsid,
            classFactory,
            CLSCTX_LOCAL_SERVER,
            REGCLS_MULTIPLEUSE | REGCLS_SUSPENDED,
            &cookie);

        classFactory->Release();

        if (FAILED(hr))
            throw std::runtime_error("CoRegisterClassObject failed");

        m_cookies.push_back(cookie);

        char buf[96];
        sprintf_s(buf, "  Cookie: %lu\n", cookie);
        ProgramLog(buf);
    }

    void Start()
    {
        const HRESULT hr = CoResumeClassObjects();
        if (FAILED(hr))
            throw std::runtime_error("CoResumeClassObjects failed");
    }

    void Run()
    {
        InstallCtrlHandler(m_shutdownEvent);

        ProgramLog("LocalServer running. Press Ctrl+C to stop.\n");

        const DWORD idleCheckInterval = 5000;

        while (true)
        {
            const DWORD waitResult = WaitForSingleObject(m_shutdownEvent, idleCheckInterval);

            if (waitResult == WAIT_OBJECT_0)
            {
                ProgramLog("Shutdown event signaled\n");
                break;
            }

            // Shutdown when idle (no locks)
            if (g_lockCount <= 0)
            {
                char buf[128];
                sprintf_s(buf, "No active locks (lockCount=%ld), shutting down\n", g_lockCount);
                ProgramLog(buf);
                break;
            }
        }

        ProgramLog("Shutting down\n");
    }

private:
    void LogClsid(const char* prefix, const GUID& clsid)
    {
        ProgramLog(prefix);
        ProgramLog(":\n");

        LPOLESTR guidStr = nullptr;
        if (SUCCEEDED(StringFromCLSID(clsid, &guidStr)) && guidStr)
        {
            char buf[160];
            sprintf_s(buf, "  CLSID: %ls\n", guidStr);
            ProgramLog(buf);
            CoTaskMemFree(guidStr);
        }
    }

    void InstallCtrlHandler(HANDLE shutdownEvent)
    {
        g_shutdownEvent = shutdownEvent;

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
            std::cout << "Usage: rdp-simple-plugin-client-cpp.exe [options]\n";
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
            std::cerr << "Usage: rdp-simple-plugin-client-cpp.exe [/register|/unregister] [/machine]\n";
            return 2;
        }
    }

    if (shouldRegister)
    {
        std::cout << "Registering plugin " << (perUser ? "(per-user)" : "(machine)") << "...\n";

        const bool ok = RegistryHelper::RegisterAddInLocalServer(perUser);
        std::cout << (ok ? "Registration successful!\n" : "Registration failed!\n");
        if (!ok && !perUser)
            std::cout << "Try running as administrator.\n";
        return ok ? 0 : 1;
    }

    if (shouldUnregister)
    {
        std::cout << "Unregistering plugin...\n";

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
