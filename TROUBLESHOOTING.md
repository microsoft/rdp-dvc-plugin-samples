# Troubleshooting Index

This index aggregates the most common issues reported in the sample READMEs, with a focus on **registry/activation** and **channel open** failures.

## Client plugin not loading (RDP client side)

- **Verify registration**: confirm the plugin CLSID/AddIns entries exist in the registry.
- **Check activation**: use Process Monitor to confirm the RDP client is attempting to load the COM server.

## Channel not opening

- **Make sure the server runs inside an RDP session** (not the local console).
- **Confirm the plugin is registered and loaded** on the client machine.
- **Review the channel name**: client and server must use the same DVC channel string.

## Server fails to open channel

- **Verify you are inside the active RDP session** before calling `WTSVirtualChannelOpenEx`.
- **Check the return/error code** from `WTSVirtualChannelOpenEx` for diagnostics.
- **Try file-handle mode** (`/filehandle`) if WTS API mode fails.

## Build or dependency errors (quick checks)

### Automated prerequisite installation

Build scripts support automated prerequisite installation:

```powershell
# Install prerequisites automatically via winget
.\build.ps1 -Install
```

This will detect and install missing dependencies such as:
- .NET SDK (.NET 8 or .NET Framework 4.8.1 Developer Pack)
- Visual Studio Build Tools with required C++ components
- vcpkg (for Advanced C++ projects)
- Go, Rust, Python, or Node.js toolchains

### Manual verification

If automatic installation fails or you prefer manual setup:

- **.NET 8**: verify the .NET 8 SDK is installed.
- **.NET Framework**: install the .NET Framework 4.8.1 Developer Pack.
- **C++ (Advanced)**: Visual Studio 2022 with C++ workload, ARM64 tools, and vcpkg component.
- **Go**: install Go 1.21+ and run `go mod tidy` if dependencies are missing.
- **Rust**: install the Rust toolchain (`rustup`) and run `cargo build`.
- **Python**: use a virtual environment and install `requirements.txt`.
- **Electron**: ensure Node.js 18+, Python 3.x, and Visual Studio 2022 with C++ workload are installed.

For language-specific build steps and diagnostics, see the README in each sample folder.
