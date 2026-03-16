// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// rdp_plugin.cpp - COM IWTSPlugin implementation for RDP DVC Client

#include "rdp_plugin.h"
#include <chrono>
#include <sstream>
#include <iomanip>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")

namespace rdp::dvc::client {

// {D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3} - Same CLSID as C++ sample
static const CLSID CLSID_RdpPlugin = 
    { 0xD9B80669, 0xC06A, 0x4BD1, { 0x9C, 0xB1, 0x3B, 0x71, 0x68, 0xC9, 0xE3, 0xA3 } };

RdpPlugin* g_plugin = nullptr;
static std::atomic<DWORD> g_comCookie{0};
static std::atomic<DWORD> g_comThreadId{0};
static std::atomic<bool> g_shutdownRequested{false};
static std::atomic<bool> g_serverProcessHoldAcquired{false};

static int64_t UtcTicks100ns() {
    using namespace std::chrono;
    const auto ns = duration_cast<nanoseconds>(system_clock::now().time_since_epoch()).count();
    return ns / 100;
}

// --- RdpPluginChannel ---

RdpPluginChannel::RdpPluginChannel(ULONG channelId, RdpPlugin* plugin, IWTSVirtualChannel* channel)
    : m_channelId(channelId), m_plugin(plugin), m_channel(channel) {
    if (m_channel) {
        m_channel->AddRef();
    }
    if (m_plugin) {
        m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] Created");
    }
}

RdpPluginChannel::~RdpPluginChannel() {
    if (m_plugin) {
        m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] Destroyed");
    }
    if (m_channel) {
        m_channel->Release();
    }
}

STDMETHODIMP RdpPluginChannel::QueryInterface(REFIID riid, void** ppvObject) {
    if (!ppvObject) return E_POINTER;
    
    if (riid == IID_IUnknown || riid == __uuidof(IWTSVirtualChannelCallback)) {
        *ppvObject = static_cast<IWTSVirtualChannelCallback*>(this);
        AddRef();
        return S_OK;
    }
    
    *ppvObject = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) RdpPluginChannel::AddRef() {
    return ++m_refCount;
}

STDMETHODIMP_(ULONG) RdpPluginChannel::Release() {
    ULONG count = --m_refCount;
    if (count == 0) {
        delete this;
    }
    return count;
}

STDMETHODIMP RdpPluginChannel::OnDataReceived(ULONG cbSize, BYTE* pBuffer) {
    // Defensive buffer handling (matches C++ sample)
    // - Check for zero size
    // - Check for null pointer
    // - Check for excessive size (> MaxBufferSize)
    if (!pBuffer || cbSize == 0) {
        if (m_plugin) {
            m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] OnDataReceived: " +
                (cbSize == 0 ? "cbSize=0" : "pBuffer=nullptr") + ", ignoring");
        }
        return S_OK;
    }

    if (cbSize > MaxBufferSize) {
        if (m_plugin) {
            m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] WARNING: cbSize=" + std::to_string(cbSize) +
                " exceeds MaxBufferSize=" + std::to_string(MaxBufferSize) + ", ignoring");
        }
        return S_OK;
    }

    if (m_plugin) {
        m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] OnDataReceived: " + std::to_string(cbSize) + " bytes");
    }

    // NOTE: Data from IWTSVirtualChannelCallback::OnDataReceived is the raw payload
    // without CHANNEL_PDU_HEADER - no reassembly needed unlike WTSVirtualChannelRead
    
    // Parse framed ping message for logging (like C++ sample)
    std::unique_ptr<protocol::PingMessage> msg;
    size_t bytesConsumed = 0;
    auto status = protocol::PingMessageCodec::TryParseFramed(
        std::span<const uint8_t>(pBuffer, cbSize), msg, bytesConsumed);

    if (status == protocol::FrameParseStatus::Ok && msg) {
        if (m_plugin) {
            m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] Parsed PingMessage (bytesConsumed=" +
                std::to_string(bytesConsumed) + ")");
            m_plugin->Log("[Ch" + std::to_string(m_channelId) + "]   SequenceNumber: " +
                std::to_string(msg->sequenceNumber));
            
            if (bytesConsumed != cbSize) {
                m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] WARNING: " + std::to_string(cbSize) +
                    " bytes received but only " + std::to_string(bytesConsumed) + " consumed by one frame");
            }
            
            // Notify JS layer of message (for UI updates)
            m_plugin->OnMessageReceived(msg->sequenceNumber, msg->utcTicks, msg->payload.size());
        }
    } else if (status == protocol::FrameParseStatus::InvalidFrame) {
        if (m_plugin) {
            m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] Invalid frame detected");
        }
    } else if (status == protocol::FrameParseStatus::NeedMoreData) {
        if (m_plugin) {
            m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] Need more data (partial frame)");
        }
    }

    // Echo all received bytes back (simple ping protocol - matches C++/dotnet)
    if (!m_channel) return S_OK;

    HRESULT hr = m_channel->Write(cbSize, pBuffer, nullptr);
    if (FAILED(hr)) {
        if (m_plugin) {
            m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] Write failed: 0x" +
                std::to_string(hr));
        }
        return hr;
    }

    if (m_plugin) {
        m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] Echoed " + std::to_string(cbSize) + " bytes back");
    }
    return S_OK;
}

