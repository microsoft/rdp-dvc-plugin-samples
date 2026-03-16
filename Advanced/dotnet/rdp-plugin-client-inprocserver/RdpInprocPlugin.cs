// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Rdp.Plugin.Client.Common;
namespace Rdp.Plugin.Client.InprocServer
{
    /// <summary>
    /// In-process COM server implementation of the RDP Dynamic Virtual Channel (DVC) plugin.
    ///
    /// This class is the COM-visible entry point that the RDP client activates via CoCreateInstance.
    /// Once constructed, all real logic is delegated to <see cref="RdpPluginBase"/>, which already
    /// implements:
    ///   - IWTSPlugin
    ///   - IWTSListenerCallback
    ///   - IWTSVirtualChannelCallback
    ///   - IWTSBitmapRendererCallback
    ///
    /// Activation model:
    /// - In-proc COM DLL (loaded directly into the RDP client process)
    /// - No LocalServer EXE
    /// - Uses .NET's comhost infrastructure (EnableComHosting=true in the project)
    ///
    /// Relevant documentation:
    /// - CoCreateInstance activation:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-cocreateinstance
    ///
    /// - Exposing .NET types to COM (comhost):
    ///   https://learn.microsoft.com/en-us/dotnet/core/native-interop/expose-components-to-com
    ///
    /// IMPORTANT:
    /// - This class must be:
    ///     * public
    ///     * ComVisible(true)
    ///     * have a stable CLSID
    /// - The CLSID must match what the RDP client expects (registry / plugin configuration).
    /// </summary>
    [ComVisible(true)]
    [Guid("D8B80669-C06A-4BD1-9CB1-3B7168C9E3A3")] // Same CLSID as LocalServer variant
    [SupportedOSPlatform("windows10.0.18362")]
    public sealed class RdpInprocPlugin : RdpPluginBase
    {
        #region Constants

        private const string AddInName = "AdvancedRdpPlugin";
        private static string AddInsPath => $@"Software\Microsoft\Terminal Server Client\Default\AddIns\{AddInName}";
        private static string ClsidRootPath => $@"Software\Classes\CLSID\{{{PluginClsid}}}";
        private static string ClsidInprocServerPath => $@"Software\Classes\CLSID\{{{PluginClsid}}}\InprocServer32";
        private const string PluginClsid = "D8B80669-C06A-4BD1-9CB1-3B7168C9E3A3";

        #endregion

        /// <summary>
        /// Prefix used by the shared base class for logging.
        /// Having a distinct prefix makes it trivial to tell
        /// in-proc vs out-of-proc activation apart in logs.
        /// </summary>
        protected override string LogPrefix => "[DvcInproc]";

        /// <summary>
        /// Default constructor called by COM activation.
        ///
        /// COM rules:
        /// - Must be parameterless
        /// - Must not throw (exceptions crossing COM boundaries get translated to HRESULTs)
        ///
        /// The base class constructor wires up logging and initializes shared state,
        /// but does NOT perform COM registration or listener creation.
        /// That work happens later in IWTSPlugin::Initialize.
        /// </summary>
        public RdpInprocPlugin()
            : base(log: LogToDebug)
        {
            LogToDebug("RdpInprocPlugin constructor called");
        }

        /// <summary>
        /// Logging sink used by the in-proc variant.
        ///
        /// Debug.WriteLine is safe here because:
        /// - the RDP client typically has a debugger attached during development
        /// - it avoids file I/O or synchronization inside the RDP client process
        ///
        /// Alternatives for production:
        /// - ETW
        /// - OutputDebugString + external collector
        /// - ring buffer exposed via diagnostics channel
        /// </summary>
        private static void LogToDebug(string message)
        {
            Debug.WriteLine(message);
        }

        #region COM Registration (regsvr32 support)

