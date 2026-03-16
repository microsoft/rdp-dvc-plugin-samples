// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;

namespace Rdp.Plugin.Server;

/// <summary>
/// Entry point for the server-side DVC host application.
/// Opens the PING virtual channel and sends periodic ping packets.
/// </summary>
class Program
{
    static int Main(string[] args)
    {
        Console.WriteLine("ServerDvcHost starting...");
        Console.WriteLine("This application must run inside an RDP session.");

        // Parse command line arguments
        bool useFileHandle = false;
        foreach (var arg in args)
        {
            if (arg.Equals("/filehandle", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-filehandle", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/f", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-f", StringComparison.OrdinalIgnoreCase))
            {
                useFileHandle = true;
                Console.WriteLine("[Program] Using file handle mode (WTSVirtualChannelQuery + ReadFile/WriteFile)");
            }
            else if (arg.Equals("/?", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("-?", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/help", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("-help", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("/h", StringComparison.OrdinalIgnoreCase) ||
                     arg.Equals("-h", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Usage: RdpDvcServer [/filehandle]");
                Console.WriteLine("Options:");
                Console.WriteLine("  /filehandle, /f  Use file handle mode (WTSVirtualChannelQuery + ReadFile/WriteFile)");
                Console.WriteLine("               instead of WTSVirtualChannelRead/Write");
                return 0;
            }
        }

        if (!useFileHandle)
        {
            Console.WriteLine("[Program] Using WTS API mode (WTSVirtualChannelRead/Write)");
        }

        var server = new RdpPluginServerClient(useFileHandle);
        return server.Run();
    }
}
