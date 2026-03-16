// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#include "BitmapRendererManager.h"
#include "Logging.h"

#include <cstdarg>
#include <algorithm>
#include <chrono>

// Optional helper: log an HRESULT consistently.
static const char* HrToString(HRESULT hr)
{
    static thread_local char s[16];
    sprintf_s(s, "0x%08X", static_cast<unsigned>(hr));
    return s;
}

// ----------------------------------------------------------------------------
// BitmapRendererManager
// ----------------------------------------------------------------------------

BitmapRendererManager::BitmapRendererManager(
    winrt::com_ptr<IWTSBitmapRenderService> bitmapRenderService,
    LogFunction logFunc,
    const char* logPrefix)
    : m_bitmapRenderService(std::move(bitmapRenderService))
    , m_log(std::move(logFunc))
    , m_logPrefix(logPrefix ? logPrefix : "")
{
    if (!m_log)
    {
        m_log = [](const char*) {};
    }

    // Default target size: 800x600 (atomic initialization in header)
    Log("BitmapRendererManager created\n");
}

BitmapRendererManager::~BitmapRendererManager()
{
    Log("BitmapRendererManager destructor\n");
    CleanupAllRenderers();
}

void BitmapRendererManager::Log(const char* format, ...)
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
// IWTSBitmapRendererCallback
// ----------------------------------------------------------------------------

HRESULT BitmapRendererManager::OnTargetSizeChanged(RECT rcNewSize)
{
    const int width = static_cast<int>(rcNewSize.right - rcNewSize.left);
    const int height = static_cast<int>(rcNewSize.bottom - rcNewSize.top);

    Log("OnTargetSizeChanged: left=%d top=%d right=%d bottom=%d\n",
        rcNewSize.left, rcNewSize.top, rcNewSize.right, rcNewSize.bottom);

    // Lock-free update (atomic stores)
    m_targetWidth.store(width, std::memory_order_release);
    m_targetHeight.store(height, std::memory_order_release);

    Log("Target size updated: %dx%d (lock-free atomic)\n", width, height);
    return S_OK;
}

void BitmapRendererManager::OnDisconnected()
{
    int prev = m_paused.exchange(1, std::memory_order_acq_rel);
    Log("Bitmap rendering paused (was %s)\n", prev ? "paused" : "active");
}

void BitmapRendererManager::OnConnected()
{
    int prev = m_paused.exchange(0, std::memory_order_acq_rel);
    Log("Bitmap rendering resumed (was %s)\n", prev ? "paused" : "active");
}

// ----------------------------------------------------------------------------
// Public API
// ----------------------------------------------------------------------------

void BitmapRendererManager::HandleRenderHint(ULONGLONG renderHintId)
{
    if (renderHintId != 0)
    {
        // Get or create renderer from persistent pool
        auto renderer = GetOrCreateRenderer(renderHintId);
        if (renderer)
        {
            Log("Renderer ready for RenderHintId: 0x%llX (pool size: %zu)\n",
                renderHintId, GetRendererCount());
        }
    }
    else
    {
        // render_hint_id == 0 means clear hints (we preserve by default)
        Log("Render hint ID is 0 (renderers preserved in pool)\n");
    }
}

void BitmapRendererManager::RemoveRenderer(ULONGLONG mappingId)
{
    std::shared_ptr<RendererThreadData> threadData;

    {
        std::lock_guard<std::mutex> lock(m_rendererPoolMutex);
        auto it = m_rendererPool.find(mappingId);
        if (it == m_rendererPool.end())
            return;
        threadData = it->second;
        m_rendererPool.erase(it);
    }

    // Stop render thread
    if (threadData)
    {
        threadData->shouldExit.store(true, std::memory_order_release);
        if (threadData->renderThread.joinable())
        {
            threadData->renderThread.join();
            Log("Render thread stopped for 0x%llX\n", mappingId);
        }

        // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsbitmaprenderer-removemapping
        if (threadData->renderer)
        {
            HRESULT hr = threadData->renderer->RemoveMapping();
            if (FAILED(hr))
                Log("RemoveMapping failed for 0x%llX: %s\n", mappingId, HrToString(hr));
            else
                Log("RemoveMapping succeeded for 0x%llX\n", mappingId);
        }
    }

    Log("Renderer removed from pool (pool size: %zu)\n", GetRendererCount());
}

