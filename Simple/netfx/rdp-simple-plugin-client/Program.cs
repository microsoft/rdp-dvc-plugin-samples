// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

// Expose COM-visible types in this assembly.
[assembly: ComVisible(true)]

namespace Rdp.Simple.Plugin.Client
{
    /// <summary>
    /// Entry point for Simple RDP DVC client plugin.
    /// Handles registration/unregistration and runs as COM LocalServer.
    /// 
    /// Usage:
    ///   rdp-simple-plugin-client-csharp-netfx.exe [/register|/unregister] [/machine]
    /// </summary>
    internal static class Program
    {
        static int Main(string[] args)
        {
            Console.WriteLine("RDP DVC Simple Plugin Client (C# .NET Framework)");
            Console.WriteLine(string.Format("CLSID: {0:B}", RdpPlugin.PluginClsid));
            Console.WriteLine();

            try
            {
                // Check for registration commands
                int exitCode = HandleRegistrationArgs(args);
                if (exitCode >= 0)
                    return exitCode;

                // Run COM LocalServer
                using (var server = new COMRegistration.LocalServer(Log))
                {
                    server.RegisterClass<RdpPlugin>(RdpPlugin.PluginClsid);
                    server.Run();
                }

                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(string.Format("Fatal error: {0}", ex.Message));
                return 1;
            }
        }

        /// <summary>
        /// Handles command-line arguments for registration/unregistration.
        /// </summary>
        /// <returns>Exit code, or -1 to continue to LocalServer mode.</returns>
        static int HandleRegistrationArgs(string[] args)
        {
            bool shouldRegister = false;
            bool shouldUnregister = false;
            bool perUser = true;

            foreach (string arg in args)
            {
                string lowerArg = arg.ToLowerInvariant();

                switch (lowerArg)
                {
                    case "/register":
                    case "-register":
                        shouldRegister = true;
                        break;

                    case "/unregister":
                    case "-unregister":
                        shouldUnregister = true;
                        break;

                    case "/machine":
                    case "-machine":
                        perUser = false;
                        break;

                    case "-embedding":
                    case "/embedding":
                        // COM runtime is launching this server
                        Console.WriteLine("[Program] COM embedding mode");
                        return -1;

                    case "/?":
                    case "-?":
                    case "/help":
                    case "-help":
                    case "/h":
                    case "-h":
                        PrintUsage();
                        return 0;

                    default:
                        Console.Error.WriteLine(string.Format("Unknown argument: {0}", arg));
                        PrintUsage();
                        return 2;
                }
            }

            if (shouldRegister)
            {
                Console.WriteLine(string.Format("Registering plugin{0}...", perUser ? " (per-user)" : " (machine)"));
                try
                {
                    string exePath = GetCurrentExePath();
                    RegistryHelper.RegisterLocalServer(RdpPlugin.PluginClsid, exePath, perUser);
                    Console.WriteLine("Registration successful!");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(string.Format("Registration failed: {0}", ex.Message));
                    if (!perUser)
                        Console.Error.WriteLine("Try running as administrator.");
                    return 1;
                }
            }

            if (shouldUnregister)
            {
                Console.WriteLine("Unregistering plugin...");
                try
                {
                    RegistryHelper.UnregisterLocalServer(RdpPlugin.PluginClsid);
                    Console.WriteLine("Unregistration successful!");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(string.Format("Unregistration failed: {0}", ex.Message));
                    return 1;
                }
            }

            return -1; // Continue to LocalServer mode
        }

        static string GetCurrentExePath()
        {
            // Try Process first (more reliable for exe path)
            Process currentProcess = Process.GetCurrentProcess();
            if (currentProcess.MainModule != null && !string.IsNullOrEmpty(currentProcess.MainModule.FileName))
            {
                return currentProcess.MainModule.FileName;
            }

            // Fallback to Assembly location
            return Assembly.GetExecutingAssembly().Location;
        }

        static void PrintUsage()
        {
            Console.WriteLine("Usage: rdp-simple-plugin-client-csharp-netfx.exe [options]");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  /register, -register       Register the plugin (per-user)");
            Console.WriteLine("  /unregister, -unregister   Unregister the plugin");
            Console.WriteLine("  /machine, -machine         Use HKLM instead of HKCU (requires admin)");
            Console.WriteLine("  /help, -help, /?, -?       Show this help message");
            Console.WriteLine();
            Console.WriteLine("Note: Both / and - prefixes are supported for all options.");
            Console.WriteLine("Without arguments, runs as COM LocalServer.");
        }

        static void Log(string message)
        {
            Console.WriteLine(string.Format("[LocalServer] {0}", message));
        }
    }
}