        /// <summary>
        /// Called by regsvr32.exe when registering this COM DLL.
        /// Matches C++ RegistryHelper::RegisterAddInInprocServer pattern.
        /// 
        /// Registration creates:
        /// 1. AddIns\{name}\Name = "{CLSID}" (for RDP client discovery)
        /// 2. CLSID\{guid}\InprocServer32 = "path\to\dll" (for COM activation)
        /// 3. CLSID\{guid}\InprocServer32\ThreadingModel = "Free" (COM apartment model)
        /// </summary>
        [ComRegisterFunction]
        private static void RegisterServer(Type t)
        {
            LogToDebug("[RdpInprocPlugin] ComRegisterFunction called");

            try
            {
                var assemblyPath = System.Reflection.Assembly.GetExecutingAssembly().Location;
                
                // For .NET COM hosting, we need to register the .comhost.dll, not the managed .dll
                // The comhost.dll is the native shim that loads the .NET runtime and our managed code
                var dllPath = System.IO.Path.ChangeExtension(assemblyPath, ".comhost.dll");
                
                LogToDebug($"[RdpInprocPlugin] Assembly path: {assemblyPath}");
                LogToDebug($"[RdpInprocPlugin] ComHost path: {dllPath}");

                // Try HKLM first (machine-wide), fall back to HKCU if access denied
                bool success = TryRegisterInRoot(Registry.LocalMachine, dllPath);
                if (!success)
                {
                    LogToDebug("[RdpInprocPlugin] HKLM registration failed, falling back to HKCU");
                    success = TryRegisterInRoot(Registry.CurrentUser, dllPath);
                }

                if (!success)
                    throw new InvalidOperationException("Failed to register InprocServer in registry");

                LogToDebug("[RdpInprocPlugin] Registration successful");
            }
            catch (Exception ex)
            {
                LogToDebug($"[RdpInprocPlugin] Registration failed: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Called by regsvr32.exe /u when unregistering this COM DLL.
        /// Matches C++ RegistryHelper::UnregisterAddInInprocServer pattern.
        /// 
        /// Cleans BOTH HKLM and HKCU for thorough cleanup.
        /// </summary>
        [ComUnregisterFunction]
        private static void UnregisterServer(Type t)
        {
            LogToDebug("[RdpInprocPlugin] ComUnregisterFunction called");

            try
            {
                bool hklmOk = TryUnregisterFromRoot(Registry.LocalMachine);
                bool hkcuOk = TryUnregisterFromRoot(Registry.CurrentUser);

                LogToDebug($"[RdpInprocPlugin] Cleanup results: HKLM={hklmOk} HKCU={hkcuOk}");

                if (!hklmOk && !hkcuOk)
                    throw new InvalidOperationException("Failed to unregister from any registry root");

                LogToDebug("[RdpInprocPlugin] Unregistration successful");
            }
            catch (Exception ex)
            {
                LogToDebug($"[RdpInprocPlugin] Unregistration failed: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Attempts registration in the specified registry root.
        /// </summary>
        private static bool TryRegisterInRoot(RegistryKey root, string dllPath)
        {
            try
            {
                LogToDebug($"[RdpInprocPlugin] Registering in {root.Name}");

                // 1) DVC discovery entry for the RDP client
                using (var addInKey = root.CreateSubKey(AddInsPath))
                {
                    if (addInKey == null)
                    {
                        LogToDebug("[RdpInprocPlugin] Failed to create AddIns key");
                        return false;
                    }
                    addInKey.SetValue("Name", $"{{{PluginClsid}}}");
                    LogToDebug($"[RdpInprocPlugin] Created AddIns entry: {AddInsPath}");
                }

                // 2) COM InprocServer32 registration so CoCreateInstance knows what DLL to load
                using (var inprocKey = root.CreateSubKey(ClsidInprocServerPath))
                {
                    if (inprocKey == null)
                    {
                        LogToDebug("[RdpInprocPlugin] Failed to create CLSID InprocServer32 key");
                        return false;
                    }
                    inprocKey.SetValue(null, dllPath); // (Default) = DLL path
                    inprocKey.SetValue("ThreadingModel", "Free"); // COM apartment model
                    LogToDebug($"[RdpInprocPlugin] Created InprocServer32 entry: {ClsidInprocServerPath}");
                }

                return true;
            }
            catch (Exception ex)
            {
                LogToDebug($"[RdpInprocPlugin] Registration failed in {root.Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Attempts unregistration from the specified registry root.
        /// </summary>
        private static bool TryUnregisterFromRoot(RegistryKey root)
        {
            try
            {
                LogToDebug($"[RdpInprocPlugin] Unregistering from {root.Name}");

                bool ok = true;

                // Remove RDP AddIn registration
                try
                {
                    root.DeleteSubKeyTree(AddInsPath, throwOnMissingSubKey: false);
                    LogToDebug($"[RdpInprocPlugin] Removed AddIns entry from {root.Name}");
                }
                catch (Exception ex)
                {
                    LogToDebug($"[RdpInprocPlugin] Failed to remove AddIns from {root.Name}: {ex.Message}");
                    ok = false;
                }

                // Remove COM CLSID registration (entire CLSID tree)
                try
                {
                    root.DeleteSubKeyTree(ClsidRootPath, throwOnMissingSubKey: false);
                    LogToDebug($"[RdpInprocPlugin] Removed CLSID entry from {root.Name}");
                }
                catch (Exception ex)
                {
                    LogToDebug($"[RdpInprocPlugin] Failed to remove CLSID from {root.Name}: {ex.Message}");
                    ok = false;
                }

                return ok;
            }
            catch (Exception ex)
            {
                LogToDebug($"[RdpInprocPlugin] Unregistration failed in {root.Name}: {ex.Message}");
                return false;
            }
        }

        #endregion
    }
}
