// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32;

[assembly: ComVisible(true)]

namespace Rdp.Plugin.Client.LocalServer
{
    /// <summary>
    /// COM LocalServer for RDP Dynamic Virtual Channel plugin.
    /// Handles registration/unregistration and COM activation.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class Program
    {
        #region Constants

        private const string AddInName = "AdvancedRdpPlugin";
        private static string AddInsPath => $@"Software\Microsoft\Terminal Server Client\Default\AddIns\{AddInName}";
        private static string ClsidRootPath => $@"Software\Classes\CLSID\{RdpPlugin.PluginClsid:B}";
        private static string ClsidLocalServerPath => $@"Software\Classes\CLSID\{RdpPlugin.PluginClsid:B}\LocalServer32";

        #endregion

        #region Main Entry Point

        /// <summary>
        /// Main entry point. Handles command-line registration or runs COM LocalServer.
        /// </summary>
        static int Main(string[] args)
        {
            try
            {
                // Check for registration commands
                if (args.Length > 0)
                {
                    int exitCode = HandleRegistrationArgs(args);
                    if (exitCode >= 0)
                        return exitCode;
                }

                // Run COM LocalServer
                using var server = new LocalServer(Log);
                server.RegisterClass<RdpPlugin>(RdpPlugin.PluginClsid);

                server.Run();
                return 0;
            }
            catch (Exception ex)
            {
                Log($"Fatal error: {ex.Message}");
                return 1;
            }
        }

        #endregion

        #region Command-Line Argument Handling

        /// <summary>
        /// Parses command-line arguments and handles registration/unregistration requests.
        /// </summary>
        /// <returns>Exit code, or -1 to continue to LocalServer mode.</returns>
        static int HandleRegistrationArgs(string[] args)
        {
            bool shouldRegister = false;
            bool shouldUnregister = false;
            bool perUser = true;

            // Parse command line arguments
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i].ToLowerInvariant();

                if (arg == "/register" || arg == "-register")
                {
                    shouldRegister = true;
                }
                else if (arg == "/unregister" || arg == "-unregister")
                {
                    shouldUnregister = true;
                }
                else if (arg == "/machine" || arg == "-machine")
                {
                    perUser = false;
                }
                else if (arg == "-embedding" || arg == "/embedding")
                {
                    // COM runtime is launching this server
                    Log("COM embedding mode requested");
                    return -1; // Continue to LocalServer
                }
                else if (arg == "/help" || arg == "-help" || arg == "/h" || arg == "-h" || arg == "/?" || arg == "-?")
                {
                    Console.WriteLine("Usage: rdp-plugin-client-localserver-csharp.exe [options]");
                    Console.WriteLine();
                    Console.WriteLine("Options:");
                    Console.WriteLine("  /register, -register       Register the plugin (per-user)");
                    Console.WriteLine("  /unregister, -unregister   Unregister the plugin");
                    Console.WriteLine("  /machine, -machine         Use HKLM instead of HKCU (requires admin)");
                    Console.WriteLine("  /help, -help, /?, -?       Show this help message");
                    Console.WriteLine();
                    Console.WriteLine("Note: Both / and - prefixes are supported for all options.");
                    return 0;
                }
                else
                {
                    Console.Error.WriteLine("Usage: rdp-plugin-client-localserver-csharp.exe [/register|/unregister] [/machine]");
                    return 2;
                }
            }

            // Handle registration request
            if (shouldRegister)
            {
                Console.WriteLine($"Registering plugin{(perUser ? " (per-user)" : " (machine)")}...");
                try
                {
                    RegisterAddIn(perUser);
                    Console.WriteLine("Registration successful!");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Registration failed! {ex.Message}");
                    if (!perUser)
                        Console.Error.WriteLine("Try running as administrator.");
                    return 1;
                }
            }

            // Handle unregistration request
            if (shouldUnregister)
            {
                Console.WriteLine($"Unregistering plugin{(perUser ? " (per-user)" : " (machine)")}...");
                try
                {
                    UnregisterAddIn(perUser);
                    Console.WriteLine("Unregistration successful!");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Unregistration failed! {ex.Message}");
                    if (!perUser)
                        Console.Error.WriteLine("Try running as administrator.");
                    return 1;
                }
            }

