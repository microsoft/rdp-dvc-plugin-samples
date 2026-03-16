---
languages:
- csharp
products:
- windows
description: "Minimal RDP Dynamic Virtual Channel (DVC) plugin sample using .NET Framework 4.8 (C#) with COM LocalServer activation and a ping/echo protocol."
urlFragment: rdp-dvc-simple-plugin-netfx
page_type: sample
name: "RDP DVC simple plugin – .NET Framework"
---

# RDP DVC Simple Plugin - .NET Framework Implementation

The .NET Framework 4.8 Simple implementation demonstrates a complete RDP DVC plugin system targeting the legacy .NET Framework runtime:
- **Client Plugin**: Out-of-process COM LocalServer implemented in C# using `[ComImport]` interfaces and P/Invoke, matching the structure of the .NET 8 implementation
- **Server Application**: Server-side DVC host running inside RDP sessions, with WTS API (synchronous) and File Handle (async overlapped) I/O modes
- **Shared Protocol**: A minimal binary ping/echo protocol, wire-compatible with all other Simple samples

The server sends ping messages with a 5120-byte payload every second. The client plugin echoes them back. The server measures and logs round-trip time (RTT) for each ping.

## Quick Facts

- Channel: `dvc::sample::simpleplugin`
- CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`
- Client output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-client-csharp-netfx.exe`
- Server output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-server-csharp-netfx.exe`
- Register: client EXE `/register` (per-user); add `/machine` for machine-wide; `/unregister` to remove
- Server modes: WTS API (default) or `/filehandle`
- Interop: protocol compatible with all other Simple implementations

## Contents

| File/folder | Description |
|---|---|
| [`rdp-simple-plugin-protocol/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/netfx/rdp-simple-plugin-protocol) | Protocol definitions (class library). |
| [`rdp-simple-plugin-client/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/netfx/rdp-simple-plugin-client) | Client-side DVC plugin (COM LocalServer EXE). |
| [`rdp-simple-plugin-server/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/netfx/rdp-simple-plugin-server) | Server-side application (EXE). |
| [`RdpDvcSimpleNetFx.sln`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/netfx/RdpDvcSimpleNetFx.sln) | Visual Studio solution file. |
| [`build.ps1`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/netfx/build.ps1) | PowerShell build script. |
| [`README.md`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/netfx/README.md) | This README file. |

## Key Implementation Details

### COM Interop via P/Invoke

The client plugin implements COM interfaces using C# interop attributes and P/Invoke:
- `DvcInterfaces.cs` declares `IWTSPlugin`, `IWTSListenerCallback`, and `IWTSVirtualChannelCallback` with `[ComImport]` and `[Guid]` attributes
- `COMRegistration/LocalServer.cs` calls `CoRegisterClassObject` via P/Invoke to register the class factory
- `COMRegistration/SimpleClassFactory.cs` implements `IClassFactory` to create `RdpPlugin` instances on demand

### Server I/O Modes

**WTS API Mode (Default):**
- Synchronous reads via `WTSVirtualChannelRead` P/Invoke
- Single-threaded send-receive loop
- Simpler implementation; good for testing and low-throughput scenarios

**File Handle Mode (`/filehandle`):**
- Asynchronous overlapped I/O via a `FileStream` wrapping the channel file handle
- `DvcReassembler` handles PDU fragment reassembly

### Per-Channel Callbacks

Each `OnNewChannelConnection` creates a fresh per-channel callback instance, supporting multiple concurrent channel connections from the same or different server applications running in the same session.

### Differences from the .NET 8 Implementation

1. **Target Framework**: .NET Framework 4.8 instead of .NET 8.0
2. **Syntax**: Uses traditional C# syntax (no file-scoped namespaces, no nullable reference types)
3. **String Formatting**: Uses `string.Format()` instead of string interpolation
4. **Output Names**: Binaries have `-netfx` suffix (e.g., `rdp-simple-plugin-server-csharp-netfx.exe`)

## Wire Protocol

Messages use a simple binary format (little-endian):

```
Frame: [frameLen:u32][sequenceNumber:u32][utcTicks:i64][payloadLen:u32][payload...]

Where:
- frameLen: Total size of the message (excluding this field)
- sequenceNumber: Incrementing sequence number for tracking
- utcTicks: UTC timestamp in 100ns ticks (DateTime.UtcNow.Ticks)
- payloadLen: Size of the payload in bytes
- payload: Deterministic test pattern (0..255 repeating)
```

### PDU Fragmentation

