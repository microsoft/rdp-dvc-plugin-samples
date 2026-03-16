// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
#include <cstdarg>   // va_list (for documentation + potential LogV overloads)

/// <summary>
/// Destination for log output.
///
/// Console:
///   - Writes to std::cout
///   - Visible when the process has a console attached
///   - Thread-safe behavior depends on implementation (see Logging.cpp)
///
/// Debugger:
///   - Writes to OutputDebugStringA
///   - Visible in tools like DebugView or Visual Studio Output window
///   - No automatic newline is added by OutputDebugString
///
/// Docs:
/// - OutputDebugString:
///   https://learn.microsoft.com/windows/win32/debug/communicating-with-the-debugger
/// </summary>
enum class LogDestination
{
    Console,
    Debugger
};

/// <summary>
/// Logs a formatted message to the specified destination.
///
/// Semantics:
///   - printf-style formatting (same rules as printf / vsnprintf)
///   - The formatted message is written atomically per call
///     (implementation ensures no interleaving between threads)
///   - The function does NOT implicitly append a newline unless
///     the format string includes one.
///
/// Threading:
///   - Safe to call concurrently from multiple threads
///   - Output ordering between threads is not guaranteed
///
/// Performance:
///   - Intended for diagnostics and tracing
///   - Uses a fixed-size stack buffer in the implementation
///     (messages may be truncated if excessively long)
///
/// Lifetime:
///   - The formatted message is consumed immediately
///   - No pointers to caller-owned memory are retained
///
/// Platform:
///   - Windows-only (depends on OutputDebugStringA)
///
/// Related docs:
/// - printf-style formatting:
///   https://en.cppreference.com/w/c/io/fprintf
/// - va_list usage:
///   https://learn.microsoft.com/cpp/c-runtime-library/reference/va-arg-va-copy-va-end-va-start
///
/// Example:
///   Logging::Log(LogDestination::Debugger, "Channel opened (id=%u)\n", channelId);
///   Logging::Log(LogDestination::Console,  "Bytes received: %zu\n", byteCount);
/// </summary>
namespace Logging
{
    void Log(LogDestination destination, const char* format, ...);
}

