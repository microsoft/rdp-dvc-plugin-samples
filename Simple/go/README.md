---
languages:
- go
products:
- windows
description: "Minimal RDP Dynamic Virtual Channel (DVC) plugin sample using Go with manual COM vtable construction and a ping/echo protocol."
urlFragment: rdp-dvc-simple-plugin-go
page_type: sample
name: "RDP DVC simple plugin – Go"
---

# RDP DVC Simple Plugin - Go Implementation

The Go Simple implementation demonstrates a complete RDP DVC plugin system implemented entirely in Go without any external COM libraries:
- **Client Plugin**: Out-of-process COM LocalServer built in pure Go using manual vtable construction via `syscall.NewCallback`, implementing `IWTSPlugin`, `IWTSListenerCallback`, and `IWTSVirtualChannelCallback`
- **Server Application**: Server-side DVC host running inside RDP sessions using the WTS API
- **Shared Protocol**: A minimal binary ping/echo protocol, wire-compatible with all other Simple samples

The server sends ping messages with a 5120-byte payload every second. The client plugin echoes them back. The server measures and logs round-trip time (RTT) for each ping.

## Quick Facts

- Channel: `dvc::sample::simpleplugin`
- CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`
- Client output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-client-go.exe`
- Server output: `bin/<Platform>/<Configuration>/rdp-simple-plugin-server-go.exe`
- Register: client EXE `/register` (per-user); add `/machine` for machine-wide; `/unregister` to remove
- Server modes: WTS API (sync) or `/filehandle` (OVERLAPPED)
- Interop: protocol compatible with all other Simple implementations

## Contents

