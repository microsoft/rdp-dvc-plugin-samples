// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
#include <windows.h>
#include <string>
#include "Logging.h"

// RegistryHelper
//
// Registers/unregisters an RDP client (RDC) Dynamic Virtual Channel (DVC) plug-in.
//
// Where the RDP client looks for DVC add-ins:
//   HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\<UniqueName>\Name
//   or HKLM\Software\Microsoft\Terminal Server Client\Default\AddIns\...
//
// "Name" value formats:
//   1) "FullPathToDll:{CLSID}"  -> RDP client loads DLL and instantiates class by CLSID from that DLL
//   2) "FullPathToDll"          -> RDP client loads DLL and calls exported VirtualChannelGetInstance
//   3) "{CLSID}"                -> RDP client uses CoCreateInstance (normal COM activation), this will 
//                                  look up the CLSID under HKCR and try to activate COM server, 
//                                  if it is not in memory, then OS will load either LocalServer or InprocServer32
//
// Docs:
//   - DVC plug-in registration formats: https://learn.microsoft.com/windows/win32/termserv/dvc-plug-in-registration
//   - CoCreateInstance: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-cocreateinstance
//   - CLSID key layout + HKCR mapping: https://learn.microsoft.com/windows/win32/com/clsid-key-hklm
//
// Win32 registry APIs used:
//   - RegCreateKeyExW: https://learn.microsoft.com/windows/win32/api/winreg/nf-winreg-regcreatekeyexw
//   - RegSetValueExW:  https://learn.microsoft.com/windows/win32/api/winreg/nf-winreg-regsetvalueexw
//   - RegDeleteTreeW:  https://learn.microsoft.com/windows/win32/api/winreg/nf-winreg-regdeletetreew
//   - RegCloseKey:     https://learn.microsoft.com/windows/win32/api/winreg/nf-winreg-regclosekey
//
// Module path helpers:
//   - GetModuleHandleExW: https://learn.microsoft.com/windows/win32/api/libloaderapi/nf-libloaderapi-getmodulehandleexw
//   - GetModuleFileNameW: https://learn.microsoft.com/windows/win32/api/libloaderapi/nf-libloaderapi-getmodulefilenamew
//
class RegistryHelper
{
private:
    // Must match your COM class / export logic.
    static constexpr const wchar_t *kClsid = L"{D8B80669-C06A-4BD1-9CB1-3B7168C9E3A3}";

    // Registry key names under ...\AddIns\<UniqueName>
    static constexpr const wchar_t *kAddInExe = L"AdvancedRdpPlugin";
    static constexpr const wchar_t *kAddInDll = L"AdvancedRdpPlugin";

    // If you ever need to force a registry view:
    //   KEY_WOW64_64KEY or KEY_WOW64_32KEY (Registry Redirector doc above).
    // For the RDP client on modern Windows, 64-bit is typical.
    static constexpr REGSAM kSam = KEY_WRITE;

    struct RegKey
    {
        HKEY h = nullptr;
        ~RegKey()
        {
            if (h)
                RegCloseKey(h);
        }
        RegKey() = default;
        RegKey(const RegKey &) = delete;
        RegKey &operator=(const RegKey &) = delete;
    };

    static std::wstring Cat(const wchar_t *a, const wchar_t *b, const wchar_t *c = nullptr)
    {
        std::wstring s(a);
        s += b;
        if (c)
            s += c;
        return s;
    }

    static void LogWin32(const char *prefix, LONG code)
    {
        // Most registry APIs return a Win32 error code (ERROR_SUCCESS == 0).
        // FormatMessage could be used too, but numeric is usually enough in logs.
        Logging::Log(LogDestination::Debugger, "[Registry] %s (err=%ld / 0x%08lX)", prefix, code, code);
    }

    static LONG CreateKeyEx(HKEY root, const wchar_t *subKey, RegKey &outKey, REGSAM sam = kSam)
    {
        return RegCreateKeyExW(root, subKey, 0, nullptr, REG_OPTION_NON_VOLATILE,
                               sam, nullptr, &outKey.h, nullptr);
    }

    static bool EnsureKey(HKEY root, const wchar_t *subKey, REGSAM sam = kSam)
    {
        RegKey k;
        const LONG r = CreateKeyEx(root, subKey, k, sam);
        if (r != ERROR_SUCCESS)
            LogWin32("RegCreateKeyExW failed", r);
        return r == ERROR_SUCCESS;
    }

    static bool SetSz(HKEY root, const wchar_t *subKey, const wchar_t *valueName,
                      const wchar_t *data, DWORD type = REG_SZ, REGSAM sam = kSam)
    {
        RegKey k;
        const LONG open = CreateKeyEx(root, subKey, k, sam);
        if (open != ERROR_SUCCESS)
        {
            LogWin32("RegCreateKeyExW(open for set) failed", open);
            return false;
        }

        const DWORD cb = static_cast<DWORD>((wcslen(data) + 1) * sizeof(wchar_t));
        const LONG set = RegSetValueExW(k.h, valueName, 0, type,
                                        reinterpret_cast<const BYTE *>(data), cb);
        if (set != ERROR_SUCCESS)
            LogWin32("RegSetValueExW failed", set);
        return set == ERROR_SUCCESS;
    }

