// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
//
// RdpPlugin.h
//
// Client-side RDP Dynamic Virtual Channel (DVC) plugin.
//
// High-level lifecycle:
//   1) RDP client / RDC loads the plugin and calls IWTSPlugin::Initialize()
//   2) Plugin calls IWTSVirtualChannelManager::CreateListener() to listen on a DVC name
//   3) Server connects -> IWTSListenerCallback::OnNewChannelConnection()
//   4) Data arrives -> IWTSVirtualChannelCallback::OnDataReceived()
//   5) Session ends / channel closes -> OnClose(), Disconnected(), Terminated()
//
// Docs:
// - IWTSPlugin::Initialize: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-initialize
// - IWTSVirtualChannelManager: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsvirtualchannelmanager
// - CreateListener: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelmanager-createlistener
// - Listener flow: https://learn.microsoft.com/windows/win32/termserv/starting-a-dvc-listener
// - Accepting connections: https://learn.microsoft.com/windows/win32/termserv/accepting-a-connection
// - OnDataReceived: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelcallback-ondatareceived
// - IWTSPluginServiceProvider: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtspluginserviceprovider
// - Bitmap render service: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderservice
//

// Keep Windows headers lean and predictable.
// Docs: https://learn.microsoft.com/windows/win32/winprog/using-the-windows-headers
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

// Prevent <windows.h> from defining min/max macros that break std::numeric_limits<T>::max() etc.
// Docs: https://learn.microsoft.com/windows/win32/winprog/using-the-windows-headers#avoid-conflicts-with-min-and-max
#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>

// tsvirtualchannels.h defines the COM interfaces for DVC plugins (IWTSPlugin, IWTSVirtualChannel*, ...).
#include <tsvirtualchannels.h>

// C++/WinRT provides modern C++ projections for COM and Windows Runtime.
// Docs: https://learn.microsoft.com/windows/uwp/cpp-and-winrt-apis/
#include <winrt/base.h>

#include <cstdint>
#include <cstdarg>
#include <functional>
#include <map>
#include <unordered_map>
#include <memory>
#include <mutex>
#include <string>

// Forward declarations
class BitmapRendererManager;
class RdpPlugin;

using winrt::com_ptr;

// Global channel ID counter for logging (atomic increment)
static std::atomic<ULONG> g_nextChannelId{ 1 };

//
// Logging contract
//
using LogFunction = std::function<void(const char*)>;

//
// DLL lifetime management callbacks (in-proc COM servers)
//
// In classic in-proc COM, DllCanUnloadNow() typically depends on a global lock count.
// If your DLL exports DllGetClassObject, you usually increment the lock when COM objects are alive.
// Docs:
// - Classic COM server patterns: https://learn.microsoft.com/windows/win32/com/in-process-servers
using LockCallback = std::function<void()>;

/// <summary>
/// Per-channel callback object.
/// 
/// Why per-channel:
/// - COM design: each channel connection should have its own IWTSVirtualChannelCallback
/// - Isolation: parsing state, buffers, and channel lifetime are independent
/// - Logging: channelId allows clear identification in logs ("[DvcPlugin][Ch42] ...")
/// - Thread-safety: avoids global state contention
///
/// Docs:
/// - IWTSVirtualChannelCallback: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsvirtualchannelcallback
/// </summary>
class RdpChannelCallback :
    public winrt::implements<RdpChannelCallback, IWTSVirtualChannelCallback>
{
public:
    RdpChannelCallback(
        ULONG channelId,
        IWTSVirtualChannel* pChannel,
        LogFunction logFunc,
        const char* logPrefix,
        winrt::com_ptr<IWTSBitmapRendererCallback> bitmapManager)
        : m_channelId(channelId)
        , m_log(std::move(logFunc))
        , m_logPrefix(logPrefix ? logPrefix : "")
        , m_bitmapRendererManager(bitmapManager)
    {
        m_channel.copy_from(pChannel);
        Log("[Ch%lu] Created\n", m_channelId);
    }

    ~RdpChannelCallback() override
    {
        Log("[Ch%lu] Destroyed\n", m_channelId);
    }

    // IWTSVirtualChannelCallback
    IFACEMETHODIMP OnDataReceived(ULONG cbSize, BYTE* pBuffer) override;
    IFACEMETHODIMP OnClose() override;

    ULONG GetChannelId() const { return m_channelId; }

private:
    static constexpr ULONG MaxBufferSize = 16u * 1024u * 1024u; // 16 MB

    void Log(const char* format, ...);

    ULONG m_channelId;
    winrt::com_ptr<IWTSVirtualChannel> m_channel;
    LogFunction m_log;
    std::string m_logPrefix;
    winrt::com_ptr<IWTSBitmapRendererCallback> m_bitmapRendererManager;

    // Per-channel parsing state (if needed for multi-frame reassembly)
    std::vector<BYTE> m_receiveBuffer;
};

