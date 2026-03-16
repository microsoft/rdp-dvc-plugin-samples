// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Windows.Win32.Foundation;
using Windows.Win32.System.RemoteDesktop;
using System.Runtime.Versioning;

namespace Rdp.Plugin.Client.Common
{
    /// <summary>
    /// Manages bitmap rendering for RDP DVC plugins using the IWTSBitmapRenderService.
    /// Encapsulates all bitmap renderer state and lifecycle management.
    /// 
    /// This class mirrors the BitmapRendererManager.cpp implementation from the C++ sample,
    /// providing:
    /// - Persistent renderer pool with dedicated threads per renderer
    /// - 30fps rendering with scrolling rainbow animation
    /// - Render hint tracking and mapped renderer acquisition
    /// - Target size change handling
    /// - Cleanup and resource management
    /// 
    /// Key docs:
    /// - IWTSBitmapRenderService: https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderservice
    /// - IWTSBitmapRenderer: https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderer
    /// - IWTSBitmapRendererCallback: https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderercallback
    /// </summary>
    [SupportedOSPlatform("windows10.0.18362")]
    public class BitmapRendererManager : IWTSBitmapRendererCallback, IDisposable
    {
        #region Nested Types

        /// <summary>
        /// Per-renderer thread data.
        /// </summary>
        private class RendererThreadData
        {
            public IWTSBitmapRenderer? Renderer { get; set; }
            public Task? RenderTask { get; set; }
            public CancellationTokenSource? CancellationTokenSource { get; set; }
            public int RainbowOffset { get; set; }
            public byte[]? BitmapBuffer { get; set; }
        }

        #endregion

        #region Fields

        private readonly ILogger? _logger;
        private readonly Action<string>? _log;
        private readonly string _logPrefix;

        private IWTSBitmapRenderService? _bitmapRenderService;

        // Persistent renderer pool (survives disconnect/reconnect)
        private readonly Dictionary<ulong, RendererThreadData> _rendererPool = new();
        private readonly object _rendererPoolLock = new();
        private int _paused; // 0=rendering, 1=paused (disconnect)

        // Current target size for all renderers (lock-free)
        private int _targetWidth = 800;
        private int _targetHeight = 600;

        // Disposal tracking
        private int _disposed;

        // 30fps timing
        private const int TargetFps = 30;
        private static readonly TimeSpan FrameDuration = TimeSpan.FromMilliseconds(1000.0 / TargetFps);

        #endregion

        #region Properties

        /// <summary>
        /// Returns true if the bitmap render service was successfully acquired.
        /// </summary>
        public bool IsInitialized => _bitmapRenderService != null;

        #endregion

        #region Constructor

        public BitmapRendererManager(ILogger? logger, Action<string>? log, string logPrefix)
        {
            if (logger == null && log == null)
                throw new ArgumentException("Either logger or log must be provided");

            _logger = logger;
            _log = log;
            _logPrefix = logPrefix ?? throw new ArgumentNullException(nameof(logPrefix));
            Log($"{_logPrefix}[BitmapRenderer] Manager created");
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Initialize the bitmap render service from the plugin service provider.
        /// Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderservice
        /// </summary>
        public void Initialize(IWTSPluginServiceProvider? serviceProvider)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (serviceProvider is null)
            {
                Log($"{_logPrefix}[BitmapRenderer] No service provider available");
                return;
            }

            try
            {
                // Acquire the bitmap render service via GetService
                // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtspluginserviceprovider-getservice
                serviceProvider.GetService(Windows.Win32.PInvoke.RDCLIENT_BITMAP_RENDER_SERVICE, out object? service);
                Log($"{_logPrefix}[BitmapRenderer] GetService(RDCLIENT_BITMAP_RENDER_SERVICE): {(service != null ? "OK" : "null")}");

                if (service is IWTSBitmapRenderService brs)
                {
                    _bitmapRenderService = brs;
                    Log($"{_logPrefix}[BitmapRenderer] IWTSBitmapRenderService acquired");
                }
                else if (service != null)
                {
                    Log($"{_logPrefix}[BitmapRenderer] QI(IWTSBitmapRenderService) failed: unexpected type");
                }
            }
            catch (Exception ex)
            {
                LogException("Initialize failed", ex);
            }
        }

        /// <summary>
        /// Handle a render hint change from the server.
        /// Creates a new renderer if needed, or reuses existing one from pool.
        /// </summary>
        public void HandleRenderHint(ulong renderHintId)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (renderHintId != 0)
            {
                // Get or create renderer from persistent pool
                var renderer = GetOrCreateRenderer(renderHintId);
                if (renderer != null)
                {
                    Log($"{_logPrefix}[BitmapRenderer] Renderer ready for RenderHintId: 0x{renderHintId:X} (pool size: {GetRendererCount()})");
                }
            }
            else
            {
                // render_hint_id == 0 means clear hints (we preserve by default)
                Log($"{_logPrefix}[BitmapRenderer] Render hint ID is 0 (renderers preserved in pool)");
            }
        }

