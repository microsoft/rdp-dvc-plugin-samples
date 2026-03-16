// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// simple_server.cpp - DVC Server implementation

#include "simple_server.h"
#include <chrono>
#include <sstream>
#include <iomanip>

#pragma comment(lib, "wtsapi32.lib")

namespace rdp::dvc::server {

// --- DvcReassembler ---

std::vector<uint8_t>* DvcReassembler::PushRead(const uint8_t* buf, DWORD cb) {
    if (!buf || cb < sizeof(CHANNEL_PDU_HEADER)) {
        return nullptr;
    }

    uint32_t flags = 0;
    std::memcpy(&flags, buf + 4, sizeof(uint32_t));

    const uint8_t* payload = buf + sizeof(CHANNEL_PDU_HEADER);
    const DWORD cbPayload = cb - sizeof(CHANNEL_PDU_HEADER);

    if (flags & CHANNEL_FLAG_FIRST) {
        m_buffer.clear();
        m_hasStarted = true;
    } else if (!m_hasStarted) {
        return nullptr;
    }

    if (payload && cbPayload) {
        m_buffer.insert(m_buffer.end(), payload, payload + cbPayload);
    }

    if (flags & CHANNEL_FLAG_LAST) {
        if (!m_hasStarted) {
            Reset();
            return nullptr;
        }
        m_result = std::move(m_buffer);
        m_buffer.clear();
        m_hasStarted = false;
        return &m_result;
    }
    return nullptr;
}

void DvcReassembler::Reset() {
    m_buffer.clear();
    m_hasStarted = false;
}

// --- SimpleServer ---

SimpleServer::SimpleServer() = default;

SimpleServer::~SimpleServer() {
    Stop();
}

void SimpleServer::Log(const std::string& msg) {
    if (m_logCallback) {
        m_logCallback("[SimpleServer] " + msg);
    }
}

static int64_t UtcTicks100ns() {
    using namespace std::chrono;
    const auto ns = duration_cast<nanoseconds>(system_clock::now().time_since_epoch()).count();
    return ns / 100;
}

bool SimpleServer::Start() {
    if (m_running.load()) {
        return false;
    }

    m_stopRequested.store(false);
    m_thread = std::thread([this]() { RunLoop(); });
    return true;
}

void SimpleServer::Stop() {
    if (!m_running.load() && !m_thread.joinable()) {
        return;
    }

    m_stopRequested.store(true);
    m_queueCv.notify_all();

    if (m_fileHandle) {
        CancelIoEx(m_fileHandle, nullptr);
    }

    if (m_thread.joinable()) {
        m_thread.join();
    }
}

void SimpleServer::RunLoop() {
    m_running.store(true);
    Log("Starting. PID=" + std::to_string(GetCurrentProcessId()));

    if (!OpenChannel()) {
        Log("Failed to open channel");
        m_running.store(false);
        return;
    }

    if (m_useFileHandle) {
        RunFileHandleMode();
    } else {
        RunWtsMode();
    }

    CloseChannel();
    Log("Exit");
    m_running.store(false);
}

bool SimpleServer::OpenChannel() {
    Log("Opening DVC '" + std::string(kChannelName) + "' mode=" +
        (m_useFileHandle ? "filehandle" : "wts"));

    HANDLE h = WTSVirtualChannelOpenEx(
        WTS_CURRENT_SESSION,
        const_cast<LPSTR>(kChannelName),
        WTS_CHANNEL_OPTION_DYNAMIC);

    if (!h) {
        Log("WTSVirtualChannelOpenEx failed: " + std::to_string(GetLastError()));
        return false;
    }

    m_channel = h;

    if (m_useFileHandle) {
        PVOID buf = nullptr;
        DWORD cb = 0;

        if (!WTSVirtualChannelQuery(m_channel, WTSVirtualFileHandle, &buf, &cb)) {
            Log("WTSVirtualChannelQuery failed: " + std::to_string(GetLastError()));
            WTSVirtualChannelClose(m_channel);
            m_channel = nullptr;
            return false;
        }

        if (cb != sizeof(HANDLE)) {
            Log("WTSVirtualChannelQuery unexpected size");
            WTSFreeMemory(buf);
            WTSVirtualChannelClose(m_channel);
            m_channel = nullptr;
            return false;
        }

        m_fileHandle = *reinterpret_cast<HANDLE*>(buf);
        WTSFreeMemory(buf);

        m_readEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        m_writeEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

        if (!m_readEvent || !m_writeEvent) {
            Log("CreateEvent failed: " + std::to_string(GetLastError()));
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

void SimpleServer::CloseChannel() {
    if (m_readEvent) {
        CloseHandle(m_readEvent);
        m_readEvent = nullptr;
    }
    if (m_writeEvent) {
        CloseHandle(m_writeEvent);
        m_writeEvent = nullptr;
    }
    if (m_channel) {
        WTSVirtualChannelClose(m_channel);
        m_channel = nullptr;
        m_fileHandle = nullptr;
        Log("Channel closed");
    }
}

std::vector<uint8_t> SimpleServer::BuildPingFrame(uint32_t seq) {
    auto ticks = UtcTicks100ns();
    auto msg = protocol::PingMessageCodec::CreatePingMessage(seq, ticks, kPingPayloadSize);
    return protocol::PingMessageCodec::SerializeWithFraming(*msg);
}

void SimpleServer::HandleReceivedPayload(const std::vector<uint8_t>& data) {
    std::unique_ptr<protocol::PingMessage> msg;
    size_t consumed = 0;

    auto status = protocol::PingMessageCodec::TryParseFramed(
        std::span<const uint8_t>(data), msg, consumed);

    if (status != protocol::FrameParseStatus::Ok || !msg) {
        Log("Failed to parse received message");
        return;
    }

    // Calculate RTT
    auto now = UtcTicks100ns();
    double rttMs = static_cast<double>(now - msg->utcTicks) / 10000.0;

    std::ostringstream oss;
    oss << "Received echo seq=" << msg->sequenceNumber
        << ", payload=" << msg->payload.size() << " bytes"
        << ", RTT=" << std::fixed << std::setprecision(2) << rttMs << " ms";
    Log(oss.str());

    if (m_messageCallback) {
        m_messageCallback(msg->sequenceNumber, msg->utcTicks, msg->payload.size());
    }
}

void SimpleServer::RunWtsMode() {
    Log("Entering WTS ping/echo loop...");

    while (!m_stopRequested.load()) {
        if (!m_channel) break;

        // Send ping
        uint32_t seq = m_sequence++;
        auto frame = BuildPingFrame(seq);
        if (frame.empty()) {
            Log("Failed to build ping frame");
            break;
        }

        DWORD written = 0;
        if (!WTSVirtualChannelWrite(m_channel, (PCHAR)frame.data(), (ULONG)frame.size(), &written)) {
            Log("WTSVirtualChannelWrite failed: " + std::to_string(GetLastError()));
            break;
        }

        Log("Sent ping seq=" + std::to_string(seq));

        // Read response
        m_reassembler.Reset();
        bool gotResponse = false;

        while (!m_stopRequested.load() && !gotResponse) {
            uint8_t buf[4096];
            DWORD cb = 0;

            if (!WTSVirtualChannelRead(m_channel, kWtsReadTimeoutMs, (PCHAR)buf, sizeof(buf), &cb)) {
                DWORD err = GetLastError();
                // ERROR_TIMEOUT (1460) is expected with short timeout - just continue
                if (err == ERROR_TIMEOUT) {
                    continue;
                }
                Log("WTSVirtualChannelRead failed: " + std::to_string(err));
                return;
            }

            if (cb == 0) {
                Log("Channel closed (read 0)");
                return;
            }

            if (auto* full = m_reassembler.PushRead(buf, cb)) {
                HandleReceivedPayload(*full);
                gotResponse = true;
            }
        }

        // Check stop flag before sleeping
        if (m_stopRequested.load()) break;

        // Sleep with periodic checks for stop
        for (int i = 0; i < kPingIntervalMs / 100 && !m_stopRequested.load(); i++) {
            Sleep(100);
        }
    }
}

void SimpleServer::RunFileHandleMode() {
    Log("Entering file-handle mode...");

    // File handle mode uses OVERLAPPED I/O with separate read/write threads
    // For simplicity in this sample, we use synchronous-style with timeouts

    while (!m_stopRequested.load()) {
        if (!m_channel || !m_fileHandle) break;

        // Send ping
        uint32_t seq = m_sequence++;
        auto frame = BuildPingFrame(seq);

        ResetEvent(m_writeEvent);
        OVERLAPPED writeOv{};
        writeOv.hEvent = m_writeEvent;

        DWORD written = 0;
        BOOL ok = WriteFile(m_fileHandle, frame.data(), (DWORD)frame.size(), &written, &writeOv);

        if (!ok && GetLastError() == ERROR_IO_PENDING) {
            WaitForSingleObject(m_writeEvent, INFINITE);
            GetOverlappedResult(m_fileHandle, &writeOv, &written, FALSE);
        }

        Log("Sent ping seq=" + std::to_string(seq));

        // Read response
        m_reassembler.Reset();
        bool gotResponse = false;

        while (!m_stopRequested.load() && !gotResponse) {
            uint8_t buf[4096];
            DWORD cb = 0;

            ResetEvent(m_readEvent);
            OVERLAPPED readOv{};
            readOv.hEvent = m_readEvent;

            ok = ReadFile(m_fileHandle, buf, sizeof(buf), &cb, &readOv);

            if (!ok) {
                DWORD err = GetLastError();
                if (err == ERROR_IO_PENDING) {
                    DWORD waitResult = WaitForSingleObject(m_readEvent, 100);  // Short timeout
                    if (waitResult == WAIT_TIMEOUT) {
                        CancelIoEx(m_fileHandle, &readOv);
                        // Check if we should stop
                        if (m_stopRequested.load()) {
                            return;
                        }
                        continue;
                    }
                    GetOverlappedResult(m_fileHandle, &readOv, &cb, FALSE);
                } else if (err == ERROR_BROKEN_PIPE || err == ERROR_PIPE_NOT_CONNECTED) {
                    Log("Channel closed");
                    return;
                } else if (err == ERROR_OPERATION_ABORTED) {
                    // Expected when CancelIoEx is called during Stop()
                    if (m_stopRequested.load()) {
                        return;
                    }
                    continue;
                } else {
                    Log("ReadFile failed: " + std::to_string(err));
                    return;
                }
            }

            if (cb == 0) continue;

            if (auto* full = m_reassembler.PushRead(buf, cb)) {
                HandleReceivedPayload(*full);
                gotResponse = true;
            }
        }

        // Check stop flag before sleeping
        if (m_stopRequested.load()) break;

        // Sleep with periodic checks for stop
        for (int i = 0; i < kPingIntervalMs / 100 && !m_stopRequested.load(); i++) {
            Sleep(100);
        }
    }
}

} // namespace rdp::dvc::server
