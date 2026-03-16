// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// Simple RDP DVC Server
//
// A small "server-side" helper app that runs *inside an RDP session* and talks to a
// Dynamic Virtual Channel (DVC) opened by the RDP client / RDP stack.
// =======================================================================================
// KEY API DOCS
// =======================================================================================
//
// Channel APIs:
// - WTSVirtualChannelOpenEx / Read / Write / Close:
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelopenex
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelread
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelwrite
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelclose
// - WTSVirtualChannelQuery (WTSVirtualFileHandle / WTSVirtualEventHandle):
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelquery
//
// OVERLAPPED I/O:
// - ReadFile/WriteFile + GetOverlappedResult + CancelIoEx:
//   https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-readfile
//   https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-writefile
//   https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-getoverlappedresult
//   https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-cancelioex
//

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX

#include <windows.h>
#include <wtsapi32.h>
#include <stdio.h>
#include <pchannel.h>

#include "../rdp-simple-plugin-protocol/PingMessageCodec.h"

#include <iostream>
#include <queue>
#include <mutex>
#include <condition_variable>
#include <atomic>
#include <span>
#include <optional>
#include <thread>
#include <chrono>

#pragma comment(lib, "wtsapi32.lib")

// -------------------------------------------------------------------------------------------------
// Constants
// -------------------------------------------------------------------------------------------------

static constexpr DWORD kWtsReadTimeoutMs = 10'000;
static constexpr DWORD kPingIntervalMs = 1'000;
static constexpr char  kChannelName[]  = "dvc::sample::simpleplugin";
static constexpr size_t kMaxWriteQueueSize = 100;
static constexpr std::size_t kPingPayloadSize = 5 * 1024;

// -------------------------------------------------------------------------------------------------
// Helpers
// -------------------------------------------------------------------------------------------------

struct UniqueHandle {
    HANDLE h = nullptr;

    UniqueHandle() = default;
    explicit UniqueHandle(HANDLE x) : h(x) {}
    ~UniqueHandle() { reset(); }

    UniqueHandle(const UniqueHandle&) = delete;
    UniqueHandle& operator=(const UniqueHandle&) = delete;

    void reset(HANDLE x = nullptr) {
        if (h) CloseHandle(h);
        h = x;
    }

    HANDLE get() const { return h; }
    explicit operator bool() const { return h != nullptr; }
};

static void Log(const std::string& s) { 
    std::cout << "[SimpleServer] " << s << "\n"; 
}

static int64_t UtcTicks100ns() {
    using namespace std::chrono;
    const auto ns = duration_cast<nanoseconds>(system_clock::now().time_since_epoch()).count();
    return ns / 100;
}

static OVERLAPPED MakeOv(HANDLE evt) {
    ResetEvent(evt);
    OVERLAPPED ov{};
    ov.hEvent = evt;
    return ov;
}

static bool IsChannelClosedError(DWORD e) noexcept {
    return e == ERROR_BROKEN_PIPE || e == ERROR_PIPE_NOT_CONNECTED;
}

static bool FinishOverlapped(HANDLE h, OVERLAPPED* ov, DWORD& transferred, const char* what) {
    if (GetOverlappedResult(h, ov, &transferred, TRUE)) return true;

    const DWORD e = GetLastError();
    if (e == ERROR_OPERATION_ABORTED) {
        Log(std::string(what) + " cancelled");
        return false;
    }
    if (IsChannelClosedError(e)) {
        Log(std::string(what) + " channel closed");
        return false;
    }

    Log("GetOverlappedResult(" + std::string(what) + ") failed: " + std::to_string(e));
    return false;
}

// Reassembles fragments using CHANNEL_FLAG_FIRST / CHANNEL_FLAG_LAST
class DvcReassembler {
public:
    // Parse PDU header and push fragment, return complete message if ready
    std::optional<std::vector<uint8_t>> PushRead(const uint8_t* buf, DWORD cb) {
        if (!buf || cb < sizeof(CHANNEL_PDU_HEADER)) {
            Log("Buffer too small for PDU header");
            return std::nullopt;
        }

        uint32_t flags = 0;
        std::memcpy(&flags, buf + 4, sizeof(uint32_t));

        const uint8_t* payload = buf + sizeof(CHANNEL_PDU_HEADER);
        const DWORD cbPayload = cb - sizeof(CHANNEL_PDU_HEADER);

        if (flags & CHANNEL_FLAG_FIRST) {
            if (!m_buf.empty()) {
                Log("CHANNEL_FLAG_FIRST with in-progress buffer, discarding " + std::to_string(m_buf.size()) + " bytes");
            }
            m_buf.clear();
            m_hasStarted = true;
        } else if (!m_hasStarted) {
            Log("Fragment received without CHANNEL_FLAG_FIRST, discarding");
            return std::nullopt;
        }

        if (payload && cbPayload) {
            m_buf.insert(m_buf.end(), payload, payload + cbPayload);
        }

        if (flags & CHANNEL_FLAG_LAST) {
            if (!m_hasStarted) {
                Log("CHANNEL_FLAG_LAST without active buffer, discarding");
                Reset();
                return std::nullopt;
            }
            auto result = std::move(m_buf);
            m_buf.clear();
            m_hasStarted = false;
            return result;
        }
        return std::nullopt;
    }

