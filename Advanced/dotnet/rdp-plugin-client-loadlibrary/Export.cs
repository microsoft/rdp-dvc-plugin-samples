// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

//
// This file implements the RDP plugin export entrypoint:
//
//   VirtualChannelGetInstance
//
// This DLL is loaded via LoadLibrary by the RDP client,
// *not* via CoCreateInstance directly. The exported function acts as
// a factory that returns COM interface pointers on demand.
//
// This pattern predates .NET comhost and is still supported by the RDP client.
//
internal static unsafe class Exports
{
    #region Constants

    /// <summary>
    /// CLSID of the actual COM plugin implementation.
    ///
    /// This must match:
    /// - the in-proc COM class (comhost variant), OR
    /// - the LocalServer EXE registration
    ///
    /// the RDP client does not care how the COM object is implemented;
    /// it only cares that this CLSID can be activated.
    /// </summary>
    private static Guid CLSID_RdpPlugin =
        new("D8B80669-C06A-4BD1-9CB1-3B7168C9E3A3");

    // Static variable for getting module handle
    private static int s_moduleAnchor = 0;

    private const string AddInName = "AdvancedRdpPlugin";
    private static string AddInsPath => $@"Software\Microsoft\Terminal Server Client\Default\AddIns\{AddInName}";
    private static string ClsidRootPath => $@"Software\Classes\CLSID\{{{CLSID_RdpPlugin:D}}}";
    private static string ClsidInprocServerPath => $@"Software\Classes\CLSID\{{{CLSID_RdpPlugin:D}}}\InprocServer32";

    #endregion

