# Build Matrix

This matrix summarizes supported operating systems, toolchains, and example architectures called out in each sample’s README.

> **Note:** These are the documented requirements and example build targets. See each language README for full build steps and options.

## Simple samples

| Sample | OS | Toolchains / dependencies | Architectures (examples) |
| --- | --- | --- | --- |
| Simple C++ | Windows | Visual Studio 2022+ (or Build Tools), Windows SDK 10.0.17763.0+, C++20 compiler | x64, ARM64 (auto-detect/build examples) |
| Simple .NET 8 | Windows 10/11 or Windows Server 2019+ | .NET 8 SDK, Visual Studio 2022 (optional) | x64 (example build) |
| Simple .NET Framework | Windows 10/11 or Windows Server 2019+ | .NET Framework 4.8.1 Developer Pack, Visual Studio 2019/2022 (optional) | x64, ARM64, x86 |
| Simple Go | Windows 10/11 or Windows Server 2016+ | Go 1.21+ | x64, ARM64 |
| Simple Rust | Windows 10/11 or Windows Server 2019+ | Rust toolchain (stable), Visual Studio 2022 (optional) | x64, ARM64 |
| Simple Python | Windows 10/11 or Windows Server 2019+ | Python 3.10+, win32more>=0.6.9 | x64, ARM64 |
| Simple Electron | Windows | Node.js 18+, Python 3.x, Visual Studio 2022 + Windows SDK | x64, ARM64 |

## Advanced samples

| Sample | OS | Toolchains / dependencies | Architectures (examples) |
| --- | --- | --- | --- |
| Advanced C++ | Windows | Visual Studio 2022+ (or Build Tools) with C++ workload, Windows SDK 10.0.17763.0+, vcpkg component, protobuf (via vcpkg) | x64, ARM64 |
| Advanced .NET 8 | Windows | .NET 8 SDK, Windows SDK 10.0.17763.0+, Visual Studio 2022 with C++ workload (for Native AOT) | x64, ARM64 |
