// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;

namespace Rdp.Simple.Plugin.Server
{
    /// <summary>
    /// Entry point for Simple DVC server.
    /// Matches C++ main() in Simple\cpp\rdp-simple-plugin-server\Main.cpp.
    /// </summary>
    internal static class Program
    {
        static int Main(string[] args)
        {
            Console.WriteLine("RDP DVC Simple Plugin Server (C# .NET Framework)");
            Console.WriteLine("This application must run inside an RDP session.");
            Console.WriteLine();

            bool useFileHandle = false;

            foreach (var arg in args)
            {
                if (arg.Equals("/filehandle", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-filehandle", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("/f", StringComparison.OrdinalIgnoreCase) ||
                    arg.Equals("-f", StringComparison.OrdinalIgnoreCase))
                {
                    useFileHandle = true;
                    Console.WriteLine("File-handle mode enabled");
                }
                else if (arg.Equals("/?", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("-?", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/help", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("-help", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("/h", StringComparison.OrdinalIgnoreCase) ||
                         arg.Equals("-h", StringComparison.OrdinalIgnoreCase))
                {
                    PrintUsage();
                    return 0;
                }
            }

            if (!useFileHandle)
            {
                Console.WriteLine("Using WTS API mode (default)");
            }

            var server = new SimpleServer(useFileHandle);
            return server.Run();
        }

        static void PrintUsage()
        {
            Console.WriteLine("Usage: rdp-simple-plugin-server-csharp-netfx.exe [options]");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  /filehandle, /f   Use file handle mode (ReadFile/WriteFile)");
            Console.WriteLine("                instead of WTS API mode (default)");
            Console.WriteLine("  /help         Show this help message");
        }
    }
}