    /// <summary>
    /// RDP plugin discovery entrypoint.
    ///
    /// Exported via UnmanagedCallersOnly so it appears as a native export.
    ///
    /// Signature is dictated by the RDP client's plugin loader and has two phases:
    ///
    ///  Phase 1 (query):
    ///     ppObjArray == NULL
    ///     -> return number of objects in *pcObj
    ///
    ///  Phase 2 (create):
    ///     ppObjArray != NULL
    ///     -> create COM object(s) and store interface pointers in array
    ///
    /// The function returns HRESULT-style error codes.
    ///
    /// IMPORTANT:
    /// - The returned interface pointer must already have its reference
    ///   count incremented (standard COM rule).
    /// - the RDP client will call Release() when done.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "VirtualChannelGetInstance")]
    public static int VirtualChannelGetInstance(
        Guid* requestedIid,
        uint* pcObj,
        nint* ppObjArray)
    {
        try
        {
            NativeMethods.OutputDebugStringW(
                "[Exports] VirtualChannelGetInstance ENTER");

            // pcObj is mandatory in both phases
            if (pcObj == null)
            {
                NativeMethods.OutputDebugStringW(
                    "[Exports] pcObj is NULL -> E_POINTER");
                return HResult.E_POINTER;
            }

            // ============================
            // Phase 1: Query object count
            // ============================
            if (ppObjArray == null)
            {
                // RDP expects the number of objects this DLL can produce.
                // Most plugins return exactly one object.
                *pcObj = 1;

                NativeMethods.OutputDebugStringW(
                    "[Exports] Query phase -> returning count=1");
                return HResult.S_OK;
            }

            // ============================
            // Phase 2: Create object(s)
            // ============================
            if (requestedIid == null)
            {
                NativeMethods.OutputDebugStringW(
                    "[Exports] requestedIid is NULL -> E_POINTER");
                return HResult.E_POINTER;
            }

            Guid iid = *requestedIid;

            NativeMethods.OutputDebugStringW(
                $"[Exports] Create phase, requested IID={iid}");
            NativeMethods.OutputDebugStringW(
                $"[Exports] CLSID_RdpPlugin={CLSID_RdpPlugin}");

            // Validate caller provided enough capacity
            if (*pcObj < 1)
            {
                NativeMethods.OutputDebugStringW(
                    "[Exports] ppObjArray capacity too small -> E_POINTER");
                return HResult.E_POINTER;
            }

            *pcObj = 1;

            // ----------------------------------------------------
            // COM initialization
            //
            // Even though the RDP client is a COM-heavy process,
            // this export may be called on a thread that has not
            // been initialized for COM.
            //
            // We defensively call CoInitializeEx(MTA).
            //
            // Rules:
            // - S_OK    -> we initialized COM, must CoUninitialize
            // - S_FALSE -> COM already initialized, do NOT uninit
            // ----------------------------------------------------
            NativeMethods.OutputDebugStringW(
                "[Exports] Calling CoInitializeEx");

            int hr = Ole32.CoInitializeEx(
                IntPtr.Zero,
                Ole32.COINIT_MULTITHREADED);

            NativeMethods.OutputDebugStringW(
                $"[Exports] CoInitializeEx hr=0x{hr:X}");

            bool mustUninit = (hr == HResult.S_OK);

            // If COM is already initialized differently (e.g., STA), proceed without uninit.
            if (hr == HResult.RPC_E_CHANGED_MODE)
            {
                NativeMethods.OutputDebugStringW(
                    "[Exports] CoInitializeEx -> RPC_E_CHANGED_MODE (continuing)");
                hr = HResult.S_OK;
                mustUninit = false;
            }

            if (hr < 0)
            {
                NativeMethods.OutputDebugStringW(
                    $"[Exports] CoInitializeEx FAILED hr=0x{hr:X}");
                return hr;
            }

            try
            {
                // ------------------------------------------------
                // Activate the actual COM plugin
                //
                // CLSCTX_ALL supports both:
                //  - InprocServer32: comhost-managed DLL or native in-proc
                //  - LocalServer32: standalone EXE with COM registration
                //
                // Aggregation is not used here.
                // ------------------------------------------------
                NativeMethods.OutputDebugStringW(
                    "[Exports] Calling CoCreateInstance");

                nint pRequested;
                hr = Ole32.CoCreateInstance(
                    ref CLSID_RdpPlugin,
                    IntPtr.Zero,
                    Ole32.CLSCTX_ALL,
                    ref iid,
                    out pRequested);

                NativeMethods.OutputDebugStringW(
                    $"[Exports] CoCreateInstance hr=0x{hr:X} ptr=0x{pRequested:X}");

                if (hr < 0 || pRequested == 0)
                {
                    NativeMethods.OutputDebugStringW(
                        "[Exports] CoCreateInstance FAILED");
                    return hr < 0 ? hr : HResult.E_FAIL;
                }

                // Store the interface pointer into caller-provided array
                ppObjArray[0] = pRequested;

                NativeMethods.OutputDebugStringW(
                    $"[Exports] SUCCESS, returning ptr=0x{pRequested:X}");

                return HResult.S_OK;
            }
            finally
            {
                if (mustUninit)
                {
                    NativeMethods.OutputDebugStringW(
                        "[Exports] Calling CoUninitialize");
                    Ole32.CoUninitialize();
                }
            }
        }
        catch (Exception ex)
        {
            // Any exception crossing the native boundary is fatal.
            // Convert to HRESULT and log aggressively.
            NativeMethods.OutputDebugStringW(
                $"[Exports] EXCEPTION: {ex}");
            return HResult.E_FAIL;
        }
    }

    #region DLL Registration (regsvr32 support)