    void Reset() { 
        m_buf.clear();
        m_hasStarted = false;
    }

private:
    std::vector<uint8_t> m_buf;
    bool m_hasStarted = false;
};

// -------------------------------------------------------------------------------------------------
// Simple Server
// -------------------------------------------------------------------------------------------------

class SimpleServer {
public:
    explicit SimpleServer(bool useFileHandleMode) : m_useFileHandle(useFileHandleMode) {}

    std::stop_source& StopSource() { return m_stop; }

    int Run() {
        Log("Starting. PID=" + std::to_string(GetCurrentProcessId()));

        if (!OpenChannel()) {
            Log("Failed to open channel. Exiting.");
            return 1;
        }

        Log("Channel opened successfully. Starting communication...");
        
        if (m_useFileHandle) {
            RunFileHandleMode();
        } else {
            RunWtsMode();
        }

        CloseChannel();
        Log("Exit.");
        return 0;
    }

private:
    bool OpenChannel() {
        Log("Opening DVC '" + std::string(kChannelName) + "' mode=" +
            (m_useFileHandle ? "filehandle" : "wts"));

        // Open the DVC for current session.
        // Returns NULL on failure (not INVALID_HANDLE_VALUE).
        // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelopenex
        HANDLE h = WTSVirtualChannelOpenEx(
            WTS_CURRENT_SESSION,
            const_cast<LPSTR>(kChannelName),
            WTS_CHANNEL_OPTION_DYNAMIC);

        if (!h) {
            DWORD e = GetLastError();
            Log("WTSVirtualChannelOpenEx failed: " + std::to_string(e));
            return false;
        }

        m_channel = h;

        if (m_useFileHandle) {
            PVOID buf = nullptr;
            DWORD cb = 0;

            // Query the underlying file handle used for I/O.
            // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelquery
            if (!WTSVirtualChannelQuery(m_channel, WTSVirtualFileHandle, &buf, &cb)) {
                Log("WTSVirtualChannelQuery(WTSVirtualFileHandle) failed: " +
                    std::to_string(GetLastError()));
                WTSVirtualChannelClose(m_channel);
                m_channel = nullptr;
                return false;
            }

            if (cb != sizeof(HANDLE)) {
                Log("WTSVirtualChannelQuery unexpected size: " + std::to_string(cb));
                WTSFreeMemory(buf);
                WTSVirtualChannelClose(m_channel);
                m_channel = nullptr;
                return false;
            }

            m_file = *reinterpret_cast<HANDLE*>(buf);
            WTSFreeMemory(buf);

            // Manual-reset events used to wake waiting OVERLAPPED operations.
            m_readEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
            m_writeEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
            if (!m_readEvent || !m_writeEvent) {
                Log("CreateEventW failed: " + std::to_string(GetLastError()));
                WTSVirtualChannelClose(m_channel);
                m_channel = nullptr;
                return false;
            }

            Log("File-handle mode activated");
        } else {
            Log("WTS API mode activated");
        }

        return true;
    }

    void RequestStop() noexcept {
        m_stop.request_stop();
        m_writeCV.notify_all();
        if (m_file) {
            CancelIoEx(m_file, nullptr);
        }
    }

    void CloseChannel() {
        m_readEvent.reset();
        m_writeEvent.reset();

        if (m_channel) {
            // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelclose
            WTSVirtualChannelClose(m_channel);
            m_channel = nullptr;
            Log("Channel closed");
        }

        m_file = nullptr;
    }

    static std::vector<uint8_t> BuildPingFrame(uint32_t seq) {
        auto ticks = UtcTicks100ns();
        auto msg = PingMessageCodec::CreatePingMessage(seq, ticks, kPingPayloadSize);
        return PingMessageCodec::SerializeWithFraming(*msg);
    }