STDMETHODIMP RdpPluginChannel::OnClose() {
    if (m_plugin) {
        m_plugin->Log("[Ch" + std::to_string(m_channelId) + "] OnClose");
    }
    m_channel = nullptr;
    return S_OK;
}

// --- RdpListenerCallback ---

RdpListenerCallback::RdpListenerCallback(RdpPlugin* plugin)
    : m_plugin(plugin) {
}

RdpListenerCallback::~RdpListenerCallback() = default;

STDMETHODIMP RdpListenerCallback::QueryInterface(REFIID riid, void** ppvObject) {
    if (!ppvObject) return E_POINTER;
    
    if (riid == IID_IUnknown || riid == __uuidof(IWTSListenerCallback)) {
        *ppvObject = static_cast<IWTSListenerCallback*>(this);
        AddRef();
        return S_OK;
    }
    
    *ppvObject = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) RdpListenerCallback::AddRef() {
    return ++m_refCount;
}

STDMETHODIMP_(ULONG) RdpListenerCallback::Release() {
    ULONG count = --m_refCount;
    if (count == 0) {
        delete this;
    }
    return count;
}

STDMETHODIMP RdpListenerCallback::OnNewChannelConnection(
    IWTSVirtualChannel* pChannel,
    BSTR data,
    BOOL* pbAccept,
    IWTSVirtualChannelCallback** ppCallback) {
    
    if (!pbAccept || !ppCallback) return E_POINTER;

    *pbAccept = FALSE;
    *ppCallback = nullptr;

    if (!pChannel) return E_POINTER;

    // Generate unique channel ID for logging (like C++ sample)
    ULONG channelId = g_nextChannelId.fetch_add(1, std::memory_order_relaxed);

    m_plugin->Log("OnNewChannelConnection[Ch" + std::to_string(channelId) + "] for " +
        std::string(RdpPlugin::kChannelName) + " (pChannel=0x" + std::to_string((uintptr_t)pChannel) + ")");
    
    if (data) {
        m_plugin->Log("OnNewChannelConnection[Ch" + std::to_string(channelId) + "] data parameter is not null");
    }
    
    auto* channelCb = new RdpPluginChannel(channelId, m_plugin, pChannel);
    *ppCallback = channelCb;
    *pbAccept = TRUE;

    m_plugin->Log("OnNewChannelConnection[Ch" + std::to_string(channelId) + "] Accepted, per-channel callback created");
    
    return S_OK;
}

// --- RdpPlugin ---

RdpPlugin::RdpPlugin() {
    g_plugin = this;
}

RdpPlugin::~RdpPlugin() {
    if (g_plugin == this) {
        g_plugin = nullptr;
    }
}

void RdpPlugin::Log(const std::string& msg) {
    if (m_logCallback) {
        m_logCallback("[RdpPlugin] " + msg);
    }
}

void RdpPlugin::OnMessageReceived(uint32_t seq, int64_t ticks, size_t payloadSize) {
    if (m_messageCallback) {
        m_messageCallback(seq, ticks, payloadSize);
    }
}

