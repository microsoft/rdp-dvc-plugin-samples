// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "RdpPlugin.h"
#include "BitmapRendererManager.h"
#include "../rdp-plugin-protocol/PingMessageHelper.h"
#include "../rdp-plugin-protocol/PingProtocolHandler.h"
#include "Logging.h"

#include <algorithm>
#include <cstdarg>
#include <limits>
#include <random>
#include <string>
#include <vector>
#include <atomic>

#include <ocidl.h>      // IPropertyBag
#include <combaseapi.h> // StringFromIID (usually included via Windows headers, but explicit is nice)

// ----------------------------------------------------------------------------
// Per-channel callback implementation
// ----------------------------------------------------------------------------

void RdpChannelCallback::Log(const char* format, ...)
{
    if (!m_log || !format)
        return;

    char buffer[1024]{};
    
    va_list args;
    va_start(args, format);
    vsnprintf_s(buffer, _countof(buffer), _TRUNCATE, format, args);
    va_end(args);

    std::string prefixed = m_logPrefix + buffer;
    m_log(prefixed.c_str());
}

HRESULT RdpChannelCallback::OnDataReceived(ULONG cbSize, BYTE* pBuffer)
{
    // Defensive buffer handling (requirement #6)
    // - Check for zero size
    // - Check for null pointer
    // - Check for excessive size (> MaxBufferSize)
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelcallback-ondatareceived
    
    if (cbSize == 0)
    {
        Log("[Ch%lu] OnDataReceived: cbSize=0, ignoring\n", m_channelId);
        return S_OK;
    }

    if (pBuffer == nullptr)
    {
        Log("[Ch%lu] OnDataReceived: pBuffer=nullptr, ignoring\n", m_channelId);
        return S_OK;
    }

    if (cbSize > MaxBufferSize)
    {
        Log("[Ch%lu] WARNING: OnDataReceived cbSize=%lu exceeds MaxBufferSize=%lu, ignoring\n",
            m_channelId, cbSize, MaxBufferSize);
        return S_OK;
    }

    Log("[Ch%lu] OnDataReceived: %lu bytes\n", m_channelId, cbSize);

    // Modern C++ flow matching C# pattern (requirement #1):
    // 1. COM callback receives (cbSize, pBuffer)
    // 2. Wrap as std::span<const uint8_t>(pBuffer, cbSize) - cbSize authoritative
    // 3. Call PingProtocolHandler::ProcessMessage(span)
    // 4. Result drives echo decision, render hint extraction, logging
    //
    // C# equivalent:
    //   var span = new ReadOnlySpan<byte>(pBuffer, (int)cbSize);
    //   var result = PingProtocolHandler.ProcessMessage(span);
    //
    // Docs:
    // - std::span: https://en.cppreference.com/w/cpp/container/span
    auto span = std::span<const std::uint8_t>(pBuffer, cbSize);
    auto result = PingProtocolHandler::ProcessMessage(span);

    if (result.message)
    {
        Log("[Ch%lu] Parsed PingMessage (bytesConsumed=%zu)\n", m_channelId, result.bytesConsumed);
        Log("[Ch%lu]   SequenceNumber: %u\n", m_channelId, result.message->sequence_number());
        Log("[Ch%lu]   RenderHintId: 0x%llX\n", m_channelId, result.renderHintId);
        Log("[Ch%lu]   RenderHintType: %u\n", m_channelId, result.renderHintType);

        if (result.bytesConsumed != cbSize)
        {
            Log("[Ch%lu] WARNING: %lu bytes received but only %zu consumed by one frame\n",
                m_channelId, cbSize, result.bytesConsumed);
        }

        // Handle render hints via bitmap renderer manager (requirement #7)
        // Treat renderHintId == 0 as "clear/no hint" but preserve pool across disconnect
        if (result.renderHintId != 0 && m_bitmapRendererManager)
        {
            auto manager = static_cast<BitmapRendererManager*>(m_bitmapRendererManager.get());
            if (manager)
            {
                manager->HandleRenderHint(result.renderHintId);
                Log("[Ch%lu] Render hint handled: 0x%llX (pool size: %zu)\n",
                    m_channelId, result.renderHintId, manager->GetRendererCount());
            }
        }
        else if (result.renderHintId == 0)
        {
            Log("[Ch%lu] Render hint ID is 0 (renderers preserved in pool)\n", m_channelId);
        }
    }
    else
    {
        Log("[Ch%lu] Failed to parse PingMessage\n", m_channelId);
    }

    // Echo decision driven by protocol handler (requirement #5)
    // Echo exactly cbSize bytes (cbSize authoritative, matches C# behavior)
    if (result.shouldEcho && m_channel)
    {
        // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannel-write
        HRESULT hr = m_channel->Write(cbSize, pBuffer, nullptr);
        if (FAILED(hr))
        {
            char hrBuf[32];
            sprintf_s(hrBuf, "0x%08X", static_cast<unsigned>(hr));
            Log("[Ch%lu] Write failed: %s\n", m_channelId, hrBuf);
            return hr;
        }
        Log("[Ch%lu] Echoed %lu bytes back\n", m_channelId, cbSize);
    }

    return S_OK;
}

