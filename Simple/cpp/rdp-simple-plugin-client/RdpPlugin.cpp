// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "RdpPlugin.h"
#include "../rdp-simple-plugin-protocol/PingMessageCodec.h"

#include <cstdarg>
#include <cstdio>   // vsnprintf_s
#include <cstring>  // strlen
#include <string>
#include <span>
#include <memory>

// ----------------------------------------------------------------------------
// Shared logging helper
// ----------------------------------------------------------------------------

static void LogV(
    const LogFunction& sink,
    std::string_view prefix,
    const char* format,
    va_list args)
{
    if (!sink || !format) return;

    char buf[1024]{};
    vsnprintf_s(buf, _countof(buf), _TRUNCATE, format, args);

    if (prefix.empty()) {
        sink(buf);
        return;
    }

    std::string msg;
    msg.reserve(prefix.size() + std::strlen(buf));
    msg.append(prefix);
    msg.append(buf);
    sink(msg);
}

// ----------------------------------------------------------------------------
// Per-channel callback implementation
// ----------------------------------------------------------------------------

void RdpChannelCallback::Log(const char* format, ...)
{
    va_list args;
    va_start(args, format);
    LogV(m_log, m_logPrefix, format, args);
    va_end(args);
}

HRESULT RdpChannelCallback::OnDataReceived(ULONG cbSize, BYTE* pBuffer)
{
    // Defensive buffer handling (requirement #6)
    // - Check for zero size
    // - Check for null pointer
    // - Check for excessive size (> MaxBufferSize)
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelcallback-ondatareceived
    
    if (!pBuffer || cbSize == 0) {
        Log("[Ch%lu] OnDataReceived: %s, ignoring\n", m_channelId,
            cbSize == 0 ? "cbSize=0" : "pBuffer=nullptr");
        return S_OK;
    }

    if (cbSize > MaxBufferSize) {
        Log("[Ch%lu] WARNING: cbSize=%lu exceeds MaxBufferSize=%lu, ignoring\n",
            m_channelId, cbSize, MaxBufferSize);
        return S_OK;
    }

    Log("[Ch%lu] OnDataReceived: %lu bytes\n", m_channelId, cbSize);

    // Parse framed ping message directly (no handler abstraction)
    auto bytes = std::span<const std::uint8_t>(
        reinterpret_cast<const std::uint8_t*>(pBuffer),
        cbSize);
    std::unique_ptr<rdp::plugin::protocol::PingMessage> message;
    std::size_t bytesConsumed = 0;

    FrameParseStatus status = PingMessageCodec::TryParseFramed(bytes, message, bytesConsumed);

    if (status == FrameParseStatus::Ok && message)
    {
        Log("[Ch%lu] Parsed PingMessage (bytesConsumed=%zu)\n", m_channelId, bytesConsumed);
        Log("[Ch%lu]   SequenceNumber: %u\n", m_channelId, message->sequenceNumber);

        if (bytesConsumed != cbSize)
        {
            Log("[Ch%lu] WARNING: %lu bytes received but only %zu consumed by one frame\n",
                m_channelId, cbSize, bytesConsumed);
        }
    }
    else if (status == FrameParseStatus::InvalidFrame)
    {
        Log("[Ch%lu] Invalid frame detected\n", m_channelId);
    }
    else if (status == FrameParseStatus::NeedMoreData)
    {
        Log("[Ch%lu] Need more data (partial frame)\n", m_channelId);
    }

    // Echo all received bytes (simple ping protocol)
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannel-write
    if (!m_channel) return S_OK;

    HRESULT hr = m_channel->Write(cbSize, pBuffer, nullptr);
    if (FAILED(hr)) {
        Log("[Ch%lu] Write failed: 0x%08X\n", m_channelId, (unsigned)hr);
        return hr;
    }

    Log("[Ch%lu] Echoed %lu bytes back\n", m_channelId, cbSize);
    return S_OK;
}

HRESULT RdpChannelCallback::OnClose()
{
    Log("[Ch%lu] OnClose\n", m_channelId);
    m_channel = nullptr;
    return S_OK;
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
        m_log = [](std::string_view) {};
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

    if (m_decrementLock)
    {
        m_decrementLock();
        Log("DLL lock decremented\n");
    }
}

void RdpPlugin::Log(const char *format, ...)
{
    va_list args;
    va_start(args, format);
    LogV(m_log, m_logPrefix, format, args);
    va_end(args);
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
        Log("CreateListener failed: 0x%08X\n", (unsigned)hr);
        return hr;
    }
    Log("CreateListener succeeded\n");

    return S_OK;
}

HRESULT RdpPlugin::Connected()
{
    Log("Connected called\n");
    return S_OK;
}

HRESULT RdpPlugin::Disconnected(DWORD disconnectCode)
{
    Log("Disconnected called with code: 0x%08X\n", disconnectCode);
    return S_OK;
}

HRESULT RdpPlugin::Terminated()
{
    Log("Terminated called\n");

    m_listener = nullptr;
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
    {
        Log("OnNewChannelConnection[Ch%lu] data parameter is not null\n", channelId);
    }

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
        m_logPrefix);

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

