// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "Logging.h"

#include <windows.h>   // OutputDebugStringA
#include <iostream>    // std::cout
#include <cstdarg>     // va_list, va_start, va_end
#include <cstdio>      // vsnprintf_s (MSVC), _TRUNCATE
#include <mutex>       // fallback synchronization

#if __has_include(<syncstream>)
  #include <syncstream> // C++20 std::osyncstream (prevents interleaved output)
#endif

namespace
{
    // Avoid interleaved output when multiple threads log at once.
    // C++20: std::osyncstream is the nicest option; otherwise use a mutex.
    std::mutex g_logMutex;

    // Formats into a fixed buffer safely (truncates if needed).
    // MSVC secure CRT formatting docs:
    //   https://learn.microsoft.com/cpp/c-runtime-library/reference/vsprintf-s-vsprintf-s-l-vswprintf-s-vswprintf-s-l?view=msvc-170
    inline void FormatToBuffer(char* buffer, size_t bufferSize, const char* format, va_list args)
    {
        // vsnprintf_s writes at most bufferSize characters (including terminator) and guarantees null-termination.
        // _TRUNCATE: truncate output if it doesn’t fit.
        // Note: MSVC has some nonstandard nuances for *_s variants; see cppreference remarks if you care about strict portability.
        (void)vsnprintf_s(buffer, bufferSize, _TRUNCATE, format, args);
    }

    inline void WriteDebugger(const char* text)
    {
        // OutputDebugString sends a NUL-terminated string to the debugger (no formatting, no newline).
        // Docs:
        //   https://learn.microsoft.com/windows/win32/debug/communicating-with-the-debugger
        OutputDebugStringA(text);
    }

    inline void WriteConsole(const char* text)
    {
#if defined(__cpp_lib_syncstream) && __cpp_lib_syncstream >= 201803L
        // C++20: osyncstream buffers per-call and flushes atomically on destruction,
        // preventing interleaving between threads.
        std::osyncstream(std::cout) << text;
#else
        // Pre-C++20 fallback: lock around cout to avoid interleaving.
        std::lock_guard<std::mutex> lock(g_logMutex);
        std::cout << text;
#endif
    }
} // namespace

namespace Logging
{
    // Logging implementation with explicit destination control
    void Log(LogDestination destination, const char* format, ...)
    {
    // Variadic argument handling docs:
    //   https://learn.microsoft.com/cpp/c-runtime-library/reference/va-arg-va-copy-va-end-va-start?view=msvc-170
    va_list args;
    va_start(args, format);

    // Fixed stack buffer: simple, fast, and “good enough” for debug logs.
    // If you expect long messages, switch to a dynamic buffer (compute length then allocate).
    char buffer[1024]{};
    FormatToBuffer(buffer, sizeof(buffer), format, args);

    va_end(args);

    // Optional: If you want every log line to end with '\n', enforce it here.
    // (OutputDebugString doesn’t add one automatically.)

    if (destination == LogDestination::Debugger)
    {
        WriteDebugger(buffer);
    }
    else
    {
        WriteConsole(buffer);
    }
    }
} // namespace Logging