/// <summary>
/// RDP client-side DVC plugin implementation.
///
/// Threading model:
/// - DVC callbacks may occur on arbitrary threads controlled by the RDP stack.
/// - Do not assume calls are serialized unless you implement your own synchronization.
/// - If you touch shared state (e.g., m_channel, renderer objects), guard it.
///
/// Docs:
/// - Free-threaded COM / apartments (background): https://learn.microsoft.com/windows/win32/com/processes--threads--and-apartments
/// </summary>
class RdpPlugin :
    public winrt::implements<
        RdpPlugin,
        IWTSPlugin,
        IWTSListenerCallback>
{
public:
    // The plugin is constructed by your class factory. Keep it lightweight.
    // If you need to do heavy init, do it in IWTSPlugin::Initialize where you have channelManager.
    RdpPlugin(
        LogFunction logFunc,
        const char* logPrefix,
        LockCallback incrementLock = nullptr,
        LockCallback decrementLock = nullptr);

    ~RdpPlugin() override;

    RdpPlugin(const RdpPlugin&) = delete;
    RdpPlugin& operator=(const RdpPlugin&) = delete;

    // IWTSPlugin -------------------------------------------------------------

    // Called once by the RDP client to initialize the plugin.
    // Typical responsibilities:
    //  - store IWTSVirtualChannelManager
    //  - optionally QI for IWTSPluginServiceProvider to obtain services
    //  - CreateListener(channelName, ...) to accept server connections
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-initialize
    IFACEMETHODIMP Initialize(IWTSVirtualChannelManager* channelManager) override;

    // Called when the RDP connection becomes active.
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-connected
    IFACEMETHODIMP Connected() override;

    // Called when the RDP connection is disconnected (reason in disconnectCode).
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-disconnected
    IFACEMETHODIMP Disconnected(DWORD disconnectCode) override;

    // Called when the plugin is being unloaded.
    // Use this to release resources and reduce DLL lock count if applicable.
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-terminated
    IFACEMETHODIMP Terminated() override;

    // IWTSListenerCallback ---------------------------------------------------

    // Called when the server opens a channel with the name you registered in CreateListener().
    //
    // pbAccept:
    //  - set *pbAccept = TRUE to accept
    //  - set *ppCallback = this (AddRef implied by COM rules)
    //
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtslistenercallback-onnewchannelconnection
    IFACEMETHODIMP OnNewChannelConnection(
        IWTSVirtualChannel* pChannel,
        BSTR data,
        BOOL* pbAccept,
        IWTSVirtualChannelCallback** ppCallback) override;

private:
    // -----------------------------------------------------------------------
    // Constants / limits
    // -----------------------------------------------------------------------

    // DVC endpoint name. Must match what the server side opens.
    // CreateListener docs:
    //   https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelmanager-createlistener
    static constexpr const char* ChannelName = "dvc::sample::advancedplugin";

    // -----------------------------------------------------------------------
    // Logging
    // -----------------------------------------------------------------------
    LogFunction m_log;
    std::string m_logPrefix;

    // printf-style helper (implementation should use vsnprintf_s and avoid buffer overruns).
    // Docs (printf family): https://en.cppreference.com/w/cpp/io/c/fprintf
    void Log(const char* format, ...);

    // -----------------------------------------------------------------------
    // COM objects (C++/WinRT com_ptr manages AddRef/Release)
    // Docs: https://learn.microsoft.com/windows/uwp/cpp-and-winrt-apis/interop-winrt-abi#com_ptr
    // -----------------------------------------------------------------------
    winrt::com_ptr<IWTSVirtualChannelManager> m_channelManager;
    winrt::com_ptr<IWTSPluginServiceProvider> m_serviceProvider;
    winrt::com_ptr<IWTSListener> m_listener;

    // -----------------------------------------------------------------------
    // Optional bitmap rendering support (shared across all channels)
    // -----------------------------------------------------------------------
    winrt::com_ptr<IWTSBitmapRendererCallback> m_bitmapRendererManager;

    // -----------------------------------------------------------------------
    // In-proc server lifetime hooks
    // -----------------------------------------------------------------------
    LockCallback m_incrementLock;
    LockCallback m_decrementLock;
};