    static bool DeleteTreeKey(HKEY root, const wchar_t *subKey)
    {
        const LONG r = RegDeleteTreeW(root, subKey);
        if (r == ERROR_FILE_NOT_FOUND)
            return true; // Unregister should be idempotent.
        if (r != ERROR_SUCCESS)
            LogWin32("RegDeleteTreeW failed", r);
        return r == ERROR_SUCCESS;
    }

    static const wchar_t *ThisModulePath(wchar_t (&buf)[MAX_PATH], const void *addr)
    {
        HMODULE mod = nullptr;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS |
                                    GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                static_cast<LPCWSTR>(addr), &mod) ||
            !mod)
        {
            Logging::Log(LogDestination::Debugger, "[Registry] GetModuleHandleExW failed (gle=%lu)", GetLastError());
            return nullptr;
        }

        const DWORD n = GetModuleFileNameW(mod, buf, MAX_PATH);
        if (n == 0)
        {
            Logging::Log(LogDestination::Debugger, "[Registry] GetModuleFileNameW failed (gle=%lu)", GetLastError());
            return nullptr;
        }
        // Defensive: ensure termination if path is truncated.
        buf[MAX_PATH - 1] = L'\0';
        return buf;
    }

    // Root selection policy:
    // - perUser==true  -> HKCU only (no admin).
    // - perUser==false -> try HKLM; if it fails (e.g., access denied), fall back to HKCU.
    template <typename Fn>
    static bool WithRoot(bool perUser, Fn &&fn)
    {
        if (perUser)
        {
            Logging::Log(LogDestination::Debugger, "[Registry] Using HKCU (per-user)");
            return fn(HKEY_CURRENT_USER);
        }

        Logging::Log(LogDestination::Debugger, "[Registry] Trying HKLM (machine-wide), will fallback to HKCU");
        if (fn(HKEY_LOCAL_MACHINE))
            return true;

        Logging::Log(LogDestination::Debugger, "[Registry] HKLM path failed; retrying in HKCU");
        return fn(HKEY_CURRENT_USER);
    }

    // For unregister, we usually want to try both roots (clean up dev machine state).
    template <typename Fn>
    static bool WithBothRoots(Fn &&fn)
    {
        bool hklmOk = fn(HKEY_LOCAL_MACHINE);
        bool hkcuOk = fn(HKEY_CURRENT_USER);
        Logging::Log(LogDestination::Debugger, "[Registry] Cleanup results: HKLM=%d HKCU=%d", (int)hklmOk, (int)hkcuOk);
        return hklmOk || hkcuOk;
    }

    static std::wstring AddInKey(const wchar_t *addInName)
    {
        return Cat(L"Software\\Microsoft\\Terminal Server Client\\Default\\AddIns\\", addInName);
    }

    // Per-user COM registration is under HKCU\Software\Classes (not HKCR directly).
    // HKCR is a merged view of HKCU\Software\Classes and HKLM\Software\Classes.
    static std::wstring ClsidInprocKey()
    {
        return Cat(L"Software\\Classes\\CLSID\\", kClsid, L"\\InprocServer32");
    }

    static std::wstring ClsidLocalKey()
    {
        return Cat(L"Software\\Classes\\CLSID\\", kClsid, L"\\LocalServer32");
    }

    static std::wstring ClsidRootKey()
    {
        return Cat(L"Software\\Classes\\CLSID\\", kClsid);
    }