    void RunWtsMode() {
        Log("Entering WTS ping/echo loop (Ctrl+C to exit)...");

        while (!m_stop.stop_requested()) {
            if (!m_channel) {
                Log("Channel closed, exiting.");
                break;
            }

            // Send ping
            const uint32_t seq = m_sequence++;
            std::vector<uint8_t> framed = BuildPingFrame(seq);
            if (framed.empty()) {
                Log("Failed to build ping frame");
                break;
            }

            DWORD written = 0;
            if (!WTSVirtualChannelWrite(m_channel, (PCHAR)framed.data(), (ULONG)framed.size(), &written)) {
                Log("WTSVirtualChannelWrite failed: " + std::to_string(GetLastError()));
                break;
            }

            Log("Sent ping seq=" + std::to_string(seq) + ", size=" + std::to_string(framed.size()));

            // Read response
            m_reassembler.Reset();
            for (;;) {
                uint8_t buf[4096];
                DWORD cb = 0;

                if (!WTSVirtualChannelRead(m_channel, kWtsReadTimeoutMs, (PCHAR)buf, sizeof(buf), &cb)) {
                    Log("WTSVirtualChannelRead failed: " + std::to_string(GetLastError()));
                    goto exit_wts;
                }

                if (cb == 0) {
                    Log("Channel closed (read 0)");
                    goto exit_wts;
                }

                if (auto full = m_reassembler.PushRead(buf, cb)) {
                    HandleReceivedPayload(*full);
                    break;
                }
            }

            Sleep(kPingIntervalMs);
        }
    exit_wts:;
    }

    void RunFileHandleMode() {
        Log("Entering file-handle mode (Ctrl+C to exit)...");

        if (!m_readEvent || !m_writeEvent) {
            Log("Events not initialized");
            return;
        }

        // Start threads
        m_readThread = std::jthread([this](std::stop_token st) { FileHandleReadLoop(st); });
        m_writeThread = std::jthread([this](std::stop_token st) { FileHandleWriteLoop(st); });

        // Ping loop on main thread
        while (!m_stop.stop_requested()) {
            if (!m_channel) break;

            const uint32_t seq = m_sequence++;
            std::vector<uint8_t> framed = BuildPingFrame(seq);
            if (!framed.empty()) {
                EnqueueWrite(std::move(framed));
                Log("Queued ping seq=" + std::to_string(seq));
            }

            Sleep(kPingIntervalMs);
        }

        // Stop threads
        RequestStop();

        // jthread auto-joins in destructor
        Log("File-handle threads stopped");
    }

    void FileHandleReadLoop(std::stop_token st) {
        Log("Read loop started");

        while (!st.stop_requested()) {
            if (!m_file) break;

            uint8_t buf[4096];
            DWORD cb = 0;

            OVERLAPPED ov = MakeOv(m_readEvent.get());

            BOOL ok = ReadFile(m_file, buf, (DWORD)sizeof(buf), &cb, &ov);
            if (!ok && GetLastError() == ERROR_IO_PENDING) {
                if (!FinishOverlapped(m_file, &ov, cb, "read")) break;
            } else if (!ok) {
                const DWORD e = GetLastError();
                if (IsChannelClosedError(e)) {
                    Log("ReadFile failed: channel closed");
                } else {
                    Log("ReadFile failed: " + std::to_string(e));
                }
                break;
            }

            if (cb == 0) {
                Log("Channel closed (read 0)");
                break;
            }

            if (auto full = m_reassembler.PushRead(buf, cb)) {
                HandleReceivedPayload(*full);
            }
        }

        Log("Read loop exited");
    }

    void FileHandleWriteLoop(std::stop_token st) {
        Log("Write loop started");

        while (!st.stop_requested()) {
            std::vector<uint8_t> data;

            {
                std::unique_lock<std::mutex> lock(m_writeQueueMutex);
                m_writeCV.wait(lock, [this, &st] { 
                    return !m_writeQueue.empty() || st.stop_requested(); 
                });

                if (st.stop_requested()) break;

                if (!m_writeQueue.empty()) {
                    data = std::move(m_writeQueue.front());
                    m_writeQueue.pop();
                } else {
                    continue;
                }
            }

            if (!m_file) break;

            DWORD written = 0;
            OVERLAPPED ov = MakeOv(m_writeEvent.get());

            BOOL ok = WriteFile(m_file, data.data(), (DWORD)data.size(), &written, &ov);
            if (!ok && GetLastError() == ERROR_IO_PENDING) {
                if (!FinishOverlapped(m_file, &ov, written, "write")) break;
            } else if (!ok) {
                Log("WriteFile failed: " + std::to_string(GetLastError()));
                break;
            }
        }

        Log("Write loop exited");
    }