HRESULT RdpChannelCallback::OnClose()
{
    Log("[Ch%lu] OnClose\n", m_channelId);
    m_channel = nullptr;
    return S_OK;
}

// ----------------------------------------------------------------------------
// Small helpers (encoding + COM string cleanup)
// ----------------------------------------------------------------------------

static std::string WideToAcpString(PCWSTR s)
{
    if (!s)
        return {};
    char buf[512]{};
    WideCharToMultiByte(CP_ACP, 0, s, -1, buf, static_cast<int>(sizeof(buf)), nullptr, nullptr);
    return std::string(buf);
}

static std::string BstrToAcpString(BSTR bstr)
{
    return bstr ? WideToAcpString(bstr) : std::string();
}

// Optional helper: log an HRESULT consistently.
static const char *HrToString(HRESULT hr)
{
    // You already have Logging.h; if that has an HRESULT formatter, use that instead.
    // This is intentionally minimal.
    static thread_local char s[16];
    sprintf_s(s, "0x%08X", static_cast<unsigned>(hr));
    return s;
}



// ----------------------------------------------------------------------------
// RdpPlugin
// ----------------------------------------------------------------------------

RdpPlugin::RdpPlugin(LogFunction logFunc, const char *logPrefix,
                     LockCallback incrementLock, LockCallback decrementLock)
    : m_log(std::move(logFunc)), m_logPrefix(logPrefix ? logPrefix : ""), m_incrementLock(std::move(incrementLock)), m_decrementLock(std::move(decrementLock))
{
    // COM constructors should not throw. Ensure logger is always callable.
    if (!m_log)
    {
        m_log = [](const char *) {};
    }

    Log("Constructor called (this=0x%p)\n", this);

    // Increment DLL lock count to prevent unloading while plugin exists (inproc servers).
    if (m_incrementLock)
    {
        m_incrementLock();
        Log("DLL lock incremented\n");
    }

    // Collections are initialized empty by default
}

RdpPlugin::~RdpPlugin()
{
    Log("Destructor called (this=0x%p)\n", this);

    // Note: With per-channel callbacks, individual channels manage their own lifecycle.
    // No need to track them centrally here.

    // Clean up bitmap renderers if present
    if (m_bitmapRendererManager)
    {
        auto manager = static_cast<BitmapRendererManager*>(m_bitmapRendererManager.get());
        if (manager)
        {
            manager->CleanupAllRenderers();
        }
        m_bitmapRendererManager = nullptr;
        Log("Bitmap renderer manager destroyed\n");
    }

    if (m_decrementLock)
    {
        m_decrementLock();
        Log("DLL lock decremented\n");
    }
}

