---
languages:
- csharp
products:
- windows
description: "Minimal RDP Dynamic Virtual Channel (DVC) plugin sample using .NET 8 (C#) with COM LocalServer activation and a ping/echo protocol."
urlFragment: rdp-dvc-simple-plugin-dotnet
page_type: sample
name: "RDP DVC simple plugin – .NET 8"
---

# RDP DVC Simple Plugin - .NET Implementation

The .NET 8 Simple implementation demonstrates a complete RDP DVC plugin system:
- **Client Plugin**: Out-of-process COM LocalServer implemented in C# using `[ComImport]` interfaces and P/Invoke, providing the same activation model as the C++ version
- **Server Application**: Server-side DVC host running inside RDP sessions, with WTS API (synchronous) and File Handle (async overlapped) I/O modes
- **Shared Protocol**: A minimal binary ping/echo protocol with no third-party dependencies, wire-compatible with all other Simple samples

The server sends ping messages with a 5120-byte payload every second. The client plugin echoes them back. The server measures and logs round-trip time (RTT) for each ping.

## Quick Facts

- Channel: `dvc::sample::simpleplugin`
- CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`
- Client output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-client-csharp.exe`
- Server output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-server-csharp.exe`
- Register: client EXE `/register` (per-user); add `/machine` for machine-wide; `/unregister` to remove
- Server modes: WTS API (default) or `/filehandle`
- Interop: protocol compatible with all other Simple implementations

## Contents

| File/folder | Description |
|---|---|
| [`rdp-simple-plugin-protocol/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/dotnet/rdp-simple-plugin-protocol) | Protocol definitions (class library). |
| [`rdp-simple-plugin-client/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/dotnet/rdp-simple-plugin-client) | Client-side DVC plugin (COM LocalServer EXE). |
| [`rdp-simple-plugin-server/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/dotnet/rdp-simple-plugin-server) | Server-side application (EXE). |
| [`RdpDvcSimple.sln`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/dotnet/RdpDvcSimple.sln) | Visual Studio solution file. |
| [`build.ps1`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/dotnet/build.ps1) | PowerShell build script. |
| [`README.md`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/dotnet/README.md) | This README file. |

## Key Implementation Details

### COM Interop via P/Invoke

The client plugin implements COM interfaces using C# interop attributes and P/Invoke:
- `DvcInterfaces.cs` declares `IWTSPlugin`, `IWTSListenerCallback`, and `IWTSVirtualChannelCallback` with `[ComImport]` and `[Guid]` attributes
- `LocalServer.cs` calls `CoRegisterClassObject` via P/Invoke to register the class factory for the out-of-process COM server
- `SimpleClassFactory.cs` implements `IClassFactory` to create `RdpPlugin` instances on demand
- `NativeMethods.cs` contains all WTS API P/Invoke declarations

### Server I/O Modes

**WTS API Mode (Default):**
- Synchronous reads via `WTSVirtualChannelRead` P/Invoke
- Single-threaded send-receive loop
- Simpler implementation; good for testing and low-throughput scenarios

**File Handle Mode (`/filehandle`):**
- Asynchronous overlapped I/O via a `FileStream` wrapping the channel file handle
- Separate `Task`-based reader and writer
- `DvcReassembler` handles PDU fragment reassembly

### Per-Channel Callbacks

Each `OnNewChannelConnection` creates a fresh per-channel callback instance, supporting multiple concurrent channel connections from the same or different server applications running in the same session.

### Differences from the Advanced Implementation

1. **No Protobuf**: Uses simple binary serialization instead of Protocol Buffers
2. **No Render Hints**: No bitmap renderer or render hint management
3. **Simpler Protocol**: Just ping/echo with sequence number, timestamp, and payload
4. **Minimal Dependencies**: No third-party packages required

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
    │       ├─> Connects to existing rdp-simple-plugin-client-csharp.exe process, OR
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
    │       └─> Creates RdpChannelCallback instance per channel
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

- **.NET 8.0 SDK or later**
- **Windows 10/11 or Windows Server 2019+**
- **Visual Studio 2022** (optional, for IDE development)

## Setup

### Using PowerShell Script

```powershell
# Build all projects (Debug, current platform)
.\build.ps1

# Install prerequisites (.NET 8 SDK)
.\build.ps1 -Install

# Build Release for x64
.\build.ps1 -Configuration Release -Platform x64

# Build only the server
.\build.ps1 -Project server

# Clean all outputs
.\build.ps1 -Clean
```

### Using dotnet CLI

```powershell
# Build solution
dotnet build RdpDvcSimple.sln

# Build specific project
dotnet build rdp-simple-plugin-server/rdp-simple-plugin-server.csproj
```

## Running the sample

### 1. Register the Client Plugin

Run on the **RDP client machine** (where the RDP client runs):

```powershell
# Register (per-user, no admin required)
.\bin\x64\Debug\rdp-simple-plugin-client-csharp.exe /register

# Register (machine-wide, requires admin)
.\bin\x64\Debug\rdp-simple-plugin-client-csharp.exe /register /machine

# Unregister
.\bin\x64\Debug\rdp-simple-plugin-client-csharp.exe /unregister
```

### 2. Start the Server

Run **inside the RDP session** (on the remote server):

```powershell
# WTS API mode (default)
.\bin\x64\Debug\rdp-simple-plugin-server-csharp.exe

# File handle mode (overlapped I/O)
.\bin\x64\Debug\rdp-simple-plugin-server-csharp.exe /filehandle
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
2. Attach Visual Studio to `rdp-simple-plugin-client-csharp.exe`
3. Set breakpoints in `RdpPlugin.cs` → `OnDataReceived` to observe the echo logic

### Server Application

1. Open `RdpDvcSimple.sln` and press **F5** to run the server under the debugger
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
- Ensure .NET 8.0 SDK is installed
- Run `dotnet restore` if packages are missing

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