    void EnqueueWrite(std::vector<uint8_t>&& data) {
        std::lock_guard<std::mutex> lock(m_writeQueueMutex);
        if (m_writeQueue.size() >= kMaxWriteQueueSize) {
            Log("Write queue full, dropping message");
            return;
        }
        m_writeQueue.push(std::move(data));
        m_writeCV.notify_one();
    }

    void HandleReceivedPayload(std::span<const uint8_t> data) {
        std::unique_ptr<rdp::plugin::protocol::PingMessage> message;

        bool parsed = PingMessageCodec::TryParseFramed(data.data(), data.size(), message);
        
        if (parsed && message) {
            const int64_t now = UtcTicks100ns();
            const int64_t rtt = std::max<int64_t>(0, now - message->utcTicks); // Clamp for clock changes
            const double rttMs = rtt / 10000.0; // 100ns ticks to ms

            Log("Received echo seq=" + std::to_string(message->sequenceNumber) +
                ", payload=" + std::to_string(message->payload.size()) + " bytes" +
                ", RTT=" + std::to_string(rttMs) + " ms");
        } else {
            Log("Failed to parse received message");
        }
    }

    bool m_useFileHandle = false;
    HANDLE m_channel = nullptr;
    HANDLE m_file = nullptr;

    UniqueHandle m_readEvent;
    UniqueHandle m_writeEvent;

    std::stop_source m_stop;
    std::jthread m_readThread;
    std::jthread m_writeThread;

    std::atomic<uint32_t> m_sequence{ 1 };

    DvcReassembler m_reassembler;

    std::mutex m_writeQueueMutex;
    std::condition_variable m_writeCV;
    std::queue<std::vector<uint8_t>> m_writeQueue;
};

// -------------------------------------------------------------------------------------------------
// Console handling
// -------------------------------------------------------------------------------------------------

namespace {
    std::stop_source* s_stop = nullptr;

    BOOL WINAPI ConsoleCtrlHandler(DWORD dwCtrlType) {
        if (dwCtrlType == CTRL_C_EVENT || dwCtrlType == CTRL_BREAK_EVENT) {
            Log("Ctrl+C received, exiting...");
            if (s_stop) {
                s_stop->request_stop();
            }
            return TRUE;
        }
        return FALSE;
    }

    struct CtrlHandlerScope {
        explicit CtrlHandlerScope(std::stop_source& stop) {
            s_stop = &stop;
            SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);
        }
        ~CtrlHandlerScope() {
            SetConsoleCtrlHandler(ConsoleCtrlHandler, FALSE);
            s_stop = nullptr;
        }
    };
}

static void EnsureConsole()
{
    // If stdout is already attached to a console or redirected, do nothing
    HANDLE hOut = ::GetStdHandle(STD_OUTPUT_HANDLE);
    if (hOut && hOut != INVALID_HANDLE_VALUE) {
        DWORD mode = 0;
        if (::GetConsoleMode(hOut, &mode)) {
            return; // console already present
        }
    }

    // Try to attach to parent console (cmd.exe, Windows Terminal, etc.)
    if (!::AttachConsole(ATTACH_PARENT_PROCESS)) {
        ::AllocConsole();
    }

    // Rebind stdio to the console device
    FILE* f;
    freopen_s(&f, "CONIN$",  "r", stdin);
    freopen_s(&f, "CONOUT$", "w", stdout);
    freopen_s(&f, "CONOUT$", "w", stderr);
}

// -------------------------------------------------------------------------------------------------
// main
// -------------------------------------------------------------------------------------------------

int main(int argc, char* argv[]) {
    auto hasArg = [&](const char* a) {
        for (int i = 1; i < argc; ++i)
            if (_stricmp(argv[i], a) == 0) return true;
        return false;
    };

    if (hasArg("/help") || hasArg("-help") || hasArg("/h") || hasArg("-h") ||
        hasArg("/?") || hasArg("-?")) {
        std::cout << "Usage: rdp-simple-server [/filehandle]\n";
        std::cout << "  /filehandle, /f - Use file handle mode instead of WTS API mode\n";
        return 0;
    }

    bool useFileHandle = hasArg("/filehandle") || hasArg("-filehandle") ||
        hasArg("/f") || hasArg("-f");
    if (useFileHandle) {
        std::cout << "File-handle mode enabled\n";
    }

    EnsureConsole();

    SimpleServer server(useFileHandle);
    CtrlHandlerScope ctrl(server.StopSource());
    return server.Run();
}