    /// <summary>
    /// DllRegisterServer export for regsvr32.exe support.
    /// 
    /// Matches C++ pattern with dual registration:
    /// 1. Register comhost.dll as InprocServer32 (for CoCreateInstance in VirtualChannelGetInstance)
    /// 2. Register this DLL with VirtualChannelGetInstance export (for RDP client LoadLibrary)
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "DllRegisterServer")]
    [SupportedOSPlatform("windows")]
    public static int DllRegisterServer()
    {
        try
        {
            NativeMethods.OutputDebugStringW("[Exports] DllRegisterServer ENTER");

            // Get the actual DLL path using GetModuleHandleEx with FROM_ADDRESS flag
            string dllPath;
            unsafe
            {
                // Get the module handle of THIS DLL by passing address of a static field
                IntPtr hModule;
                fixed (int* pAnchor = &s_moduleAnchor)
                {
                    if (!NativeMethods.GetModuleHandleExW(
                        NativeMethods.GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                        (IntPtr)pAnchor,
                        out hModule))
                    {
                        NativeMethods.OutputDebugStringW("[Exports] GetModuleHandleEx failed");
                        return HResult.E_FAIL;
                    }
                }

                const int MAX_PATH = 260;
                char* buffer = stackalloc char[MAX_PATH];
                uint length = NativeMethods.GetModuleFileNameW(hModule, buffer, MAX_PATH);
                if (length == 0 || length >= MAX_PATH)
                {
                    NativeMethods.OutputDebugStringW("[Exports] GetModuleFileName failed");
                    return HResult.E_FAIL;
                }
                dllPath = new string(buffer, 0, (int)length);
            }
            
            // Get the InprocServer's comhost.dll path (the actual COM implementation)
            // Both projects publish to separate directories, so navigate properly
            string directory = Path.GetDirectoryName(dllPath) ?? "";
            string inprocServerDll = Path.Combine(directory, "rdp-plugin-client-inprocserver.comhost.dll");
            
            // Fallback: try replacing the filename portion
            if (!File.Exists(inprocServerDll))
            {
                string fileName = Path.GetFileName(dllPath);
                inprocServerDll = Path.Combine(directory, fileName.Replace("loadlibrary", "inprocserver").Replace(".dll", ".comhost.dll"));
            }

            NativeMethods.OutputDebugStringW($"[Exports] DLL path: {dllPath}");
            NativeMethods.OutputDebugStringW($"[Exports] ComHost path: {inprocServerDll}");
            NativeMethods.OutputDebugStringW($"[Exports] ComHost exists: {File.Exists(inprocServerDll)}");

            if (!File.Exists(inprocServerDll))
            {
                NativeMethods.OutputDebugStringW($"[Exports] ComHost missing: {inprocServerDll}");
                return HResult.E_FAIL;
            }

            // Try HKLM first, fall back to HKCU if access denied
            bool success = TryRegisterInRoot(Registry.LocalMachine, dllPath, inprocServerDll);
            if (!success)
            {
                NativeMethods.OutputDebugStringW("[Exports] HKLM registration failed, falling back to HKCU");
                success = TryRegisterInRoot(Registry.CurrentUser, dllPath, inprocServerDll);
            }

            if (!success)
            {
                NativeMethods.OutputDebugStringW("[Exports] DllRegisterServer FAILED");
                return HResult.E_FAIL;
            }

            NativeMethods.OutputDebugStringW("[Exports] DllRegisterServer SUCCESS");
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            NativeMethods.OutputDebugStringW($"[Exports] DllRegisterServer EXCEPTION: {ex.Message}");
            return HResult.E_FAIL;
        }
    }

    /// <summary>
    /// DllUnregisterServer export for regsvr32.exe /u support.
    /// Cleans BOTH HKLM and HKCU for thorough cleanup.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "DllUnregisterServer")]
    [SupportedOSPlatform("windows")]
    public static int DllUnregisterServer()
    {
        try
        {
            NativeMethods.OutputDebugStringW("[Exports] DllUnregisterServer ENTER");

            bool hklmOk = TryUnregisterFromRoot(Registry.LocalMachine);
            bool hkcuOk = TryUnregisterFromRoot(Registry.CurrentUser);

            NativeMethods.OutputDebugStringW($"[Exports] Cleanup results: HKLM={hklmOk} HKCU={hkcuOk}");

            if (!hklmOk && !hkcuOk)
            {
                NativeMethods.OutputDebugStringW("[Exports] DllUnregisterServer FAILED");
                return HResult.E_FAIL;
            }

            NativeMethods.OutputDebugStringW("[Exports] DllUnregisterServer SUCCESS");
            return HResult.S_OK;
        }
        catch (Exception ex)
        {
            NativeMethods.OutputDebugStringW($"[Exports] DllUnregisterServer EXCEPTION: {ex.Message}");
            return HResult.E_FAIL;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryRegisterInRoot(RegistryKey root, string dllPath, string comhostPath)
    {
        try
        {
            NativeMethods.OutputDebugStringW($"[Exports] Registering in {root.Name}");

            // 1) Create CLSID root key first
            using (var clsidKey = root.CreateSubKey(ClsidRootPath))
            {
                if (clsidKey == null)
                {
                    NativeMethods.OutputDebugStringW("[Exports] Failed to create CLSID root key");
                    return false;
                }
                NativeMethods.OutputDebugStringW($"[Exports] Created CLSID root key");
            }

            // 2) Register comhost.dll as InprocServer32 (required for CoCreateInstance)
            using (var inprocKey = root.CreateSubKey(ClsidInprocServerPath))
            {
                if (inprocKey == null)
                {
                    NativeMethods.OutputDebugStringW("[Exports] Failed to create CLSID InprocServer32 key");
                    return false;
                }
                inprocKey.SetValue(null, comhostPath, RegistryValueKind.String); // (Default) = comhost DLL path
                inprocKey.SetValue("ThreadingModel", "Free", RegistryValueKind.String); // COM apartment model
                NativeMethods.OutputDebugStringW($"[Exports] Registered InprocServer32: {comhostPath}");
            }

            // 3) Register this DLL with VirtualChannelGetInstance for RDP client LoadLibrary
            using (var addInKey = root.CreateSubKey(AddInsPath))
            {
                if (addInKey == null)
                {
                    NativeMethods.OutputDebugStringW("[Exports] Failed to create AddIns key");
                    return false;
                }
                addInKey.SetValue("Name", dllPath, RegistryValueKind.String); // Direct DLL path (VirtualChannelGetInstance export)
                NativeMethods.OutputDebugStringW($"[Exports] Registered AddIn: {dllPath}");
            }

            return true;
        }
        catch (Exception ex)
        {
            NativeMethods.OutputDebugStringW($"[Exports] Registration failed in {root.Name}: {ex.Message}");
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryUnregisterFromRoot(RegistryKey root)
    {
        try
        {
            NativeMethods.OutputDebugStringW($"[Exports] Unregistering from {root.Name}");

            bool ok = true;

            // Remove RDP AddIn registration
            try
            {
                root.DeleteSubKeyTree(AddInsPath, throwOnMissingSubKey: false);
                NativeMethods.OutputDebugStringW($"[Exports] Removed AddIns entry from {root.Name}");
            }
            catch (Exception ex)
            {
                NativeMethods.OutputDebugStringW($"[Exports] Failed to remove AddIns from {root.Name}: {ex.Message}");
                ok = false;
            }

            // Remove COM CLSID registration
            try
            {
                root.DeleteSubKeyTree(ClsidRootPath, throwOnMissingSubKey: false);
                NativeMethods.OutputDebugStringW($"[Exports] Removed CLSID entry from {root.Name}");
            }
            catch (Exception ex)
            {
                NativeMethods.OutputDebugStringW($"[Exports] Failed to remove CLSID from {root.Name}: {ex.Message}");
                ok = false;
            }

            return ok;
        }
        catch (Exception ex)
        {
            NativeMethods.OutputDebugStringW($"[Exports] Unregistration failed in {root.Name}: {ex.Message}");
            return false;
        }
    }

    #endregion

    // ------------------------------------------------------------
    // Native helpers
    // ------------------------------------------------------------

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern void OutputDebugStringW(string lpOutputString);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern uint GetModuleFileNameW(IntPtr hModule, char* lpFilename, uint nSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool GetModuleHandleExW(uint dwFlags, IntPtr lpModuleName, out IntPtr phModule);

        public const uint GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 0x00000004;
    }

    private static class HResult
    {
        public const int S_OK = 0;
        public const int S_FALSE = 1;
        public const int E_FAIL = unchecked((int)0x80004005);
        public const int E_POINTER = unchecked((int)0x80004003);
        public const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
    }

    private static class Ole32
    {
        public const uint COINIT_MULTITHREADED = 0x0;
        public const uint CLSCTX_INPROC_SERVER = 0x1;
        public const uint CLSCTX_LOCAL_SERVER = 0x4;
        public const uint CLSCTX_ALL = CLSCTX_INPROC_SERVER | CLSCTX_LOCAL_SERVER;

        [DllImport("ole32.dll")]
        public static extern int CoInitializeEx(
            IntPtr pvReserved,
            uint dwCoInit);

        [DllImport("ole32.dll")]
        public static extern void CoUninitialize();

        [DllImport("ole32.dll")]
        public static extern int CoCreateInstance(
            ref Guid rclsid,
            IntPtr pUnkOuter,
            uint dwClsContext,
            ref Guid riid,
            out nint ppv);
    }
}