void BitmapRendererManager::CleanupAllRenderers()
{
    std::vector<std::shared_ptr<RendererThreadData>> threadsToStop;

    {
        std::lock_guard<std::mutex> lock(m_rendererPoolMutex);

        if (m_rendererPool.empty())
            return;

        Log("Cleaning up all renderers in pool (count: %zu)\n", m_rendererPool.size());

        // Signal all threads to stop
        for (auto& pair : m_rendererPool)
        {
            if (pair.second)
            {
                pair.second->shouldExit.store(true, std::memory_order_release);
                threadsToStop.push_back(pair.second);
            }
        }

        m_rendererPool.clear();
    }

    // Join all threads outside the lock
    for (auto& threadData : threadsToStop)
    {
        if (threadData->renderThread.joinable())
        {
            threadData->renderThread.join();
            Log("Render thread joined\n");
        }

        if (threadData->renderer)
        {
            HRESULT hr = threadData->renderer->RemoveMapping();
            if (FAILED(hr))
                Log("RemoveMapping failed: %s\n", HrToString(hr));
            else
                Log("RemoveMapping succeeded\n");
        }
    }

    Log("All renderers cleaned up from pool\n");
}

size_t BitmapRendererManager::GetRendererCount() const
{
    std::lock_guard<std::mutex> lock(m_rendererPoolMutex);
    return m_rendererPool.size();
}

// ----------------------------------------------------------------------------
// Internal helpers
// ----------------------------------------------------------------------------

std::shared_ptr<BitmapRendererManager::RendererThreadData> 
BitmapRendererManager::GetOrCreateRenderer(ULONGLONG mappingId)
{
    if (!m_bitmapRenderService)
        return nullptr;

    // Double-check pattern: First check without creating (fast path)
    {
        std::lock_guard<std::mutex> lock(m_rendererPoolMutex);
        auto it = m_rendererPool.find(mappingId);
        if (it != m_rendererPool.end())
        {
            Log("Reusing renderer from pool for ID 0x%llX\n", mappingId);
            return it->second;
        }
    }

    // Not found - create renderer OUTSIDE lock (prevents deadlock)
    // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsbitmaprenderservice-getmappedrenderer
    Log("Creating new renderer for mappingId=0x%llX\n", mappingId);

    winrt::com_ptr<IWTSBitmapRenderer> renderer;
    HRESULT hr = m_bitmapRenderService->GetMappedRenderer(mappingId, this, renderer.put());
    if (FAILED(hr) || !renderer)
    {
        Log("GetMappedRenderer failed: %s\n", HrToString(hr));
        return nullptr;
    }

    auto threadData = std::make_shared<RendererThreadData>();
    threadData->shouldExit.store(false, std::memory_order_release);
    threadData->rainbowOffset = 0;

    // Marshal the renderer interface to a stream so the render thread can unmarshal it
    // Docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-comarshalinterthreadinterfaceinstream
    hr = CoMarshalInterThreadInterfaceInStream(__uuidof(IWTSBitmapRenderer), renderer.get(), threadData->marshaledRenderer.put());
    if (FAILED(hr))
    {
        Log("Failed to marshal renderer interface: %s\n", HrToString(hr));
        return nullptr;
    }

    // Keep the original renderer pointer for cleanup
    threadData->renderer = renderer;

    // Check again under lock before inserting (race condition guard)
    {
        std::lock_guard<std::mutex> lock(m_rendererPoolMutex);
        auto it = m_rendererPool.find(mappingId);
        if (it != m_rendererPool.end())
        {
            // Another thread created it first - use theirs
            Log("Renderer created concurrently, using existing for ID 0x%llX\n", mappingId);
            return it->second;
        }

        // Start rendering thread at 30fps
        threadData->renderThread = std::thread(&BitmapRendererManager::RenderThreadFunc, this, mappingId);

        m_rendererPool[mappingId] = threadData;
        Log("Renderer created with dedicated thread at 30fps (pool size: %zu)\n", m_rendererPool.size());
        return threadData;
    }
}