STDMETHODIMP RdpPlugin::QueryInterface(REFIID riid, void** ppvObject) {
    if (!ppvObject) return E_POINTER;
    
    if (riid == IID_IUnknown || riid == __uuidof(IWTSPlugin)) {
        *ppvObject = static_cast<IWTSPlugin*>(this);
        AddRef();
        return S_OK;
    }
    
    *ppvObject = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP_(ULONG) RdpPlugin::AddRef() {
    return ++m_refCount;
}

STDMETHODIMP_(ULONG) RdpPlugin::Release() {
    ULONG count = --m_refCount;
    if (count == 0) {
        delete this;
    }
    return count;
}

STDMETHODIMP RdpPlugin::Initialize(IWTSVirtualChannelManager* pChannelMgr) {
    Log("Initialize");
    
    if (!pChannelMgr) return E_POINTER;
    
    m_channelMgr = pChannelMgr;
    m_channelMgr->AddRef();
    
    m_listenerCallback = new RdpListenerCallback(this);
    
    HRESULT hr = m_channelMgr->CreateListener(
        kChannelName,
        0,
        m_listenerCallback,
        &m_listener);
    
    if (FAILED(hr)) {
        Log("CreateListener failed: " + std::to_string(hr));
        return hr;
    }
    
    Log("Listener created for '" + std::string(kChannelName) + "'");
    return S_OK;
}

STDMETHODIMP RdpPlugin::Connected() {
    Log("Connected");
    return S_OK;
}

STDMETHODIMP RdpPlugin::Disconnected(DWORD dwDisconnectCode) {
    Log("Disconnected: " + std::to_string(dwDisconnectCode));
    return S_OK;
}

STDMETHODIMP RdpPlugin::Terminated() {
    Log("Terminated");
    
    if (m_listener) {
        m_listener->Release();
        m_listener = nullptr;
    }
    
    if (m_listenerCallback) {
        m_listenerCallback->Release();
        m_listenerCallback = nullptr;
    }
    
    if (m_channelMgr) {
        m_channelMgr->Release();
        m_channelMgr = nullptr;
    }
    return S_OK;
}

// --- RdpPluginClassFactory ---

STDMETHODIMP RdpPluginClassFactory::QueryInterface(REFIID riid, void** ppvObject) {
    if (!ppvObject) return E_POINTER;
    
    if (riid == IID_IUnknown || riid == IID_IClassFactory) {
        *ppvObject = static_cast<IClassFactory*>(this);
        AddRef();
        return S_OK;
    }
    
    *ppvObject = nullptr;
    return E_NOINTERFACE;
}

STDMETHODIMP RdpPluginClassFactory::CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppvObject) {
    if (pUnkOuter) return CLASS_E_NOAGGREGATION;
    if (!ppvObject) return E_POINTER;
    
    auto* plugin = new RdpPlugin();
    HRESULT hr = plugin->QueryInterface(riid, ppvObject);
    plugin->Release();
    
    return hr;
}

// --- COM LocalServer ---

static RdpPluginClassFactory g_factory;

HRESULT RegisterLocalServer() {
    // Reset shutdown state for fresh start
    ResetShutdownState();
    
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr)) return hr;
    
    DWORD cookie = 0;
    hr = CoRegisterClassObject(
        CLSID_RdpPlugin,
        &g_factory,
        CLSCTX_LOCAL_SERVER,
        REGCLS_MULTIPLEUSE,
        &cookie);
    
    if (SUCCEEDED(hr)) {
        g_comCookie.store(cookie);
        CoAddRefServerProcess();
        g_serverProcessHoldAcquired.store(true);
    }
    
    return hr;
}

void ReleaseServerProcessHold() {
    if (g_serverProcessHoldAcquired.exchange(false)) {
        CoReleaseServerProcess();
    }
}

void UnregisterLocalServer() {
    DWORD cookie = g_comCookie.exchange(0);
    if (cookie != 0) {
        CoRevokeClassObject(cookie);
    }
    CoUninitialize();
    g_comThreadId.store(0);
}

void RunMessageLoop() {
    // Create a message queue for this thread by calling PeekMessage
    MSG msg;
    PeekMessage(&msg, nullptr, 0, 0, PM_NOREMOVE);
    
    // Signal that message queue is ready
    g_comThreadId.store(GetCurrentThreadId());
    
    while (!g_shutdownRequested.load()) {
        // Use MsgWaitForMultipleObjects with timeout to allow checking shutdown flag
        DWORD result = MsgWaitForMultipleObjects(0, nullptr, FALSE, 100, QS_ALLINPUT);
        
        if (result == WAIT_OBJECT_0) {
            // Messages available
            while (PeekMessage(&msg, nullptr, 0, 0, PM_REMOVE)) {
                if (msg.message == WM_QUIT) {
                    return;
                }
                TranslateMessage(&msg);
                DispatchMessage(&msg);
            }
        }
        // WAIT_TIMEOUT: continue loop and check shutdown flag
    }
}

void RequestShutdown() {
    g_shutdownRequested.store(true);
    DWORD threadId = g_comThreadId.load();
    if (threadId != 0) {
        PostThreadMessage(threadId, WM_QUIT, 0, 0);
    }
}

void ResetShutdownState() {
    g_shutdownRequested.store(false);
    g_comThreadId.store(0);
}

} // namespace rdp::dvc::client
