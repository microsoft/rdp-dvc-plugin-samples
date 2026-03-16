// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;

namespace Rdp.Simple.Plugin.Client;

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
    public static void RegisterLocalServer(Guid clsid, string exePath, bool perUser = true)
    {
        var root = perUser ? Microsoft.Win32.Registry.CurrentUser : Microsoft.Win32.Registry.LocalMachine;
        string addInsPath = $@"Software\Microsoft\Terminal Server Client\Default\AddIns\{AddInName}";
        string clsidLocalServerPath = $@"Software\Classes\CLSID\{clsid:B}\LocalServer32";

        Console.WriteLine($"[RegistryHelper] Registering LocalServer:");
        Console.WriteLine($"  Root: {(perUser ? "HKCU" : "HKLM")}");
        Console.WriteLine($"  CLSID: {clsid:B}");
        Console.WriteLine($"  ExePath: {exePath}");

        // 1) DVC discovery entry for the RDP client
        using (var addInKey = root.CreateSubKey(addInsPath))
        {
            if (addInKey == null)
                throw new InvalidOperationException($"Failed to create registry key: {addInsPath}");
            addInKey.SetValue("Name", clsid.ToString("B"));
            Console.WriteLine($"  Created AddIns entry: {addInsPath}");
        }

        // 2) COM LocalServer32 registration so CoCreateInstance can launch the EXE
        using (var clsidKey = root.CreateSubKey(clsidLocalServerPath))
        {
            if (clsidKey == null)
                throw new InvalidOperationException($"Failed to create registry key: {clsidLocalServerPath}");
            clsidKey.SetValue(null, exePath); // (Default) = EXE path
            Console.WriteLine($"  Created LocalServer32 entry: {clsidLocalServerPath}");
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
        Console.WriteLine($"  CLSID: {clsid:B}");

        string addInsPath = $@"Software\Microsoft\Terminal Server Client\Default\AddIns\{AddInName}";
        string clsidRootPath = $@"Software\Classes\CLSID\{clsid:B}";

        // Clean both roots
        TryUnregisterFromRoot(Microsoft.Win32.Registry.LocalMachine, addInsPath, clsidRootPath);
        TryUnregisterFromRoot(Microsoft.Win32.Registry.CurrentUser, addInsPath, clsidRootPath);

        Console.WriteLine("[RegistryHelper] Unregistration complete.");
    }

    private static void TryUnregisterFromRoot(
        Microsoft.Win32.RegistryKey root,
        string addInsPath,
        string clsidRootPath)
    {
        string rootName = root == Microsoft.Win32.Registry.LocalMachine ? "HKLM" : "HKCU";

        try
        {
            root.DeleteSubKeyTree(addInsPath, throwOnMissingSubKey: false);
            Console.WriteLine($"  Removed AddIns entry from {rootName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Failed to remove AddIns from {rootName}: {ex.Message}");
        }

        try
        {
            root.DeleteSubKeyTree(clsidRootPath, throwOnMissingSubKey: false);
            Console.WriteLine($"  Removed CLSID entry from {rootName}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Failed to remove CLSID from {rootName}: {ex.Message}");
        }
    }
}