        /// <summary>
        /// Remove a specific renderer from the pool.
        /// Stops the render thread and cleans up resources.
        /// </summary>
        public void RemoveRenderer(ulong mappingId)
        {
            RendererThreadData? threadData;

            lock (_rendererPoolLock)
            {
                if (!_rendererPool.TryGetValue(mappingId, out threadData))
                    return;
            }

            // Cancel and wait - loop will handle RemoveMapping and COM release
            threadData.CancellationTokenSource?.Cancel();
            
            try
            {
                threadData.RenderTask?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException ae) when (AllCanceled(ae))
            {
                // Expected during shutdown
            }
            catch (Exception ex)
            {
                LogException($"Error waiting for render loop 0x{mappingId:X} to stop", ex);
            }

            threadData.CancellationTokenSource?.Dispose();

            Log($"{_logPrefix}[BitmapRenderer] Renderer removed from pool (pool size: {GetRendererCount()})");
        }

        /// <summary>
        /// Cleanup all renderers in the pool.
        /// Called when the plugin is terminating.
        /// </summary>
        public void CleanupAllRenderers()
        {
            List<RendererThreadData> threadsToStop;
            int poolCount;

            lock (_rendererPoolLock)
            {
                if (_rendererPool.Count == 0)
                    return;

                poolCount = _rendererPool.Count;
                Log($"{_logPrefix}[BitmapRenderer] Cleaning up all renderers in pool (count: {poolCount})");

                threadsToStop = new List<RendererThreadData>(_rendererPool.Values);
                _rendererPool.Clear();
            }

            // Stop all render threads
            foreach (var threadData in threadsToStop)
            {
                threadData.CancellationTokenSource?.Cancel();
            }

            // Wait for all async loops to complete - they will handle RemoveMapping and COM release
            foreach (var threadData in threadsToStop)
            {
                try
                {
                    threadData.RenderTask?.Wait(TimeSpan.FromSeconds(2));
                    Log($"{_logPrefix}[BitmapRenderer] Render loop stopped");
                }
                catch (AggregateException ae) when (AllCanceled(ae))
                {
                    // Expected during shutdown
                }
                catch (Exception ex)
                {
                    LogException("Error waiting for render loop to stop", ex);
                }

                threadData.CancellationTokenSource?.Dispose();
            }

            Log($"{_logPrefix}[BitmapRenderer] All renderers cleaned up from pool");
        }

        /// <summary>
        /// Get the number of active renderers in the pool.
        /// </summary>
        public int GetRendererCount()
        {
            lock (_rendererPoolLock)
            {
                return _rendererPool.Count;
            }
        }

        /// <summary>
        /// Called when the RDP connection is established.
        /// Resumes rendering if paused.
        /// </summary>
        public void OnConnected()
        {
            if (Interlocked.Exchange(ref _paused, 0) != 0)
            {
                Log($"{_logPrefix}[BitmapRenderer] Rendering resumed on connect (pool size: {GetRendererCount()})");
            }
        }

        /// <summary>
        /// Called when the RDP connection is disconnected.
        /// Pauses rendering but preserves renderer pool for reconnect.
        /// </summary>
        public void OnDisconnected()
        {
            if (Interlocked.Exchange(ref _paused, 1) == 0)
            {
                Log($"{_logPrefix}[BitmapRenderer] Rendering paused on disconnect (pool size: {GetRendererCount()})");
            }
        }