| File/folder | Description |
|---|---|
| [`rdp-simple-plugin-protocol/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/go/rdp-simple-plugin-protocol) | Protocol definitions (Go module). |
| [`rdp-simple-plugin-client/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/go/rdp-simple-plugin-client) | Client-side DVC plugin (COM LocalServer EXE). |
| [`rdp-simple-plugin-server/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/go/rdp-simple-plugin-server) | Server-side application (EXE). |
| [`go.work`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/go/go.work) | Go workspace configuration. |
| [`build.ps1`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/go/build.ps1) | PowerShell build script. |
| [`README.md`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/go/README.md) | This README file. |

## Key Implementation Details

### Manual COM Vtables in Go

Go doesn't have native COM support, so this implementation builds COM interfaces manually using vtables and `syscall.NewCallback`. Each source file has a specific role:

- **`com.go`**: Fundamental COM types (`HRESULT`, `S_OK`, `E_NOINTERFACE`, `guidEqual`)
- **`iunknown.go`**: `IUnknownVtbl` three-method vtable, `cast[T]` generic helper, `releaseIfNotNil`
- **`com_server.go`**: `IClassFactory`, lock count lifecycle (`incLock`/`decLock`), `GetMessageW` loop, `CoRegisterClassObject`
- **`wts_interfaces.go`**: WTS interface IIDs, vtable structs we implement, wrapper structs for RDP client objects
- **`plugin.go`**: `RdpPlugin` implementing `IWTSPlugin` + `IWTSListenerCallback`; `ChannelCallback` per-channel

COM objects follow the "view" pattern — a single Go object exposes multiple COM interface pointers:
```
┌─────────────────┐
│ Vtbl pointer    │ ──► ┌─────────────────────┐
├─────────────────┤     │ QueryInterface ptr  │
│ Obj *RealObject │     │ AddRef ptr          │
└─────────────────┘     │ Release ptr         │
                        │ ... more methods    │
                        └─────────────────────┘
```
Global singleton vtables are allocated once and never freed (prevents GC issues). Callbacks receive `this` as first arg, cast back to the view struct, and extract the real Go object.

### Key Differences from Other Implementations

1. **Manual COM Vtables**: Implements COM interfaces using explicit vtable structs with `syscall.NewCallback` (no go-ole dependency)
2. **No Multiple Inheritance**: Uses "view" structs to expose different COM interface pointers from the same object
3. **Output Names**: Binaries have `-go` suffix (e.g., `rdp-simple-plugin-server-go.exe`)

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

The default payload size is **5120 bytes**, which exceeds the typical RDP channel chunk size (~1600 bytes). This demonstrates PDU fragmentation and reassembly:

- Large messages are automatically fragmented by the RDP stack
- Fragments are marked with `CHANNEL_FLAG_FIRST` and `CHANNEL_FLAG_LAST` flags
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
    │       ├─> Connects to existing rdp-simple-plugin-client-go.exe process, OR
    │       └─> Launches new process with registered executable path
    │
    ├─> Process calls CoRegisterClassObject to publish IClassFactory
    │       └─> IClassFactory vtable built with syscall.NewCallback
    │
    ├─> COM calls IClassFactory::CreateInstance → returns IWTSPlugin
    │
    ├─> RDP client calls IWTSPlugin::Initialize
    │       └─> CreateListener("dvc::sample::simpleplugin")
    │
    ├─> Server opens channel from remote session
    │
    ├─> IWTSListenerCallback::OnNewChannelConnection
    │       └─> Creates ChannelCallback instance per channel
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
    ├─> Receive echo responses via WTSVirtualChannelRead
    │       └─> Parse complete message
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

- **Go 1.21 or later**
- **Windows 10/11 or Windows Server 2016+**
- **Visual Studio 2022** with C++ workload (MSVC linker required for Go on Windows)

Install Go via winget:
```powershell
winget install GoLang.Go
# or:
.\build.ps1 -Install
```

## Setup

### Using PowerShell Script

```powershell
# Build all projects (Debug, current platform)
.\build.ps1

# Build Release for x64
.\build.ps1 -Configuration Release -Platform x64

# Build for ARM64
.\build.ps1 -Platform ARM64 -Configuration Release

# Build only the server
.\build.ps1 -Project server

# Clean build artifacts
.\build.ps1 -Clean

# Install prerequisites (Go via winget)
.\build.ps1 -Install

# Force rebuild
.\build.ps1 -Force
```

### Using go build

```powershell
# Build client
cd rdp-simple-plugin-client
go build -o ../bin/x64/Debug/rdp-simple-plugin-client-go.exe .

# Build server
cd ../rdp-simple-plugin-server
go build -o ../bin/x64/Debug/rdp-simple-plugin-server-go.exe .
```

## Running the sample

### 1. Register the Client Plugin

Run on the **RDP client machine** (where the RDP client runs):

```powershell
# Register (per-user, no admin required)
.\bin\x64\Debug\rdp-simple-plugin-client-go.exe /register

# Register (machine-wide, requires admin)
.\bin\x64\Debug\rdp-simple-plugin-client-go.exe /register /machine

# Unregister
.\bin\x64\Debug\rdp-simple-plugin-client-go.exe /unregister
```

### 2. Start the Server

Run **inside the RDP session** (on the remote server):

```powershell
# WTS API mode (default)
.\bin\x64\Debug\rdp-simple-plugin-server-go.exe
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
2. Use [DebugView](https://learn.microsoft.com/sysinternals/downloads/debugview) to capture `OutputDebugString` output from `rdp-simple-plugin-client-go.exe`
3. For step-through debugging, attach WinDbg to the running process (Go produces native PDB-compatible debug info with `-gcflags "all=-N -l"`)

### Server Application

1. Build with debug flags: `go build -gcflags "all=-N -l" -o ...`
2. Run the server and observe console output for ping/echo messages
3. Use `fmt.Println` or `log` statements to add extra tracing

### Common Issues

**Plugin not loaded:**
- Verify `HKCU\Software\Classes\CLSID\{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}\LocalServer32` points to the correct EXE
- Check Windows Event Viewer → Application for COM activation errors
- Use [Process Monitor](https://learn.microsoft.com/sysinternals/downloads/procmon) to trace registry access by the RDP client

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

### Build errors
- Ensure Go 1.21+ is installed
- Run `go mod tidy` in each project directory if dependencies are missing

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

### Go on Windows
- [Go syscall package](https://pkg.go.dev/syscall)
- [golang.org/x/sys/windows](https://pkg.go.dev/golang.org/x/sys/windows)

### Debugging
- [DebugView](https://learn.microsoft.com/sysinternals/downloads/debugview) - Capture OutputDebugString output
- [Process Monitor](https://learn.microsoft.com/sysinternals/downloads/procmon) - Trace registry and file I/O

## License

See repository root for license information.
