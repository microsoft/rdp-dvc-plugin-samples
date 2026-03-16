// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
//
// BitmapRendererManager.h
//
// Optional bitmap renderer management for RDP DVC plugins.
// Handles multiple renderers with dedicated rendering threads at 30fps.
//
// Docs:
// - IWTSBitmapRenderService: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderservice
// - IWTSBitmapRenderer: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderer
// - IWTSBitmapRendererCallback: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderercallback
//

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#ifndef NOMINMAX
#define NOMINMAX
#endif

#include <windows.h>
#include <tsvirtualchannels.h>
#include <winrt/base.h>

#include <functional>
#include <memory>
#include <mutex>
#include <thread>
#include <atomic>
#include <unordered_map>
#include <vector>

using winrt::com_ptr;

// Logging callback
using LogFunction = std::function<void(const char*)>;

/// <summary>
/// Manages bitmap renderers for RDP DVC plugins.
/// Each renderer runs in its own thread at 30fps with scrolling rainbow animation.
/// Renderers persist across disconnect/reconnect cycles.
/// </summary>
class BitmapRendererManager :
    public winrt::implements<
        BitmapRendererManager,
        IWTSBitmapRendererCallback>
{
public:
    /// <summary>
    /// Construct a bitmap renderer manager.
    /// </summary>
    /// <param name="bitmapRenderService">The bitmap render service from IWTSPluginServiceProvider</param>
    /// <param name="logFunc">Logging function</param>
    /// <param name="logPrefix">Prefix for log messages</param>
    BitmapRendererManager(
        winrt::com_ptr<IWTSBitmapRenderService> bitmapRenderService,
        LogFunction logFunc,
        const char* logPrefix);

    ~BitmapRendererManager() override;

    BitmapRendererManager(const BitmapRendererManager&) = delete;
    BitmapRendererManager& operator=(const BitmapRendererManager&) = delete;

    // IWTSBitmapRendererCallback --------------------------------------------

    /// <summary>
    /// Called when the target size for bitmap rendering changes.
    /// </summary>
    IFACEMETHODIMP OnTargetSizeChanged(RECT rcNewSize) override;

    // Public API ------------------------------------------------------------

    /// <summary>
    /// Handle a render hint ID from a ping message.
    /// Creates a new renderer if needed, or reuses existing one.
    /// </summary>
    /// <param name="renderHintId">The render hint ID (0 means clear)</param>
    void HandleRenderHint(ULONGLONG renderHintId);

    /// <summary>
    /// Pause all rendering (called on disconnect, keeps pool alive).
    /// </summary>
    void OnDisconnected();

    /// <summary>
    /// Resume all rendering (called on connect).
    /// </summary>
    void OnConnected();

    /// <summary>
    /// Remove a specific renderer from the pool.
    /// Stops the render thread and cleans up resources.
    /// </summary>
    void RemoveRenderer(ULONGLONG mappingId);

    /// <summary>
    /// Cleanup all renderers in the pool.
    /// Called when the plugin is terminating.
    /// </summary>
    void CleanupAllRenderers();

    /// <summary>
    /// Get the number of active renderers.
    /// </summary>
    size_t GetRendererCount() const;

private:
    // -----------------------------------------------------------------------
    // Per-renderer thread data
    // -----------------------------------------------------------------------
    struct RendererThreadData
    {
        winrt::com_ptr<IWTSBitmapRenderer> renderer;
        std::thread renderThread;
        std::atomic<bool> shouldExit{false};
        int rainbowOffset = 0; // Current scroll position
        winrt::com_ptr<IStream> marshaledRenderer; // Marshaled interface for thread transfer
        std::vector<BYTE> bitmapBuffer; // Reusable buffer (allocation-free rendering)
    };

    // -----------------------------------------------------------------------
    // Logging
    // -----------------------------------------------------------------------
    LogFunction m_log;
    std::string m_logPrefix;
    void Log(const char* format, ...);

    // -----------------------------------------------------------------------
    // Bitmap rendering state
    // -----------------------------------------------------------------------
    winrt::com_ptr<IWTSBitmapRenderService> m_bitmapRenderService;
    
    // Persistent renderer pool (survives disconnect/reconnect)
    std::unordered_map<ULONGLONG, std::shared_ptr<RendererThreadData>> m_rendererPool;
    mutable std::mutex m_rendererPoolMutex;

    // Pause flag: 1 = paused (disconnected), 0 = active (connected)
    std::atomic<int> m_paused{1}; // Start paused until first connect

    // Current target size for all renderers (lock-free read)
    std::atomic<int> m_targetWidth{800};
    std::atomic<int> m_targetHeight{600};

    // -----------------------------------------------------------------------
    // Internal helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Get or create renderer from persistent pool (starts render thread).
    /// </summary>
    std::shared_ptr<RendererThreadData> GetOrCreateRenderer(ULONGLONG mappingId);

    /// <summary>
    /// Render thread function (runs at 30fps with scrolling rainbow).
    /// </summary>
    void RenderThreadFunc(ULONGLONG mappingId);

    /// <summary>
    /// Generate rainbow pattern at given offset.
    /// </summary>
    void GenerateRainbowFrame(std::vector<BYTE>& bitmap, int width, int height, int offset);
};