void BitmapRendererManager::RenderThreadFunc(ULONGLONG mappingId)
{
    // Initialize COM for this thread (MTA - multithreaded apartment)
    // Required to call COM interfaces from this thread
    HRESULT hrCom = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    bool comInitialized = SUCCEEDED(hrCom);

    Log("Render thread started for ID 0x%llX (COM init: %s)\n",
        mappingId, comInitialized ? "OK" : HrToString(hrCom));

    // Unmarshal the renderer interface for this thread
    winrt::com_ptr<IWTSBitmapRenderer> threadRenderer;
    {
        std::lock_guard<std::mutex> lock(m_rendererPoolMutex);
        auto it = m_rendererPool.find(mappingId);
        if (it != m_rendererPool.end() && it->second->marshaledRenderer)
        {
            // Unmarshal the interface on this thread
            // Docs: https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-cogetinterfaceandreleasestream
            // Note: CoGetInterfaceAndReleaseStream releases the stream, so we must detach it first
            IStream* streamPtr = it->second->marshaledRenderer.detach();
            HRESULT hr = CoGetInterfaceAndReleaseStream(
                streamPtr,
                __uuidof(IWTSBitmapRenderer),
                threadRenderer.put_void());

            if (FAILED(hr))
            {
                Log("Failed to unmarshal renderer interface: %s\n", HrToString(hr));
                if (comInitialized)
                    CoUninitialize();
                return;
            }

            Log("Renderer interface unmarshaled successfully\n");
        }
        else
        {
            Log("No marshaled renderer found for ID 0x%llX\n", mappingId);
            if (comInitialized)
                CoUninitialize();
            return;
        }
    }

    const int targetFPS = 30;
    const auto frameDuration = std::chrono::milliseconds(1000 / targetFPS); // ~33ms
    auto nextFrameTime = std::chrono::steady_clock::now() + frameDuration;

    while (true)
    {
        std::shared_ptr<RendererThreadData> threadData;
        {
            std::lock_guard<std::mutex> lock(m_rendererPoolMutex);
            auto it = m_rendererPool.find(mappingId);
            if (it != m_rendererPool.end())
                threadData = it->second;
        }

        if (!threadData || threadData->shouldExit.load(std::memory_order_acquire))
            break;

        // Check pause flag (lock-free)
        bool paused = (m_paused.load(std::memory_order_acquire) != 0);
        if (!paused)
        {
            // Read target size (lock-free)
            const int width = m_targetWidth.load(std::memory_order_acquire);
            const int height = m_targetHeight.load(std::memory_order_acquire);

            if (width > 0 && height > 0 && threadRenderer)
            {
                const int stride = width * 4; // BGRA32
                const size_t bitmapSize = static_cast<size_t>(stride * height);

                // Reuse buffer (allocation-free)
                if (threadData->bitmapBuffer.size() != bitmapSize)
                    threadData->bitmapBuffer.resize(bitmapSize);

                // Generate scrolling rainbow pattern
                GenerateRainbowFrame(threadData->bitmapBuffer, width, height, threadData->rainbowOffset);
                threadData->rainbowOffset = (threadData->rainbowOffset + 1) % height;

                // Render frame using the thread-local renderer
                HRESULT hr = threadRenderer->Render(
                    GUID_NULL, width, height, stride,
                    static_cast<DWORD>(bitmapSize),
                    threadData->bitmapBuffer.data());

                if (FAILED(hr))
                {
                    Log("Render failed for 0x%llX: %s\n", mappingId, HrToString(hr));
                }
            }
        }

        // Maintain precise 30 fps timing with sleep_until
        std::this_thread::sleep_until(nextFrameTime);
        nextFrameTime += frameDuration;
    }

    // Uninitialize COM before thread exits
    if (comInitialized)
    {
        CoUninitialize();
        Log("Render thread exiting for ID 0x%llX (COM uninitialized)\n", mappingId);
    }
    else
    {
        Log("Render thread exiting for ID 0x%llX\n", mappingId);
    }
}

void BitmapRendererManager::GenerateRainbowFrame(std::vector<BYTE>& bitmap, int width, int height, int offset)
{
    const int stride = width * 4;

    // Generate vertical rainbow that scrolls downward
    for (int y = 0; y < height; ++y)
    {
        // Calculate hue based on y position with scroll offset
        int hueY = (y + offset) % height;
        float hue = (hueY * 360.0f) / height;

        // Convert HSV to RGB (S=1, V=1 for full saturation and brightness)
        float c = 1.0f;
        float chromaX = c * (1.0f - std::abs(std::fmod(hue / 60.0f, 2.0f) - 1.0f));
        float r1, g1, b1;

        if (hue < 60) {
            r1 = c; g1 = chromaX; b1 = 0;
        }
        else if (hue < 120) {
            r1 = chromaX; g1 = c; b1 = 0;
        }
        else if (hue < 180) {
            r1 = 0; g1 = c; b1 = chromaX;
        }
        else if (hue < 240) {
            r1 = 0; g1 = chromaX; b1 = c;
        }
        else if (hue < 300) {
            r1 = chromaX; g1 = 0; b1 = c;
        }
        else {
            r1 = c; g1 = 0; b1 = chromaX;
        }

        BYTE r = static_cast<BYTE>(r1 * 255);
        BYTE g = static_cast<BYTE>(g1 * 255);
        BYTE b = static_cast<BYTE>(b1 * 255);

        BYTE* row = bitmap.data() + (y * stride);
        for (int x = 0; x < width; ++x)
        {
            const int off = x * 4;
            row[off + 0] = b; // Blue
            row[off + 1] = g; // Green
            row[off + 2] = r; // Red
            row[off + 3] = 255; // Alpha
        }
    }
}