        /// <summary>
        /// Dispose pattern implementation.
        /// Called when plugin is terminated - cleans up all resources.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            CleanupAllRenderers();
            ReleaseComObject(ref _bitmapRenderService);
            Log($"{_logPrefix}[BitmapRenderer] Manager disposed");
            GC.SuppressFinalize(this);
        }

        #endregion

        #region IWTSBitmapRendererCallback

        /// <summary>
        /// Notification from the mapped renderer when target size changes.
        /// </summary>
        public void OnTargetSizeChanged(RECT rcNewSize)
        {
            int width = rcNewSize.right - rcNewSize.left;
            int height = rcNewSize.bottom - rcNewSize.top;

            Volatile.Write(ref _targetWidth, width);
            Volatile.Write(ref _targetHeight, height);

            Log($"{_logPrefix}[BitmapRenderer] OnTargetSizeChanged: {width}x{height}");
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// Get or create renderer from persistent pool (starts render thread at 30fps).
        /// Uses double-check pattern to avoid holding lock during COM call.
        /// </summary>
        private RendererThreadData? GetOrCreateRenderer(ulong mappingId)
        {
            if (_bitmapRenderService == null)
                return null;

            // First check: see if already exists (fast path)
            lock (_rendererPoolLock)
            {
                if (_rendererPool.TryGetValue(mappingId, out var existingData))
                {
                    Log($"{_logPrefix}[BitmapRenderer] Reusing renderer from pool for ID 0x{mappingId:X}");
                    return existingData;
                }
            }

            // Create renderer outside lock (COM call can be slow/re-entrant)
            Log($"{_logPrefix}[BitmapRenderer] Creating new renderer for mappingId=0x{mappingId:X}");
            IWTSBitmapRenderer? renderer = null;

            try
            {
                _bitmapRenderService.GetMappedRenderer(mappingId, this, out var rendererObj);
                renderer = rendererObj as IWTSBitmapRenderer;

                if (renderer == null)
                {
                    Log($"{_logPrefix}[BitmapRenderer] GetMappedRenderer returned null/unexpected type");
                    return null;
                }
            }
            catch (Exception ex)
            {
                LogException("GetMappedRenderer failed", ex);
                return null;
            }

            // Second check: insert into pool (handle race)
            lock (_rendererPoolLock)
            {
                // Race: another thread might have created it
                if (_rendererPool.TryGetValue(mappingId, out var existingData))
                {
                    ReleaseComObject(ref renderer);
                    Log($"{_logPrefix}[BitmapRenderer] Race detected, using existing renderer for ID 0x{mappingId:X}");
                    return existingData;
                }

                var threadData = new RendererThreadData
                {
                    Renderer = renderer,
                    RainbowOffset = 0,
                    CancellationTokenSource = new CancellationTokenSource()
                };

                // Start async rendering loop at 30fps with LongRunning (perpetual loop, not threadpool work)
                threadData.RenderTask = Task.Factory.StartNew(
                    () => RenderLoopAsync(mappingId, threadData),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default).Unwrap();

                _rendererPool[mappingId] = threadData;
                Log($"{_logPrefix}[BitmapRenderer] Renderer created with async loop at 30fps (pool size: {_rendererPool.Count})");
                return threadData;
            }
        }

        /// <summary>
        /// Async render loop (runs at 30fps with scrolling rainbow).
        /// Uses pooled buffers and lock-free state reads for performance.
        /// </summary>
        private async Task RenderLoopAsync(ulong mappingId, RendererThreadData threadData)
        {
            Log($"{_logPrefix}[BitmapRenderer] Render loop started for ID 0x{mappingId:X}");

            var token = threadData.CancellationTokenSource!.Token;

            try
            {
                while (!token.IsCancellationRequested)
                {
                    var started = Stopwatch.GetTimestamp();

                    // Check if paused (lock-free read)
                    if (Volatile.Read(ref _paused) == 0)
                    {
                        // Get current target size (lock-free reads)
                        int width = Volatile.Read(ref _targetWidth);
                        int height = Volatile.Read(ref _targetHeight);

                        if (width > 0 && height > 0 && threadData.Renderer != null)
                        {
                            try
                            {
                                // Guard against overflow for huge resolutions
                                if (width > 16384 || height > 16384)
                                {
                                    Log($"{_logPrefix}[BitmapRenderer] Skipping frame: resolution too large ({width}x{height})");
                                    continue;
                                }

                                int stride = checked(width * 4); // BGRA32
                                int bitmapSize = checked(stride * height);

                                // Ensure buffer is sized (pooled allocation)
                                EnsureBuffer(threadData, bitmapSize);

                                // Generate scrolling rainbow pattern
                                GenerateRainbowFrame(threadData.BitmapBuffer!, width, height, threadData.RainbowOffset);
                                threadData.RainbowOffset = (threadData.RainbowOffset + 1) % height;

                                // Render frame
                                threadData.Renderer.Render(Guid.Empty, (uint)width, (uint)height, stride, (uint)bitmapSize, threadData.BitmapBuffer!);
                            }
                            catch (COMException comEx)
                            {
                                // COM error indicates renderer is in bad state - stop and dispose
                                LogException($"Render failed for 0x{mappingId:X}", comEx);
                                Log($"{_logPrefix}[BitmapRenderer] Stopping renderer 0x{mappingId:X} due to COM error");
                                break;
                            }
                            catch (Exception ex)
                            {
                                // Non-COM error - log but continue (might be transient)
                                LogException($"Render failed for 0x{mappingId:X}", ex);
                            }
                        }
                    }

                    // Maintain 30 fps timing with Stopwatch
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    var delay = FrameDuration - elapsed;

                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
            catch (Exception ex)
            {
                LogException($"Render loop error for 0x{mappingId:X}", ex);
            }

            Log($"{_logPrefix}[BitmapRenderer] Render loop exiting for ID 0x{mappingId:X}");

            // Cleanup: dispose renderer and remove from pool
            // All COM operations happen on this thread to avoid apartment issues
            IWTSBitmapRenderer? rendererToRelease = null;

            lock (_rendererPoolLock)
            {
                if (_rendererPool.TryGetValue(mappingId, out var data))
                {
                    rendererToRelease = data.Renderer;
                    data.Renderer = null;
                    _rendererPool.Remove(mappingId);
                    Log($"{_logPrefix}[BitmapRenderer] Removed renderer 0x{mappingId:X} from pool");
                }
            }

            // Call RemoveMapping and release COM object outside lock on this thread
            if (rendererToRelease != null)
            {
                try
                {
                    rendererToRelease.RemoveMapping();
                    Log($"{_logPrefix}[BitmapRenderer] RemoveMapping succeeded for 0x{mappingId:X}");
                }
                catch (Exception ex)
                {
                    LogException($"RemoveMapping failed for 0x{mappingId:X}", ex);
                }

                ReleaseComObject(ref rendererToRelease);
            }
        }

        /// <summary>
        /// Ensure bitmap buffer is sized for needed bytes (pooled per-renderer allocation).
        /// </summary>
        private static void EnsureBuffer(RendererThreadData threadData, int needed)
        {
            if (threadData.BitmapBuffer == null || threadData.BitmapBuffer.Length < needed)
            {
                threadData.BitmapBuffer = new byte[needed];
            }
        }

        /// <summary>
        /// Generate rainbow pattern at given offset (scrolling vertical rainbow).
        /// Uses HSV to RGB conversion matching C++ implementation.
        /// </summary>
        private void GenerateRainbowFrame(byte[] bitmap, int width, int height, int offset)
        {
            int stride = width * 4;

            // Generate vertical rainbow that scrolls downward
            for (int y = 0; y < height; y++)
            {
                // Calculate hue based on y position with scroll offset
                int hueY = (y + offset) % height;
                float hue = (hueY * 360.0f) / height;

                // Convert HSV to RGB (S=1, V=1 for full saturation and brightness)
                float c = 1.0f;
                float chromaX = c * (1.0f - Math.Abs((hue / 60.0f) % 2.0f - 1.0f));
                float r1, g1, b1;

                if (hue < 60)
                {
                    r1 = c; g1 = chromaX; b1 = 0;
                }
                else if (hue < 120)
                {
                    r1 = chromaX; g1 = c; b1 = 0;
                }
                else if (hue < 180)
                {
                    r1 = 0; g1 = c; b1 = chromaX;
                }
                else if (hue < 240)
                {
                    r1 = 0; g1 = chromaX; b1 = c;
                }
                else if (hue < 300)
                {
                    r1 = chromaX; g1 = 0; b1 = c;
                }
                else
                {
                    r1 = c; g1 = 0; b1 = chromaX;
                }

                byte r = (byte)(r1 * 255);
                byte g = (byte)(g1 * 255);
                byte b = (byte)(b1 * 255);

                int row = y * stride;
                for (int x = 0; x < width; x++)
                {
                    int offset2 = row + x * 4;
                    bitmap[offset2 + 0] = b;   // Blue
                    bitmap[offset2 + 1] = g;   // Green
                    bitmap[offset2 + 2] = r;   // Red
                    bitmap[offset2 + 3] = 255; // Alpha
                }
            }
        }

        private void Log(string message)
        {
            if (_logger != null)
                _logger.LogInformation(message);
            else
                _log?.Invoke(message);
        }

        private void LogException(string message, Exception ex)
        {
            Log($"{_logPrefix}[BitmapRenderer] {message}: {ex.Message}");
            if (ex is COMException comEx)
                Log($"{_logPrefix}[BitmapRenderer]   HRESULT: 0x{comEx.HResult:X8}");
        }

        private static void ReleaseComObject<T>(ref T? comObj) where T : class
        {
            if (comObj is null)
                return;

            try
            {
                if (Marshal.IsComObject(comObj))
                    Marshal.ReleaseComObject(comObj);
            }
            catch
            {
                // Best effort cleanup
            }
            finally
            {
                comObj = null;
            }
        }

        /// <summary>
        /// Check if all inner exceptions are cancellation exceptions (no LINQ, no allocations).
        /// </summary>
        private static bool AllCanceled(AggregateException ae)
        {
            foreach (var e in ae.InnerExceptions)
            {
                if (e is not TaskCanceledException && e is not OperationCanceledException)
                    return false;
            }
            return true;
        }

        #endregion
    }
}