void RdpPlugin::Log(const char *format, ...)
{
    char buffer[1024]{};

    va_list args;
    va_start(args, format);
    vsnprintf_s(buffer, _countof(buffer), _TRUNCATE, format, args);
    va_end(args);

    std::string msg;
    msg.reserve(m_logPrefix.size() + 1 + strlen(buffer));
    if (!m_logPrefix.empty())
    {
        msg.append(m_logPrefix);
        msg.push_back(' ');
    }
    msg.append(buffer);

    m_log(msg.c_str());
}

// ----------------------------------------------------------------------------
// IWTSPlugin
// ----------------------------------------------------------------------------

HRESULT RdpPlugin::Initialize(IWTSVirtualChannelManager *channelManager)
{
    Log("Initialize called (this=0x%p, channelManager=0x%p)\n", this, channelManager);
    if (!channelManager)
        return E_POINTER;

    m_channelManager.copy_from(channelManager);
    Log("Stored channel manager\n");

    // CreateListener registers our endpoint name (DVC channel name).
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelmanager-createlistener
    Log("Creating listener for channel: %s\n", ChannelName);

    HRESULT hr = channelManager->CreateListener(ChannelName, 0, this, m_listener.put());
    if (FAILED(hr))
    {
        Log("CreateListener failed: %s\n", HrToString(hr));
        return hr;
    }
    Log("CreateListener succeeded\n");

    // Listener configuration is exposed via IPropertyBag (optional).
    // Docs (IPropertyBag): https://learn.microsoft.com/windows/win32/api/ocidl/nn-ocidl-ipropertybag
    {
        winrt::com_ptr<IPropertyBag> propertyBag;
        hr = m_listener->GetConfiguration(propertyBag.put());
        Log("IWTSListener::GetConfiguration: %s\n", HrToString(hr));

        if (SUCCEEDED(hr) && propertyBag)
        {
            VARIANT var{};
            VariantInit(&var);

            hr = propertyBag->Read(L"DefaultConfig", &var, nullptr);
            Log("IPropertyBag::Read(DefaultConfig): %s\n", HrToString(hr));

            if (SUCCEEDED(hr) && var.vt == VT_BSTR)
            {
                Log("DefaultConfig = '%s'\n", BstrToAcpString(var.bstrVal).c_str());
            }

            VariantClear(&var);
        }
    }

    // Acquire IWTSPluginServiceProvider if supported.
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtspluginserviceprovider
    m_serviceProvider = nullptr;
    hr = channelManager->QueryInterface(IID_IWTSPluginServiceProvider, m_serviceProvider.put_void());
    if (SUCCEEDED(hr) && m_serviceProvider)
    {
        Log("Service provider acquired\n");

        // Optional: bitmap render service (mapped rendering).
        // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderservice
        winrt::com_ptr<IUnknown> service;
        hr = m_serviceProvider->GetService(RDCLIENT_BITMAP_RENDER_SERVICE, service.put());
        Log("GetService(RDCLIENT_BITMAP_RENDER_SERVICE): %s\n", HrToString(hr));

        if (SUCCEEDED(hr) && service)
        {
            winrt::com_ptr<IWTSBitmapRenderService> bitmapRenderService;
            hr = service->QueryInterface(IID_IWTSBitmapRenderService, bitmapRenderService.put_void());
            if (SUCCEEDED(hr) && bitmapRenderService)
            {
                Log("IWTSBitmapRenderService acquired, creating BitmapRendererManager\n");
                m_bitmapRendererManager = winrt::make<BitmapRendererManager>(
                    bitmapRenderService,
                    m_log,
                    m_logPrefix.c_str());
            }
            else
            {
                Log("QI(IWTSBitmapRenderService) failed: %s\n", HrToString(hr));
            }
        }

        Log("Service instantiation summary: BitmapRendererManager=%s\n",
            m_bitmapRendererManager ? "YES" : "NO");
    }
    else
    {
        Log("QI(IWTSPluginServiceProvider) failed: %s\n", HrToString(hr));
    }

    return S_OK;
}