            return -1; // Continue to LocalServer
        }

        #endregion

        #region Registry Operations

        /// <summary>
        /// Registers the DVC plugin in the registry.
        /// Creates CLSID entry and RDP AddIn entry for RDP client discovery.
        /// 
        /// Registration pattern matches C++ RegistryHelper::RegisterAddInLocalServer:
        /// 1. AddIns\{name}\Name = "{CLSID}" (for RDP client discovery)
        /// 2. CLSID\{guid}\LocalServer32 = "path\to\exe" (for COM activation)
        /// </summary>
        /// <param name="perUser">True for HKCU (no admin), false for HKLM (requires admin).</param>
        static void RegisterAddIn(bool perUser)
        {
            var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName 
                ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
            
            Log($"RegisterAddIn: perUser={perUser}, exePath={exePath}");

            // Try the requested root; if HKLM fails and perUser=false, fall back to HKCU
            bool success = TryRegisterInRoot(perUser ? Registry.CurrentUser : Registry.LocalMachine, exePath);
            
            if (!success && !perUser)
            {
                Log("HKLM registration failed, falling back to HKCU");
                success = TryRegisterInRoot(Registry.CurrentUser, exePath);
            }

            if (!success)
                throw new InvalidOperationException("Failed to register plugin in registry");
        }

        /// <summary>
        /// Attempts registration in the specified registry root.
        /// </summary>
        static bool TryRegisterInRoot(RegistryKey root, string exePath)
        {
            try
            {
                Log($"Registering in {root.Name}");

                // 1) DVC discovery entry for the RDP client
                using (var addInKey = root.CreateSubKey(AddInsPath))
                {
                    if (addInKey == null)
                    {
                        Log("Failed to create AddIns key");
                        return false;
                    }
                    addInKey.SetValue("Name", RdpPlugin.PluginClsid.ToString("B"));
                    Log($"Created AddIns entry: {AddInsPath}");
                }

                // 2) COM LocalServer32 registration so CoCreateInstance can launch the EXE
                using (var clsidKey = root.CreateSubKey(ClsidLocalServerPath))
                {
                    if (clsidKey == null)
                    {
                        Log("Failed to create CLSID LocalServer32 key");
                        return false;
                    }
                    clsidKey.SetValue(null, exePath); // (Default) = EXE path
                    Log($"Created LocalServer32 entry: {ClsidLocalServerPath}");
                }

                return true;
            }
            catch (Exception ex)
            {
                Log($"Registration failed in {root.Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Unregisters the DVC plugin from the registry.
        /// Removes CLSID entry and RDP AddIn entry from BOTH HKLM and HKCU
        /// (to clean up dev/test runs regardless of admin rights).
        /// 
        /// Matches C++ RegistryHelper::UnregisterAddInLocalServer pattern.
        /// </summary>
        /// <param name="perUser">Ignored - always cleans both roots for thorough cleanup.</param>
        static void UnregisterAddIn(bool perUser)
        {
            Log("UnregisterAddIn: cleaning both HKLM and HKCU");

            bool hklmOk = TryUnregisterFromRoot(Registry.LocalMachine);
            bool hkcuOk = TryUnregisterFromRoot(Registry.CurrentUser);

            Log($"Cleanup results: HKLM={hklmOk} HKCU={hkcuOk}");

            if (!hklmOk && !hkcuOk)
                throw new InvalidOperationException("Failed to unregister plugin from any registry root");
        }

        /// <summary>
        /// Attempts unregistration from the specified registry root.
        /// </summary>
        static bool TryUnregisterFromRoot(RegistryKey root)
        {
            try
            {
                Log($"Unregistering from {root.Name}");

                bool ok = true;

                // Remove RDP AddIn registration
                try
                {
                    root.DeleteSubKeyTree(AddInsPath, throwOnMissingSubKey: false);
                    Log($"Removed AddIns entry from {root.Name}");
                }
                catch (Exception ex)
                {
                    Log($"Failed to remove AddIns from {root.Name}: {ex.Message}");
                    ok = false;
                }

                // Remove COM CLSID registration (entire CLSID tree)
                try
                {
                    root.DeleteSubKeyTree(ClsidRootPath, throwOnMissingSubKey: false);
                    Log($"Removed CLSID entry from {root.Name}");
                }
                catch (Exception ex)
                {
                    Log($"Failed to remove CLSID from {root.Name}: {ex.Message}");
                    ok = false;
                }

                return ok;
            }
            catch (Exception ex)
            {
                Log($"Unregistration failed in {root.Name}: {ex.Message}");
                return false;
            }
        }

        #endregion

        #region Logging

        /// <summary>
        /// Logs a message to console (debug) or stderr (release).
        /// </summary>
        static void Log(string message)
        {
#if DEBUG
            Console.WriteLine($"[Program] {message}");
#else
            Console.Error.WriteLine(message);
#endif
        }

        #endregion
    }
}
