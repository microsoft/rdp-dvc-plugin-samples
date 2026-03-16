// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// rdp_plugin.h - COM IWTSPlugin implementation for RDP DVC Client

#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <wtsapi32.h>
#include <pchannel.h>
#include <tsvirtualchannels.h>
#include <atomic>
#include <functional>
#include <memory>
#include <string>
#include <vector>
#include "../common/ping_message.h"
#include "../common/ping_message_codec.h"

namespace rdp::dvc::client {

// Forward declarations
class RdpPlugin;
class RdpListenerCallback;
class RdpPluginChannel;

// Callbacks to JS layer
using LogCallback = std::function<void(const std::string&)>;
using MessageCallback = std::function<void(uint32_t seq, int64_t ticks, size_t payloadSize)>;

// Global channel ID counter for logging (atomic increment)
inline std::atomic<ULONG> g_nextChannelId{ 1 };

// IWTSPluginChannel implementation
class RdpPluginChannel : public IWTSVirtualChannelCallback {
public:
    RdpPluginChannel(ULONG channelId, RdpPlugin* plugin, IWTSVirtualChannel* channel);
    virtual ~RdpPluginChannel();

    // IUnknown
    STDMETHOD(QueryInterface)(REFIID riid, void** ppvObject) override;
    STDMETHOD_(ULONG, AddRef)() override;
    STDMETHOD_(ULONG, Release)() override;

    // IWTSVirtualChannelCallback
    STDMETHOD(OnDataReceived)(ULONG cbSize, BYTE* pBuffer) override;
    STDMETHOD(OnClose)() override;

    IWTSVirtualChannel* GetChannel() const { return m_channel; }
    ULONG GetChannelId() const { return m_channelId; }

private:
    static constexpr ULONG MaxBufferSize = 16u * 1024u * 1024u; // 16 MB

    ULONG m_channelId;
    std::atomic<ULONG> m_refCount{1};
    RdpPlugin* m_plugin;
    IWTSVirtualChannel* m_channel;
};

// IWTSListenerCallback implementation
class RdpListenerCallback : public IWTSListenerCallback {
public:
    RdpListenerCallback(RdpPlugin* plugin);
    virtual ~RdpListenerCallback();

    // IUnknown
    STDMETHOD(QueryInterface)(REFIID riid, void** ppvObject) override;
    STDMETHOD_(ULONG, AddRef)() override;
    STDMETHOD_(ULONG, Release)() override;

    // IWTSListenerCallback
    STDMETHOD(OnNewChannelConnection)(
        IWTSVirtualChannel* pChannel,
        BSTR data,
        BOOL* pbAccept,
        IWTSVirtualChannelCallback** ppCallback) override;

private:
    std::atomic<ULONG> m_refCount{1};
    RdpPlugin* m_plugin;
};

// IWTSPlugin implementation
class RdpPlugin : public IWTSPlugin {
public:
    RdpPlugin();
    virtual ~RdpPlugin();

    // IUnknown
    STDMETHOD(QueryInterface)(REFIID riid, void** ppvObject) override;
    STDMETHOD_(ULONG, AddRef)() override;
    STDMETHOD_(ULONG, Release)() override;

    // IWTSPlugin
    STDMETHOD(Initialize)(IWTSVirtualChannelManager* pChannelMgr) override;
    STDMETHOD(Connected)() override;
    STDMETHOD(Disconnected)(DWORD dwDisconnectCode) override;
    STDMETHOD(Terminated)() override;

    // Public API
    void SetLogCallback(LogCallback cb) { m_logCallback = std::move(cb); }
    void SetMessageCallback(MessageCallback cb) { m_messageCallback = std::move(cb); }
    
    void Log(const std::string& msg);
    void OnMessageReceived(uint32_t seq, int64_t ticks, size_t payloadSize);

    static constexpr const char* kChannelName = "dvc::sample::simpleplugin";
    static constexpr size_t kPingPayloadSize = 5120;

private:
    std::atomic<ULONG> m_refCount{1};
    IWTSVirtualChannelManager* m_channelMgr = nullptr;
    IWTSListener* m_listener = nullptr;
    RdpListenerCallback* m_listenerCallback = nullptr;
    RdpPluginChannel* m_activeChannel = nullptr;
    
    LogCallback m_logCallback;
    MessageCallback m_messageCallback;
};

// Class factory for COM activation
class RdpPluginClassFactory : public IClassFactory {
public:
    // IUnknown
    STDMETHOD(QueryInterface)(REFIID riid, void** ppvObject) override;
    STDMETHOD_(ULONG, AddRef)() override { return 1; }
    STDMETHOD_(ULONG, Release)() override { return 1; }

    // IClassFactory
    STDMETHOD(CreateInstance)(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) override;
    STDMETHOD(LockServer)(BOOL fLock) override { return S_OK; }
};

// Global plugin instance (for callbacks from JS)
extern RdpPlugin* g_plugin;

// COM LocalServer entry point
HRESULT RegisterLocalServer();
void UnregisterLocalServer();
void ReleaseServerProcessHold();
void RunMessageLoop();
void RequestShutdown();
void ResetShutdownState();

} // namespace rdp::dvc::client
