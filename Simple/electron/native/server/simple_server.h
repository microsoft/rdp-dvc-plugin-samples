// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
// simple_server.h - DVC Server implementation using WTS API

#include <windows.h>
#include <wtsapi32.h>
#include <pchannel.h>

#include <atomic>
#include <functional>
#include <memory>
#include <mutex>
#include <queue>
#include <string>
#include <thread>
#include <vector>
#include <condition_variable>

#include "ping_message_codec.h"

namespace rdp::dvc::server {

// Log callback type
using LogCallback = std::function<void(const std::string&)>;

// Message received callback type  
using MessageCallback = std::function<void(uint32_t seq, int64_t ticks, size_t payloadSize)>;

/// DVC fragment reassembler
class DvcReassembler {
public:
    std::vector<uint8_t>* PushRead(const uint8_t* buf, DWORD cb);
    void Reset();

private:
    std::vector<uint8_t> m_buffer;
    bool m_hasStarted = false;
    std::vector<uint8_t> m_result;
};

/// Simple DVC Server
class SimpleServer {
public:
    SimpleServer();
    ~SimpleServer();

    // Configuration
    void SetLogCallback(LogCallback cb) { m_logCallback = std::move(cb); }
    void SetMessageCallback(MessageCallback cb) { m_messageCallback = std::move(cb); }
    void SetUseFileHandle(bool enabled) { m_useFileHandle = enabled; }

    // Lifecycle
    bool Start();
    void Stop();
    bool IsRunning() const { return m_running.load(); }

    // Status
    bool IsChannelOpen() const { return m_channel != nullptr; }

private:
    void Log(const std::string& msg);
    bool OpenChannel();
    void CloseChannel();
    void RunLoop();
    void RunWtsMode();
    void RunFileHandleMode();

    std::vector<uint8_t> BuildPingFrame(uint32_t seq);
    void HandleReceivedPayload(const std::vector<uint8_t>& data);

    // Thread-safe message queue
    bool EnqueueWrite(std::vector<uint8_t> data);
    bool DequeueWrite(std::vector<uint8_t>& data, std::chrono::milliseconds timeout);

    static constexpr const char* kChannelName = "dvc::sample::simpleplugin";
    static constexpr DWORD kWtsReadTimeoutMs = 100;  // Short timeout for responsive shutdown
    static constexpr DWORD kPingIntervalMs = 1000;
    static constexpr size_t kMaxWriteQueueSize = 100;
    static constexpr size_t kPingPayloadSize = protocol::PingMessageCodec::DEFAULT_PAYLOAD_SIZE;

    LogCallback m_logCallback;
    MessageCallback m_messageCallback;
    bool m_useFileHandle = false;

    std::atomic<bool> m_running{false};
    std::atomic<bool> m_stopRequested{false};
    std::thread m_thread;

    HANDLE m_channel = nullptr;
    HANDLE m_fileHandle = nullptr;
    HANDLE m_readEvent = nullptr;
    HANDLE m_writeEvent = nullptr;

    uint32_t m_sequence = 1;
    DvcReassembler m_reassembler;

    std::mutex m_queueMutex;
    std::condition_variable m_queueCv;
    std::queue<std::vector<uint8_t>> m_writeQueue;
};

} // namespace rdp::dvc::server
