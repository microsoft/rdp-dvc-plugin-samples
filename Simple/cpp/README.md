---
languages:
- cpp
products:
- windows
description: "Minimal RDP Dynamic Virtual Channel (DVC) plugin sample using C++20 with three COM activation models and a ping/echo protocol."
urlFragment: rdp-dvc-simple-plugin-cpp
page_type: sample
name: "RDP DVC simple plugin – C++"
---

# RDP DVC Simple Plugin - C++ Implementation

The C++ Simple implementation demonstrates a minimal RDP DVC plugin system using modern C++20:
- **Client Plugin**: Out-of-process COM LocalServer (EXE) implementing `IWTSPlugin`, `IWTSListenerCallback`, and `IWTSVirtualChannelCallback` using `winrt::com_ptr` and RAII
- **Server Application**: Console application running inside RDP sessions, with WTS API (synchronous) and File Handle (async OVERLAPPED) I/O modes
- **Shared Protocol**: A static library providing a lightweight binary ping/echo format with no external dependencies

The server sends ping messages with a 5120-byte payload every second. The client plugin echoes them back. The server measures and logs round-trip time (RTT) for each ping.

## Quick Facts

- Channel: `dvc::sample::simpleplugin`
- CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`
- Client output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-localserver-cpp.exe`
- Server output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-server-cpp.exe`
- Register: client EXE `/register` (per-user, HKCU); `/unregister` to remove
- Server modes: WTS API (default) or `/filehandle` (async OVERLAPPED)
- Interop: protocol compatible with all other Simple implementations

## Contents

| File/folder | Description |
|---|---|
| [`rdp-simple-plugin-protocol/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/cpp/rdp-simple-plugin-protocol) | Protocol definitions (static lib). |
| [`rdp-simple-plugin-client/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/cpp/rdp-simple-plugin-client) | Client-side DVC plugin (COM LocalServer EXE). |
| [`rdp-simple-plugin-server/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/cpp/rdp-simple-plugin-server) | Server-side application (EXE). |
| [`RdpDvcSimple.sln`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/cpp/RdpDvcSimple.sln) | Visual Studio solution file. |
| [`build.ps1`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/cpp/build.ps1) | PowerShell build script. |
| [`README.md`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/cpp/README.md) | This README file. |

## Key Implementation Details

### COM LocalServer in C++

The client uses a COM LocalServer EXE model:
- `RdpPlugin` implements `IWTSPlugin`, `IWTSListenerCallback`, and `IWTSVirtualChannelCallback` using `winrt::implements<>`
- `SimpleClassFactory` is an inline `IClassFactory` that creates `RdpPlugin` instances on demand
- `RegistryHelper` writes per-user (`HKCU`) `LocalServer32` and AddIns registry entries; no admin required
- Each `OnNewChannelConnection` creates a fresh `RdpChannelCallback` instance, supporting multiple concurrent channels

### Server I/O Modes

**WTS API Mode (Default):**
- Synchronous reads via `WTSVirtualChannelRead`
- Single-threaded send-receive loop
- Simpler implementation; good for testing and low-throughput scenarios

**File Handle Mode (`/filehandle`):**
- Asynchronous overlapped I/O using `ReadFile`/`WriteFile` with `OVERLAPPED`
- Separate reader and writer threads using `std::jthread` with `std::stop_token`
- Fragment reassembly handles PDU boundaries before parsing

### Thread Safety

- **Client**: Multi-threaded apartment. COM ref counting handled by `winrt::implements<>` (using `InterlockedIncrement`/`InterlockedDecrement` internally). Each channel callback is independent.
- **Server**: Uses `std::jthread` with `std::stop_token` for cooperative cancellation. `std::mutex` and `std::condition_variable` protect the send queue in file-handle mode. `CancelIoEx` breaks blocking reads on exit.

### Modern C++ Patterns

- C++20 features: `std::jthread`, `std::stop_token`, `std::span`, structured bindings
- RAII throughout: `winrt::com_ptr<>`, `std::unique_ptr<>`, automatic handle cleanup
- No third-party dependencies beyond the Windows SDK and WinRT headers

## Wire Protocol

Messages use a simple binary format (little-endian):

```
Frame: [frameLen:u32][sequenceNumber:u32][utcTicks:i64][payloadLen:u32][payload...]

Where:
- frameLen: Total size of the message (excluding this field)
- sequenceNumber: Incrementing sequence number for tracking
- utcTicks: UTC timestamp in 100ns ticks (Windows FILETIME)
- payloadLen: Size of the payload in bytes
- payload: Deterministic test pattern (0..255 repeating)
```

### PDU Fragmentation

