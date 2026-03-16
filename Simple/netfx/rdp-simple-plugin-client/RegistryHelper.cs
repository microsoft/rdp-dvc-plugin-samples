// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using Microsoft.Win32;

namespace Rdp.Simple.Plugin.Client
{
    /// <summary>
    /// Helper for COM LocalServer registration/unregistration.
    /// 
    /// Registry structure for LocalServer:
    /// - HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\{name}\Name = "{CLSID}"
    /// - HKCU\Software\Classes\CLSID\{guid}\LocalServer32 = "path\to\exe.exe"
    /// </summary>
    internal static class RegistryHelper
    {
        private const string AddInName = "SampleRdpSimplePlugin";

        /// <summary>
        /// Registers the DVC plugin in the registry for LocalServer activation.
        /// </summary>
        /// <param name="clsid">The CLSID to register.</param>
        /// <param name="exePath">Full path to the executable.</param>
        /// <param name="perUser">True for HKCU (no admin), false for HKLM (requires admin).</param>
        public static void RegisterLocalServer(Guid clsid, string exePath, bool perUser)
        {
            RegistryKey root = perUser ? Registry.CurrentUser : Registry.LocalMachine;
            string addInsPath = string.Format(@"Software\Microsoft\Terminal Server Client\Default\AddIns\{0}", AddInName);
            string clsidLocalServerPath = string.Format(@"Software\Classes\CLSID\{0:B}\LocalServer32", clsid);

            Console.WriteLine("[RegistryHelper] Registering LocalServer:");
            Console.WriteLine(string.Format("  Root: {0}", perUser ? "HKCU" : "HKLM"));
            Console.WriteLine(string.Format("  CLSID: {0:B}", clsid));
            Console.WriteLine(string.Format("  ExePath: {0}", exePath));

            // 1) DVC discovery entry for the RDP client
            using (RegistryKey addInKey = root.CreateSubKey(addInsPath))
            {
                if (addInKey == null)
                    throw new InvalidOperationException(string.Format("Failed to create registry key: {0}", addInsPath));
                addInKey.SetValue("Name", clsid.ToString("B"));
                Console.WriteLine(string.Format("  Created AddIns entry: {0}", addInsPath));
            }

            // 2) COM LocalServer32 registration so CoCreateInstance can launch the EXE
            using (RegistryKey clsidKey = root.CreateSubKey(clsidLocalServerPath))
            {
                if (clsidKey == null)
                    throw new InvalidOperationException(string.Format("Failed to create registry key: {0}", clsidLocalServerPath));
                clsidKey.SetValue(null, exePath); // (Default) = EXE path
                Console.WriteLine(string.Format("  Created LocalServer32 entry: {0}", clsidLocalServerPath));
            }

            Console.WriteLine("[RegistryHelper] Registration complete.");
        }

        /// <summary>
        /// Unregisters the DVC plugin from the registry.
        /// Removes entries from both HKLM and HKCU for thorough cleanup.
        /// </summary>
        /// <param name="clsid">The CLSID to unregister.</param>
        public static void UnregisterLocalServer(Guid clsid)
        {
            Console.WriteLine("[RegistryHelper] Unregistering LocalServer:");
            Console.WriteLine(string.Format("  CLSID: {0:B}", clsid));

            string addInsPath = string.Format(@"Software\Microsoft\Terminal Server Client\Default\AddIns\{0}", AddInName);
            string clsidRootPath = string.Format(@"Software\Classes\CLSID\{0:B}", clsid);

            // Clean both roots
            TryUnregisterFromRoot(Registry.LocalMachine, addInsPath, clsidRootPath);
            TryUnregisterFromRoot(Registry.CurrentUser, addInsPath, clsidRootPath);

            Console.WriteLine("[RegistryHelper] Unregistration complete.");
        }

        private static void TryUnregisterFromRoot(
            RegistryKey root,
            string addInsPath,
            string clsidRootPath)
        {
            string rootName = root == Registry.LocalMachine ? "HKLM" : "HKCU";

            try
            {
                root.DeleteSubKeyTree(addInsPath, false);
                Console.WriteLine(string.Format("  Removed AddIns entry from {0}", rootName));
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("  Failed to remove AddIns from {0}: {1}", rootName, ex.Message));
            }

            try
            {
                root.DeleteSubKeyTree(clsidRootPath, false);
                Console.WriteLine(string.Format("  Removed CLSID entry from {0}", rootName));
            }
            catch (Exception ex)
            {
                Console.WriteLine(string.Format("  Failed to remove CLSID from {0}: {1}", rootName, ex.Message));
            }
        }
    }
}