public:
    // Registration mode: CoCreateInstance + InprocServer32
    //
    // RDP client "AddIns\<name>\Name" = "{CLSID}" triggers COM activation via CoCreateInstance.
    // Docs: DVC registration + CoCreateInstance links above.
    static bool RegisterAddInInprocServer(bool perUser = true, const wchar_t *dllPath = nullptr)
    {
        Logging::Log(LogDestination::Debugger, "[Registry] RegisterAddInInprocServer");

        wchar_t pathBuf[MAX_PATH]{};
        if (!dllPath)
            dllPath = ThisModulePath(pathBuf, reinterpret_cast<const void *>(&RegisterAddInInprocServer));
        if (!dllPath)
            return false;

        return WithRoot(perUser, [&](HKEY root)
                        {
            // 1) DVC discovery entry for the RDP client.
            const auto addIn = AddInKey(kAddInDll);
            if (!EnsureKey(root, addIn.c_str())) return false;
            if (!SetSz(root, addIn.c_str(), L"Name", kClsid, REG_SZ)) return false;

            // 2) COM InprocServer32 registration so CoCreateInstance knows what DLL to load.
            const auto inproc = ClsidInprocKey();
            if (!EnsureKey(root, inproc.c_str())) return false;
            if (!SetSz(root, inproc.c_str(), nullptr, dllPath, REG_SZ)) return false; // (Default) = DLL path

            // ThreadingModel impacts COM apartment behavior.
            // Common values: "Apartment", "Free", "Both", "Neutral"
            // Background: https://learn.microsoft.com/windows/win32/com/inprocserver32
            if (!SetSz(root, inproc.c_str(), L"ThreadingModel", L"Free", REG_SZ)) return false;

            return true; });
    }

    // Registration mode: CoCreateInstance + LocalServer32
    static bool RegisterAddInLocalServer(bool perUser = true, const wchar_t *exePath = nullptr)
    {
        Logging::Log(LogDestination::Debugger, "[Registry] RegisterAddInLocalServer");

        wchar_t pathBuf[MAX_PATH]{};
        if (!exePath)
            exePath = ThisModulePath(pathBuf, reinterpret_cast<const void *>(&RegisterAddInLocalServer));
        if (!exePath)
            return false;

        return WithRoot(perUser, [&](HKEY root)
                        {
            // 1) DVC discovery entry for the RDP client.
            const auto addIn = AddInKey(kAddInExe);
            if (!EnsureKey(root, addIn.c_str())) return false;
            if (!SetSz(root, addIn.c_str(), L"Name", kClsid, REG_SZ)) return false;

            // 2) COM LocalServer32 registration so CoCreateInstance can launch the EXE.
            const auto local = ClsidLocalKey();
            if (!EnsureKey(root, local.c_str())) return false;
            if (!SetSz(root, local.c_str(), nullptr, exePath, REG_SZ)) return false; // (Default) = EXE path

            // AppID wiring is optional for simple local servers; add only if you need COM security/identity.
            // AppID doc: https://learn.microsoft.com/windows/win32/com/appid-key
            return true; });
    }

    // Registration mode: Export-based activation (VirtualChannelGetInstance)
    //
    // RDP client loads DLL and calls the exported VirtualChannelGetInstance.
    // Doc: https://learn.microsoft.com/windows/win32/termserv/virtualchannelgetinstance
    static bool RegisterAddInVCGI(bool perUser = true, const wchar_t *dllPath = nullptr, bool expandEnv = false)
    {
        Logging::Log(LogDestination::Debugger, "[Registry] RegisterAddInVCGI");

        wchar_t pathBuf[MAX_PATH]{};
        if (!dllPath)
            dllPath = ThisModulePath(pathBuf, reinterpret_cast<const void *>(&RegisterAddInVCGI));
        if (!dllPath)
            return false;

        const DWORD type = expandEnv ? REG_EXPAND_SZ : REG_SZ;

        return WithRoot(perUser, [&](HKEY root)
                        {
            const auto addIn = AddInKey(kAddInDll);
            if (!EnsureKey(root, addIn.c_str())) return false;
            return SetSz(root, addIn.c_str(), L"Name", dllPath, type); });
    }

    // Registration mode: "FullPathToDll:{CLSID}"
    static bool RegisterAddInInprocServer_DllWithClsid(bool perUser = true, const wchar_t *dllPath = nullptr, bool expandEnv = false)
    {
        Logging::Log(LogDestination::Debugger, "[Registry] RegisterAddInInprocServer_DllWithClsid");

        wchar_t pathBuf[MAX_PATH]{};
        if (!dllPath)
            dllPath = ThisModulePath(pathBuf, reinterpret_cast<const void *>(&RegisterAddInInprocServer_DllWithClsid));
        if (!dllPath)
            return false;

        std::wstring nameValue = dllPath;
        nameValue += L":";
        nameValue += kClsid;

        const DWORD type = expandEnv ? REG_EXPAND_SZ : REG_SZ;

        return WithRoot(perUser, [&](HKEY root)
                        {
            const auto addIn = AddInKey(kAddInDll);
            if (!EnsureKey(root, addIn.c_str())) return false;
            return SetSz(root, addIn.c_str(), L"Name", nameValue.c_str(), type); });
    }

    // Unregister: remove both AddIns entry and COM keys (if present).
    // We intentionally try BOTH HKLM and HKCU to clean up dev/test runs regardless of admin rights.
    static bool UnregisterAddInLocalServer()
    {
        Logging::Log(LogDestination::Debugger, "[Registry] UnregisterAddInLocalServer");
        return WithBothRoots([&](HKEY root)
                             {
            bool ok = true;
            ok &= DeleteTreeKey(root, AddInKey(kAddInExe).c_str());
            ok &= DeleteTreeKey(root, ClsidRootKey().c_str());
            return ok; });
    }

    static bool UnregisterAddInInprocServer()
    {
        Logging::Log(LogDestination::Debugger, "[Registry] UnregisterAddInInprocServer");
        return WithBothRoots([&](HKEY root)
                             {
            bool ok = true;
            ok &= DeleteTreeKey(root, AddInKey(kAddInDll).c_str());
            ok &= DeleteTreeKey(root, ClsidRootKey().c_str());
            return ok; });
    }

    static bool UnregisterAddInVCGI()
    {
        Logging::Log(LogDestination::Debugger, "[Registry] UnregisterAddInVCGI");
        return WithBothRoots([&](HKEY root)
                             { return DeleteTreeKey(root, AddInKey(kAddInDll).c_str()); });
    }
};