The default payload size is **5120 bytes**, which exceeds the typical RDP channel chunk size (1600 bytes). This demonstrates PDU fragmentation and reassembly:

- Large messages are automatically fragmented by the RDP stack
- Fragments are marked with `CHANNEL_FLAG_FIRST` and `CHANNEL_FLAG_LAST` flags
- File-handle mode reassembles fragments before parsing the complete message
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
    │       ├─> Connects to existing rdp-simple-plugin-localserver-cpp.exe process, OR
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
    ├─> AttachConsole or AllocConsole; install Ctrl+C handler (stop token)
    │
    ├─> OpenChannel("dvc::sample::simpleplugin")
    │       └─> WTSVirtualChannelOpenEx with WTS_CHANNEL_OPTION_DYNAMIC
    │
    ├─> Send ping messages every 1 second
    │       └─> Build frame: [frameLen][seqNum][utcTicks][payloadLen][payload]
    │
    ├─> Receive echo responses
    │       └─> Reassemble PDU fragments if needed (file-handle mode)
    │           └─> Parse complete message once reassembled
    │
    ├─> Calculate and log RTT
    │
    └─> Ctrl+C → stop token signaled → CancelIoEx → CloseChannel, cleanup, exit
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

- **Visual Studio 2022 or later** with Desktop Development with C++ workload
- **Windows SDK 10.0.17763.0 or later**
- **C++20 support** (`/std:c++20` or later)

## Setup

### Using PowerShell Script

```powershell
# Build all projects (Debug, current platform)
.\build.ps1

# Install prerequisites (VS Build Tools via winget)
.\build.ps1 -Install

# Build Release for x64
.\build.ps1 -Configuration Release -Platform x64

# Build for ARM64
.\build.ps1 -Platform ARM64 -Configuration Release

# Build only the client
.\build.ps1 -Project client

# Build only the server
.\build.ps1 -Project server -Configuration Debug

# Clean all outputs
.\build.ps1 -Clean
```

### Using Visual Studio

Open `RdpDvcSimple.sln` in Visual Studio 2022 and build the solution. Output binaries are placed under `bin\<Platform>\<Configuration>\`.

## Running the sample

### 1. Register the Client Plugin

Run on the **RDP client machine** (where the RDP client runs):

```powershell
# Register (per-user, no admin required)
.\bin\x64\Debug\rdp-simple-plugin-localserver-cpp.exe /register

# Unregister
.\bin\x64\Debug\rdp-simple-plugin-localserver-cpp.exe /unregister
```

This creates:
- `HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\SampleRdpSimplePlugin\Name = "{D9B80669-...}"`
- `HKCU\Software\Classes\CLSID\{D9B80669-...}\LocalServer32 = "path\to\rdp-simple-plugin-localserver-cpp.exe"`

### 2. Start the Server

Run **inside the RDP session** (on the remote server):

```powershell
# WTS API mode (default)
.\bin\x64\Debug\rdp-simple-plugin-server-cpp.exe

# File handle mode (overlapped I/O)
.\bin\x64\Debug\rdp-simple-plugin-server-cpp.exe /filehandle
```

### 3. Connect via RDP

After registration, launch the RDP client and connect to the remote session. The DVC channel will be established automatically, and you'll see ping/echo messages in both console windows. Press Ctrl+C or Esc in the server console to exit.

## Interoperability

All language implementations use the same:
- Channel name: `dvc::sample::simpleplugin`
- Wire protocol format
- COM CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`

This means you can mix and match client and server implementations across languages.

## Debugging

### Client Plugin

1. Start the RDP client and connect to the remote server
2. Attach Visual Studio to `rdp-simple-plugin-localserver-cpp.exe`
3. Set breakpoints in `RdpPlugin.cpp` → `OnDataReceived` to observe the echo logic

### Server Application

1. Open `RdpDvcSimple.sln` and press **F5** to run the server under the debugger
2. Set breakpoints in `Main.cpp` within the server project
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
- Ensure Visual Studio 2022 with C++ workload is installed
- Run `.\build.ps1 -Install` to install VS Build Tools via winget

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

### C++ and WinRT
- [C++/WinRT](https://learn.microsoft.com/windows/uwp/cpp-and-winrt-apis/)
- [std::jthread (C++20)](https://en.cppreference.com/w/cpp/thread/jthread)
- [std::stop_token (C++20)](https://en.cppreference.com/w/cpp/thread/stop_token)

### Debugging
- [DebugView](https://learn.microsoft.com/sysinternals/downloads/debugview) - Capture OutputDebugString output
- [Process Monitor](https://learn.microsoft.com/sysinternals/downloads/procmon) - Trace registry and file I/O

## License

See repository root for license information.