HRESULT RdpPlugin::Connected()
{
    Log("Connected called\n");

    // Resume bitmap rendering (atomic flag change, pool preserved)
    if (m_bitmapRendererManager)
    {
        auto manager = static_cast<BitmapRendererManager*>(m_bitmapRendererManager.get());
        if (manager)
        {
            manager->OnConnected();
        }
    }

    return S_OK;
}

HRESULT RdpPlugin::Disconnected(DWORD disconnectCode)
{
    Log("Disconnected called with code: 0x%08X\n", disconnectCode);
    
    // Pause bitmap rendering (atomic flag change, pool preserved)
    // Note: We intentionally preserve renderer pool across disconnect/reconnect
    // Channels will be cleared on OnClose() for each individual channel
    if (m_bitmapRendererManager)
    {
        auto manager = static_cast<BitmapRendererManager*>(m_bitmapRendererManager.get());
        if (manager)
        {
            manager->OnDisconnected();
            Log("Preserving %zu renderers in pool for potential reconnect (paused)\n", 
                manager->GetRendererCount());
        }
    }
    
    return S_OK;
}

HRESULT RdpPlugin::Terminated()
{
    Log("Terminated called\n");

    // Clean up renderer pool on termination (requirement #7)
    // Dispose/CleanupAllRenderers ensures no leaks and threads are joinable
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-terminated
    if (m_bitmapRendererManager)
    {
        auto manager = static_cast<BitmapRendererManager*>(m_bitmapRendererManager.get());
        if (manager)
        {
            manager->CleanupAllRenderers();
        }
        m_bitmapRendererManager = nullptr;
        Log("Bitmap renderer manager destroyed\n");
    }

    m_listener = nullptr;
    m_serviceProvider = nullptr;
    m_channelManager = nullptr;

    return S_OK;
}

// ----------------------------------------------------------------------------
// IWTSListenerCallback
// ----------------------------------------------------------------------------

HRESULT RdpPlugin::OnNewChannelConnection(
    IWTSVirtualChannel *pChannel,
    BSTR data,
    BOOL *pbAccept,
    IWTSVirtualChannelCallback **ppCallback)
{
    // COM defensive programming: validate out pointers before writing through them.
    // Docs: https://learn.microsoft.com/windows/win32/com/error-handling-in-com
    if (!pbAccept || !ppCallback)
        return E_POINTER;

    *pbAccept = FALSE;
    *ppCallback = nullptr;

    if (!pChannel)
        return E_POINTER;

    // Generate unique channel ID for logging (requirement #5)
    // This allows clear identification: "[DvcPlugin][Ch42] ..."
    ULONG channelId = g_nextChannelId.fetch_add(1, std::memory_order_relaxed);

    Log("OnNewChannelConnection[Ch%lu] for %s (pChannel=0x%p)\n", channelId, ChannelName, pChannel);

    if (data)
        Log("OnNewChannelConnection[Ch%lu] data parameter: '%s'\n", channelId, BstrToAcpString(data).c_str());

    // Create dedicated per-channel callback object (requirement #5)
    // Each channel connection gets its own:
    //  - IWTSVirtualChannelCallback instance
    //  - channelId for logging
    //  - channel pointer
    //  - per-channel parsing state
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtslistenercallback-onnewchannelconnection
    auto channelCallback = winrt::make<RdpChannelCallback>(
        channelId,
        pChannel,
        m_log,
        m_logPrefix.c_str(),
        m_bitmapRendererManager);

    if (!channelCallback)
        return E_OUTOFMEMORY;

    // Return the per-channel callback to DVC framework
    // COM rule: caller receives an AddRef'ed interface pointer
    // Docs: https://learn.microsoft.com/windows/win32/com/reference-counting
    *ppCallback = channelCallback.detach();
    *pbAccept = TRUE;

    Log("OnNewChannelConnection[Ch%lu] Accepted, per-channel callback created\n", channelId);

    return S_OK;
}

// ----------------------------------------------------------------------------
// Helper functions
// ----------------------------------------------------------------------------

