---
languages:
- javascript
- typescript
- cpp
products:
- windows
description: "Minimal RDP Dynamic Virtual Channel (DVC) plugin sample using Electron with native C++ addons and a ping/echo protocol."
urlFragment: rdp-dvc-simple-plugin-electron
page_type: sample
name: "RDP DVC simple plugin – Electron"
---

# RDP DVC Simple Plugin - Electron Implementation

The Electron Simple implementation demonstrates a complete RDP DVC plugin system with a graphical control panel:
- **Client Plugin**: COM LocalServer (add-in name `SampleRdpSimplePlugin`) that the RDP client activates; implemented as a native C++ addon (`rdp_dvc_client.node`) loaded by the Electron main process
- **Server Application**: Runs inside the RDP session via a native C++ addon (`rdp_dvc_server.node`), supporting WTS and File Handle modes with 5120-byte ping payloads
- **Shared Protocol**: Implemented in the `native/common/` C++ sources, wire-compatible with all other Simple samples

The server sends ping messages with a 5120-byte payload every second. The client plugin echoes them back. The server measures and logs round-trip time (RTT) for each ping, displayed in the app's log panel.

## Quick Facts

- Channel: `dvc::sample::simpleplugin`
- CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`
- App binary (packaged): `bin/<arch>/<config>/rdp-dvc-simple-electron.exe` (loads `rdp_dvc_client.node` / `rdp_dvc_server.node` from `build/Release`)
- Register: launch the app and click **Register Plugin** (HKCU AddIns + CLSID entries)
- Server modes: WTS (default) or File Handle (select in UI before starting server)
- Interop: protocol compatible with all other Simple implementations

## Contents

| File/folder | Description |
|---|---|
| [`native/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/electron/native) | Native C++ addon sources (client and server). |
| [`src/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/electron/src) | Electron main process, preload, and renderer TypeScript sources. |
| [`scripts/`](https://github.com/microsoft/rdp-dvc-plugin-samples/tree/main/Simple/electron/scripts) | Native addon build helper scripts. |
| [`binding.gyp`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/electron/binding.gyp) | Node-API addon build configuration. |
| [`package.json`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/electron/package.json) | npm scripts and dependencies. |
| [`build.ps1`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/electron/build.ps1) | PowerShell build/package script. |
| [`README.md`](https://github.com/microsoft/rdp-dvc-plugin-samples/blob/main/Simple/electron/README.md) | This README file. |

## Key Implementation Details

### Native Addons via node-addon-api

The Electron implementation bridges JavaScript and C++ DVC code using Node.js native addons:
- `native/client/client_addon.cpp` wraps the C++ `RdpPlugin` as a `rdp_dvc_client.node` addon
- `native/server/server_addon.cpp` wraps `SimpleServer` as a `rdp_dvc_server.node` addon
- `binding.gyp` configures the build with MSVC; LTCG (`/GL`) is disabled to avoid PDB corruption between x64/ARM64 builds
- The main process (`main.ts`) loads the `.node` files via `require()` using `process.resourcesPath` when packaged

### IPC Architecture

The Electron app uses a layered communication model:
- **Main process**: loads native addons and handles COM/WTS calls
- **Preload script** (`preload.ts`): exposes a safe `contextBridge` API to the renderer
- **Renderer** (`renderer.ts`): drives the UI (start/stop buttons, log display, mode selector)
- Events from the native addon flow: `addon → main → IPC → preload → renderer`

### Building Native Addons

`build.ps1` forces MSVC v143 and cleans `build/` each run to avoid PDB/LTCG corruption. After `npm install`, the `postinstall` script rebuilds the native addons automatically via `node-gyp`.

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
- The `DvcReassembler` in `native/server/` handles reassembly for file-handle mode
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
    │       ├─> Connects to existing Electron app process, OR
    │       └─> Launches the Electron app with -embedded / /embedded flag
    │
    ├─> Electron main process (main.ts) loads rdp_dvc_client.node native addon
    │       └─> Registers IClassFactory via CoRegisterClassObject
    │
    ├─> COM calls IClassFactory::CreateInstance → returns IWTSPlugin
    │
    ├─> RDP client calls IWTSPlugin::Initialize
    │       └─> CreateListener("dvc::sample::simpleplugin")
    │
    ├─> Server opens channel from remote session
    │
    ├─> IWTSListenerCallback::OnNewChannelConnection
    │       └─> Creates per-channel callback; forwards events to renderer via IPC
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
    ├─> Electron app loaded; user clicks "Start (Server)"
    │
    ├─> main.ts loads rdp_dvc_server.node native addon
    │
    ├─> OpenChannel("dvc::sample::simpleplugin")
    │       └─> WTSVirtualChannelOpenEx with WTS_CHANNEL_OPTION_DYNAMIC
    │
    ├─> Send ping messages every 1 second
    │       └─> Build frame: [frameLen][seqNum][utcTicks][payloadLen][payload]
    │
    ├─> Receive echo responses
    │       └─> DvcReassembler handles PDU fragmentation
    │           └─> Emit events to renderer via IPC for display
    │
    ├─> Calculate and log RTT
    │
    └─> User clicks "Stop" → CloseChannel, cleanup
```

### Protocol Message Flow

```
Server (rdp_dvc_server.node)                   Client (rdp_dvc_client.node)
  │                                                 │
  ├─ BuildPingFrame(seq=1, payload=5120 bytes)      │
  ├─ WTSVirtualChannelWrite ──────────────────────> │
  │                                                 ├─ OnDataReceived
  │                                                 ├─ Parse PingMessage
  │                                                 └─ Echo bytes back
  │ <────────────────────────────────────────────── │
  ├─ Parse echo response                            │
  ├─ Calculate RTT                                  │
  └─ Emit to renderer: "Ping#1 rttMs=12.34"         │
```

## Prerequisites

- **Node.js 18+**
- **Python 3.x**
- **Visual Studio 2022** with C++ workload and Windows 10/11 SDK

## Setup

### Using PowerShell Script

```powershell
# Clean + install + build native
.\build.ps1

# Install prerequisites (Node.js, Python, Visual Studio)
.\build.ps1 -Install

# Build for specific platform/configuration
.\build.ps1 -Platform x64 -Configuration Release
.\build.ps1 -Platform ARM64 -Configuration Release

# Package distributable (copies to bin/<platform>/<config>)
.\build.ps1 -Package

# Clean all outputs
.\build.ps1 -Clean
```

### Development Mode

```powershell
# Install dependencies and build native addons
npm install

# Start in development mode
npm start
```

## Running the sample

### 1. Register the Client Plugin

Launch the Electron app (dev or packaged) on the **RDP client machine** and click **Register Plugin**. This adds:
- `HKCU\Software\Microsoft\Terminal Server Client\Default\AddIns\SampleRdpSimplePlugin\Name = "{D9B80669-...}"`
- `HKCU\Software\Classes\CLSID\{D9B80669-...}\LocalServer32 = "path\to\rdp-dvc-simple-electron.exe"`

To remove the registration, click **Unregister Plugin**.

### 2. Start the Server

On the **remote RDP session host**, run the Electron app and click **Start (Server)**. Select WTS or File Handle mode in the UI before starting.

### 3. Connect via RDP

On the **RDP client machine**, click **Start (Client)**. If the app is launched with `-embedded` or `/embedded`, the client starts automatically for the COM LocalServer scenario. Logs appear in the app's log panel showing ping/echo messages with RTT.

## Interoperability

All language implementations use the same:
- Channel name: `dvc::sample::simpleplugin`
- Wire protocol format
- COM CLSID: `{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}`

This means you can mix and match client and server implementations across languages.

## Debugging

### Client Plugin

1. Launch the Electron app in dev mode: `npm start`
2. Open DevTools (Ctrl+Shift+I in the renderer window) to see renderer-side logs
3. For main process logs, check the terminal running `npm start`
4. For lower-level COM/WTS debugging, attach WinDbg to the Electron process and set breakpoints in the `.node` addon

### Server Application

1. Launch the app in the RDP session: `npm start`
2. Click **Start (Server)** and observe logs in the app's log panel and the terminal
3. Add `console.log` in `main.ts` or `Napi::Console` output in the native addon for detailed tracing

### Common Issues

**Plugin not loaded:**
- Verify `HKCU\Software\Classes\CLSID\{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}\LocalServer32` points to the Electron EXE
- Use [Process Monitor](https://learn.microsoft.com/sysinternals/downloads/procmon) to trace registry access by the RDP client
- Check the Electron DevTools console for IPC errors

**Channel not opening:**
- Must run inside an active RDP session, not the local console
- Confirm the RDP client has established the connection and the plugin has loaded before clicking Start Server

## Troubleshooting

### Channel not opening
- Verify the plugin is registered (click Register Plugin if not already done)
- Check if the RDP client is loading the plugin (use Process Monitor)
- Ensure the server app is running inside the RDP session

### LNK1103 / corrupt PDB
- `build.ps1` cleans `build/` and disables LTCG (`/GL-`) in `binding.gyp`; ensure VS2022 is installed

### ClangCL on ARM64 (Node 25+)
- `build.ps1` forces MSVC v143; if building manually, pass `--msvs_version=2022` and avoid ClangCL

### Build errors
- Confirm Windows SDK + C++ workload are installed
- Rerun `.\build.ps1 -Clean` then `.\build.ps1` to reset the build environment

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

### Electron and Node.js Native Addons
- [Electron Documentation](https://www.electronjs.org/docs/latest)
- [node-addon-api](https://github.com/nodejs/node-addon-api)
- [node-gyp](https://github.com/nodejs/node-gyp)
- [Electron Forge](https://www.electronforge.io/)
- [contextBridge](https://www.electronjs.org/docs/latest/api/context-bridge)

### Debugging
- [Electron DevTools](https://www.electronjs.org/docs/latest/tutorial/debugging-main-process)
- [DebugView](https://learn.microsoft.com/sysinternals/downloads/debugview) - Capture OutputDebugString output
- [Process Monitor](https://learn.microsoft.com/sysinternals/downloads/procmon) - Trace registry and file I/O

## License

See repository root for license information.