The default payload size is **5120 bytes**, which exceeds the typical RDP channel chunk size (~1600 bytes). This demonstrates PDU fragmentation and reassembly:

- Large messages are automatically fragmented by the RDP stack
- Fragments are marked with `CHANNEL_FLAG_FIRST` and `CHANNEL_FLAG_LAST` flags
- The `DvcReassembler` class handles reassembly for file-handle mode
- WTS API mode (`WTSVirtualChannelRead`) handles reassembly automatically

See [CHANNEL_PDU_HEADER](https://learn.microsoft.com/en-us/windows/win32/api/pchannel/ns-pchannel-channel_pdu_header) for details on the fragmentation protocol.

## Architecture

### Client Plugin Flow

```
RDP Client
    │
    ├─> Reads AddIns registry for plugin CLSID {D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}
    │       └─> HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\SampleRdpSimplePlugin\Name
    │
    ├─> Calls CoCreateInstance with CLSID
    │       └─> COM looks up LocalServer32 registry path
    │           └─> HKCU\Software\Classes\CLSID\{...}\LocalServer32
    │
    ├─> COM SCM either:
    │       ├─> Connects to existing rdp-simple-plugin-client-csharp-netfx.exe process, OR
    │       └─> Launches new process with registered executable path
    │
    ├─> Process calls CoRegisterClassObject to publish IClassFactory
    │
    ├─> COM calls IClassFactory::CreateInstance → returns IWTSPlugin
    │
    ├─> RDP client calls IWTSPlugin::Initialize
    │       └─> CreateListener("dvc::sample::simpleplugin")
    │
    ├─> Server opens channel from remote session
    │
    ├─> IWTSListenerCallback::OnNewChannelConnection
    │       └─> Creates per-channel callback instance
    │
    ├─> Server sends data via DVC
    │
    ├─> IWTSVirtualChannelCallback::OnDataReceived
    │       └─> Parse framed ping message
    │           └─> Echo all bytes back via IWTSVirtualChannel::Write
    │
    └─> IWTSPlugin::Terminated → cleanup
```

### Server Application Flow

```
RDP Session (remote machine)
    │
    ├─> OpenChannel("dvc::sample::simpleplugin")
    │       └─> WTSVirtualChannelOpenEx with WTS_CHANNEL_OPTION_DYNAMIC
    │
    ├─> Send ping messages every 1 second
    │       └─> Build frame: [frameLen][seqNum][utcTicks][payloadLen][payload]
    │
    ├─> Receive echo responses
    │       └─> DvcReassembler handles PDU fragmentation
    │           └─> Parse complete message once reassembled
    │
    ├─> Calculate and log RTT
    │
    └─> Ctrl+C → CloseChannel, cleanup, exit
```

### Protocol Message Flow

```
Server                                         Client Plugin
  │                                                 │
  ├─ BuildPingFrame(seq=1, payload=5120 bytes)      │
  ├─ WTSVirtualChannelWrite ──────────────────────> │
  │                                                 ├─ OnDataReceived
  │                                                 ├─ Parse PingMessage
  │                                                 └─ Echo bytes back
  │ <────────────────────────────────────────────── │
  ├─ Parse echo response                            │
  ├─ Calculate RTT                                  │
  └─ Log "Ping#1 payload=5120 rttMs=12.34"          │
```

## Prerequisites

- **.NET Framework 4.8 Developer Pack**
- **Windows 10/11 or Windows Server 2019+**
- **Visual Studio 2019/2022** with ".NET desktop development" workload (required; MSBuild for .NET Framework)

## Setup

### Using PowerShell Script

```powershell
# Build all projects (Debug, auto-detects platform)
.\build.ps1

# Install prerequisites (.NET Framework 4.8 Developer Pack)
.\build.ps1 -Install

# Build for specific platform
.\build.ps1 -Platform x64
.\build.ps1 -Platform ARM64
.\build.ps1 -Platform x86

# Build Release
.\build.ps1 -Configuration Release -Platform x64

# Build only the server
.\build.ps1 -Project server

# Clean all outputs
.\build.ps1 -Clean

# Force rebuild
.\build.ps1 -Force
```

### Using dotnet CLI

```powershell
# Build solution (x64)
dotnet build RdpDvcSimpleNetFx.sln -p:Platform=x64

# Build specific project (ARM64)
dotnet build rdp-simple-plugin-server/rdp-simple-plugin-server.csproj -p:Platform=ARM64
```

### Using Visual Studio

Open `RdpDvcSimpleNetFx.sln` in Visual Studio 2019/2022 and build.

## Running the sample

### 1. Register the Client Plugin

Run on the **RDP client machine** (where the RDP client runs):

```powershell
# Register (per-user, no admin required)
.\bin\x64\Debug\rdp-simple-plugin-client-csharp-netfx.exe /register

# Register (machine-wide, requires admin)
.\bin\x64\Debug\rdp-simple-plugin-client-csharp-netfx.exe /register /machine

# Unregister
.\bin\x64\Debug\rdp-simple-plugin-client-csharp-netfx.exe /unregister
```

### 2. Start the Server

Run **inside the RDP session** (on the remote server):

```powershell
# WTS API mode (default)
.\bin\x64\Debug\rdp-simple-plugin-server-csharp-netfx.exe

# File handle mode (overlapped I/O)
.\bin\x64\Debug\rdp-simple-plugin-server-csharp-netfx.exe /filehandle
```

### 3. Connect via RDP

After registration, launch the RDP client and connect to the remote session. The DVC channel will be established automatically, and you'll see ping/echo messages in both console windows.

## Interoperability

All language implementations use the same:
- Channel name: `dvc::sample::simpleplugin`
- Wire protocol format
- COM CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`

This means you can mix and match client and server implementations across languages.

## Debugging

### Client Plugin

1. Start the RDP client and connect to the remote server
2. Attach Visual Studio to `rdp-simple-plugin-client-csharp-netfx.exe`
3. Set breakpoints in `RdpPlugin.cs` → `OnDataReceived` to observe the echo logic

For non-interactive capture, use [DebugView](https://learn.microsoft.com/sysinternals/downloads/debugview) to capture `OutputDebugString` output from the plugin process without attaching a debugger.

### Server Application

1. Open `RdpDvcSimpleNetFx.sln` and press **F5** to run the server under the debugger
2. Set breakpoints in `SimpleServer.cs`
3. Connect with the RDP client and observe ping/echo messages

### Common Issues

**Plugin not loaded:**
- Verify `HKCU\Software\Classes\CLSID\{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}\LocalServer32` points to the correct EXE
- Check Windows Event Viewer → Application for COM activation errors

**Channel not opening:**
- Must run inside an active RDP session, not the local console
- Confirm the RDP client has established the connection before starting the server

## Troubleshooting

### Channel not opening
- Verify the plugin is registered in the registry
- Check if the RDP client is loading the plugin (use Process Monitor)
- Ensure the server is running inside the RDP session

### Server fails to open channel
- Must run inside an RDP session (not local console)
- Check WTSVirtualChannelOpenEx error code
- Try `/filehandle` mode if WTS API mode fails

### Build errors
- Ensure .NET Framework 4.8 Developer Pack is installed
- Ensure Visual Studio 2019/2022 with ".NET desktop development" workload

## Next steps

### RDP Virtual Channels
- [Terminal Services Virtual Channels](https://learn.microsoft.com/windows/win32/termserv/terminal-services-virtual-channels)
- [IWTSPlugin Interface](https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsplugin)
- [IWTSListenerCallback Interface](https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtslistenercallback)
- [IWTSVirtualChannelCallback Interface](https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsvirtualchannelcallback)
- [IWTSVirtualChannel Interface](https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsvirtualchannel)
- [WTSVirtualChannelOpenEx](https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelopenex)
- [WTSVirtualChannelRead](https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelread)
- [WTSVirtualChannelWrite](https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelwrite)
- [DVC Plug-in Registration](https://learn.microsoft.com/windows/win32/termserv/dvc-plug-in-registration)

### COM Development
- [Component Object Model (COM)](https://learn.microsoft.com/windows/win32/com/component-object-model--com--portal)
- [Out-of-Process Servers](https://learn.microsoft.com/windows/win32/com/out-of-process-server-implementation-helpers)
- [Registering COM Servers](https://learn.microsoft.com/windows/win32/com/registering-com-servers)
- [CoRegisterClassObject](https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject)

### .NET Interop
- [P/Invoke in .NET](https://learn.microsoft.com/dotnet/standard/native-interop/pinvoke)
- [COM Interop in .NET](https://learn.microsoft.com/dotnet/standard/native-interop/cominterop)

### Debugging
- [DebugView](https://learn.microsoft.com/sysinternals/downloads/debugview) - Capture OutputDebugString output
- [Process Monitor](https://learn.microsoft.com/sysinternals/downloads/procmon) - Trace registry and file I/O

## License

See repository root for license information.
