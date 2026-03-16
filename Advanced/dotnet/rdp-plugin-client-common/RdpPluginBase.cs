// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Rdp.Plugin.Protocol;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.RemoteDesktop;
using System.Runtime.Versioning;

namespace Rdp.Plugin.Client.Common
{
    /// <summary>
    /// Abstract base class for Remote Desktop Connection (RDC) client-side DVC plugins.
    /// This is the “glue layer” that:
    ///   - registers a DVC listener via IWTSVirtualChannelManager::CreateListener
    ///   - accepts incoming channel connections (IWTSListenerCallback)
    ///   - receives data and echoes it back (IWTSVirtualChannelCallback)
    ///   - optionally uses the bitmap mapping/render service (IWTSBitmapRenderService)
    ///
    /// Key docs:
    /// - IWTSPlugin::Initialize (entry point for plugin setup):
    ///   https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-initialize
    /// - IWTSVirtualChannelManager and CreateListener:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsvirtualchannelmanager
    ///   https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelmanager-createlistener
    /// - Listener lifecycle overview:
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/starting-a-dvc-listener
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/accepting-a-connection
    /// - Receive callback:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelcallback-ondatareceived
    /// - Service provider (QueryInterface on IWTSVirtualChannelManager):
    ///   https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtspluginserviceprovider
    /// </summary>
    [SupportedOSPlatform("windows10.0.18362")]
    public abstract class RdpPluginBase :
        IWTSPlugin,
        IWTSListenerCallback,
        IDisposable
     
    {
        #region Constants

        /// <summary>
        /// DVC endpoint name. The server side will open a DVC with this name, and the client-side
        /// plugin listens for it.
        ///
        /// Note: CreateListener expects a null-terminated string. We store a cached ASCII+NUL
        /// buffer to avoid allocating each Initialize() call.
        ///
        /// CreateListener docs: https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelmanager-createlistener
        /// </summary>
        protected const string DvcChannelName = "dvc::sample::advancedplugin";

        private static readonly byte[] ChannelNameAsciiZ =
            System.Text.Encoding.ASCII.GetBytes(DvcChannelName + "\0");

        /// <summary>
        /// Defensive cap. Docs note there is “no hard limit” and reconstruction is handled
        /// by the DVC framework, but samples often keep an upper bound to avoid accidental
        /// huge allocations if something goes off the rails. https://learn.microsoft.com/en-us/windows/win32/termserv/starting-a-dvc-listener

        /// </summary>
        protected const int MaxBufferSize = 16 * 1024 * 1024; // 16 MB

        #endregion

        #region Fields

        private readonly ILogger? _logger;
        private readonly Action<string>? _log;
        private int _nextChannelId;
        private int _disposed;

        // Core COM interfaces owned/held for the lifetime of a connection/session.
        protected IWTSVirtualChannelManager? _channelManager;
        protected IWTSPluginServiceProvider? _serviceProvider;

        // Listener (created once in Initialize).
        protected IWTSListener? _dvcListener;

        // Bitmap renderer manager (handles all bitmap rendering functionality).
        protected BitmapRendererManager? _bitmapRendererManager;

        #endregion

        #region Helper Methods

        /// <summary>
        /// Helper to read a string property from a property bag.
        /// Returns null if the property is not available.
        /// </summary>
        private static unsafe string? ReadPropertyBagString(IPropertyBag propertyBag, string propertyName)
        {
            try
            {
                object? variantValue = null;
                fixed (char* pPropName = propertyName)
                {
                    propertyBag.Read(new PCWSTR(pPropName), ref variantValue, null);
                }
                return variantValue?.ToString();
            }
            catch
            {
                return null;
            }
        }

        #endregion

        #region Nested Types

        /// <summary>
        /// Per-channel callback object that holds channel-specific state.
        /// Each channel connection gets its own instance, eliminating the need for
        /// global dictionaries and making threading simpler.
        /// </summary>
        private sealed class ChannelCallback : IWTSVirtualChannelCallback, IDisposable
        {
            // LoggerMessage delegates for zero-allocation hot-path logging
            private static readonly Action<ILogger, uint, Exception?> s_onDataReceived =
                LoggerMessage.Define<uint>(LogLevel.Debug, new EventId(1, nameof(OnDataReceived)),
                    "OnDataReceived: {Size} bytes");

            private static readonly Action<ILogger, int, Exception?> s_parsedMessage =
                LoggerMessage.Define<int>(LogLevel.Debug, new EventId(2, "ParsedMessage"),
                    "Parsed PingMessage (bytesConsumed={BytesConsumed})");

            private static readonly Action<ILogger, string, Exception?> s_renderHintId =
                LoggerMessage.Define<string>(LogLevel.Debug, new EventId(3, "RenderHintId"),
                    "  RenderHintId: {RenderHintIdHex}");

            private static readonly Action<ILogger, uint, Exception?> s_renderHintType =
                LoggerMessage.Define<uint>(LogLevel.Debug, new EventId(4, "RenderHintType"),
                    "  RenderHintType: {RenderHintType}");

            private static readonly Action<ILogger, int, int, Exception?> s_bytesNotConsumed =
                LoggerMessage.Define<int, int>(LogLevel.Warning, new EventId(5, "BytesNotConsumed"),
                    "WARNING: {TotalSize} bytes received but only {BytesConsumed} consumed by one frame");

            private static readonly Action<ILogger, string, int, Exception?> s_renderHintHandled =
                LoggerMessage.Define<string, int>(LogLevel.Debug, new EventId(6, "RenderHintHandled"),
                    "Render hint handled: {RenderHintIdHex} (pool size: {PoolSize})");

            private static readonly Action<ILogger, Exception?> s_renderHintIdZero =
                LoggerMessage.Define(LogLevel.Debug, new EventId(7, "RenderHintIdZero"),
                    "Render hint ID is 0 (renderers preserved in pool)");

            private static readonly Action<ILogger, uint, Exception?> s_echoed =
                LoggerMessage.Define<uint>(LogLevel.Debug, new EventId(8, "Echoed"),
                    "Echoed {Size} bytes back");

            private static readonly Action<ILogger, uint, int, Exception?> s_bufferSizeMismatch =
                LoggerMessage.Define<uint, int>(LogLevel.Warning, new EventId(9, "BufferSizeMismatch"),
                    "cbSize={Size} > pBuffer.Length={Length}");

            private readonly ILogger? _logger;
            private readonly Action<string>? _log;
            private readonly string _prefix;
            private readonly int _channelId;
            private readonly IWTSVirtualChannel _channel;
            private readonly BitmapRendererManager? _rendererManager;
            private IDisposable? _loggerScope;
            private int _disposed;

            public ChannelCallback(ILogger? logger, Action<string>? log, string prefix, int channelId, IWTSVirtualChannel channel, BitmapRendererManager? rendererManager)
            {
                _logger = logger;
                _log = log;
                _prefix = prefix;
                _channelId = channelId;
                _channel = channel;
                _rendererManager = rendererManager;
                
                // Create logging scope with prefix and channel ID (template-based, no Dictionary allocation)
                _loggerScope = _logger?.BeginScope("Prefix:{Prefix} ChannelId:{ChannelId}", prefix, channelId);
            }

            public void OnDataReceived(uint cbSize, byte[] pBuffer)
            {
                // Early exit if disposed (prevents race conditions)
                if (System.Threading.Volatile.Read(ref _disposed) != 0)
                    return;

                // Hot path: use LoggerMessage delegates for zero-allocation logging
                if (_logger != null)
                    s_onDataReceived(_logger, cbSize, null);
                else
                    _log?.Invoke($"{_prefix}[Ch{_channelId}] OnDataReceived: {cbSize} bytes");

                // Validate cbSize is within bounds
                if (cbSize == 0 || cbSize > (uint)MaxBufferSize)
                    return;

                // Guard against cbSize > pBuffer.Length (cheap sanity check)
                var len = (int)cbSize;
                if (len > pBuffer.Length)
                {
                    if (_logger != null)
                        s_bufferSizeMismatch(_logger, cbSize, pBuffer.Length, null);
                    else
                        _log?.Invoke($"{_prefix}[Ch{_channelId}] cbSize={cbSize} > pBuffer.Length={pBuffer.Length}");
                    return;
                }

                try
                {
                    // Use cbSize as authoritative; don't assume pBuffer.Length == cbSize.
                    // COM interop sometimes over-allocates, so we slice to the exact size.
                    var data = new ReadOnlySpan<byte>(pBuffer, 0, len);

                    // Delegate protocol logic to the handler (allocation-free span processing)
                    var result = PingProtocolHandler.ProcessMessage(data);

                    // Log parsed message details
                    if (result.Message != null)
                    {
                        if (_logger != null)
                        {
                            s_parsedMessage(_logger, result.BytesConsumed, null);
                            _logger.LogDebug("  SequenceNumber: {SequenceNumber}", result.Message.SequenceNumber);
                            s_renderHintId(_logger, $"0x{result.RenderHintId:X}", null);
                            s_renderHintType(_logger, result.RenderHintType, null);
                        }
                        else
                        {
                            _log?.Invoke($"{_prefix}[Ch{_channelId}] Parsed PingMessage (bytesConsumed={result.BytesConsumed})");
                            _log?.Invoke($"{_prefix}[Ch{_channelId}]   SequenceNumber: {result.Message.SequenceNumber}");
                            _log?.Invoke($"{_prefix}[Ch{_channelId}]   RenderHintId: 0x{result.RenderHintId:X}");
                            _log?.Invoke($"{_prefix}[Ch{_channelId}]   RenderHintType: {result.RenderHintType}");
                        }

                        if (result.BytesConsumed != len)
                        {
                            if (_logger != null)
                                s_bytesNotConsumed(_logger, len, result.BytesConsumed, null);
                            else
                                _log?.Invoke($"{_prefix}[Ch{_channelId}] WARNING: {len} bytes received but only {result.BytesConsumed} consumed by one frame");
                        }
                    }

                    // Handle render hints (if renderer manager is available)
                    if (result.RenderHintId != 0 && _rendererManager != null)
                    {
                        _rendererManager.HandleRenderHint(result.RenderHintId);
                        
                        // Cache GetRendererCount() to avoid repeated calls
                        var poolSize = _rendererManager.GetRendererCount();
                        if (_logger != null)
                            s_renderHintHandled(_logger, $"0x{result.RenderHintId:X}", poolSize, null);
                        else
                            _log?.Invoke($"{_prefix}[Ch{_channelId}] Render hint handled: 0x{result.RenderHintId:X} (pool size: {poolSize})");
                    }
                    else if (result.RenderHintId == 0 && result.Message != null)
                    {
                        if (_logger != null)
                            s_renderHintIdZero(_logger, null);
                        else
                            _log?.Invoke($"{_prefix}[Ch{_channelId}] Render hint ID is 0 (renderers preserved in pool)");
                    }

                    // Echo behavior (as directed by protocol handler)
                    if (result.ShouldEcho)
                    {
                        // Echo original buffer with cbSize (zero-allocation hot path).
                        // cbSize is authoritative, so Write uses exactly that many bytes.
                        _channel.Write(cbSize, pBuffer, null!);
                        if (_logger != null)
                            s_echoed(_logger, cbSize, null);
                        else
                            _log?.Invoke($"{_prefix}[Ch{_channelId}] Echoed {cbSize} bytes back");
                    }
                }
                catch (Exception ex)
                {
                    if (_logger != null)
                    {
                        _logger.LogError(ex, "OnDataReceived failed");
                        if (ex is COMException comEx)
                            _logger.LogError("  HRESULT: 0x{HResult:X8}", comEx.HResult);
                    }
                    else
                    {
                        _log?.Invoke($"{_prefix}[Ch{_channelId}] OnDataReceived failed: {ex.Message}");
                        if (ex is COMException comEx)
                            _log?.Invoke($"{_prefix}[Ch{_channelId}]   HRESULT: 0x{comEx.HResult:X8}");
                    }
                }
            }

            public void OnClose()
            {
                if (_logger != null)
                    _logger.LogInformation("Channel OnClose");
                else
                    _log?.Invoke($"{_prefix}[Ch{_channelId}] Channel OnClose");
                
                Dispose();
            }

            public void Dispose()
            {
                // Idempotent and thread-safe disposal
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                _loggerScope?.Dispose();
                _loggerScope = null;
            }
        }

        #endregion

        #region Abstract properties

        /// <summary>
        /// Log prefix for this plugin variant (e.g., "[DvcPlugin]" vs "[DvcPluginDll]").
        /// </summary>
        protected abstract string LogPrefix { get; }

        #endregion

        #region Ctor

        /// <summary>
        /// Create an RdpPluginBase instance with structured logging (ILogger) or simple callback logging.
        /// </summary>
        /// <param name="logger">Optional ILogger for structured logging. If null, log callback must be provided.</param>
        /// <param name="log">Optional simple logging callback. Used as fallback if logger is null.</param>
        protected RdpPluginBase(ILogger? logger = null, Action<string>? log = null)
        {
            if (logger == null && log == null)
                throw new ArgumentException("Either logger or log must be provided");

            _logger = logger;
            _log = log;
            Log($"{LogPrefix} Constructor called");
            _bitmapRendererManager = new BitmapRendererManager(logger, log, LogPrefix);
        }

        #endregion

       
        #region IWTSPlugin

        /// <summary>
        /// Called once per plugin instance by the RDC client.
        ///
        /// Typical responsibilities:
        /// - call IWTSVirtualChannelManager::CreateListener for one or more channel names
        /// - QueryInterface for IWTSPluginServiceProvider if you need client services
        ///
        /// Docs: https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtspluginserviceprovider
        /// </summary>
        /// 

        public virtual unsafe void Initialize(IWTSVirtualChannelManager channelManager)
        {
            Log($"{LogPrefix} Initialize called");
            ArgumentNullException.ThrowIfNull(channelManager);
            _channelManager = channelManager;

            try
            {
                // CreateListener registers our endpoint name (DVC channel name).
                // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsvirtualchannelmanager-createlistener
                Log($"{LogPrefix} Creating listener for channel: {DvcChannelName}");
                
                fixed (byte* pName = ChannelNameAsciiZ)
                {
                    _channelManager.CreateListener(
                        new PCSTR(pName),
                        0,       // uFlags reserved, must be 0
                        this,    // IWTSListenerCallback receiving OnNewChannelConnection
                        out _dvcListener);
                }

                Log($"{LogPrefix} CreateListener succeeded");

                // Listener configuration is exposed via IPropertyBag (optional).
                // Docs (IPropertyBag): https://learn.microsoft.com/windows/win32/api/ocidl/nn-ocidl-ipropertybag
                try
                {
                    IPropertyBag? propertyBag = null;
                    _dvcListener?.GetConfiguration(out propertyBag);
                    Log($"{LogPrefix} IWTSListener::GetConfiguration: {(propertyBag != null ? "OK" : "null")}");
                    
                    if (propertyBag != null)
                    {
                        var defaultConfig = ReadPropertyBagString(propertyBag, "DefaultConfig");
                        Log($"{LogPrefix} IPropertyBag::Read(DefaultConfig): {(defaultConfig != null ? "OK" : "not found")}");
                        if (defaultConfig != null)
                            Log($"{LogPrefix} DefaultConfig = '{defaultConfig}'");
                    }
                }
                catch (Exception ex)
                {
                    LogException("GetConfiguration", ex);
                }

                // Acquire IWTSPluginServiceProvider if supported.
                // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtspluginserviceprovider
                _serviceProvider = _channelManager as IWTSPluginServiceProvider;
                if (_serviceProvider is null)
                {
                    Log($"{LogPrefix} QI(IWTSPluginServiceProvider) failed");
                    return;
                }

                Log($"{LogPrefix} Service provider acquired");

                // Optional: bitmap render service (mapped rendering).
                // Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nn-tsvirtualchannels-iwtsbitmaprenderservice
                // Initialize bitmap renderer manager
                _bitmapRendererManager?.Initialize(_serviceProvider);

                // Log service instantiation summary (matching C++ pattern)
                Log($"{LogPrefix} Service instantiation summary: BitmapRendererManager={(_bitmapRendererManager?.IsInitialized == true ? "YES" : "NO")}");
            }
            catch (Exception ex)
            {
                LogException("Initialize failed", ex);
            }
        }

        /// <summary>
        /// Called after the client successfully connects.
        /// Docs: https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-connected
        /// </summary>
        public virtual void Connected()
        {
            Log($"{LogPrefix} Connected called");
            _bitmapRendererManager?.OnConnected();
        }

        public virtual void Disconnected(uint disconnectCode)
        {
            Log($"{LogPrefix} Disconnected called with code: 0x{disconnectCode:X8}");

            // Pause rendering but preserve pool for reconnect
            _bitmapRendererManager?.OnDisconnected();

            if (_bitmapRendererManager != null)
            {
                Log($"{LogPrefix} Paused rendering, preserving {_bitmapRendererManager.GetRendererCount()} renderers for reconnect");
            }
        }

        /// <summary>
        /// Final callback: after Terminated, no other calls are expected. Cleanup belongs here.
        /// Docs: https://learn.microsoft.com/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtsplugin-terminated
        /// </summary>
        public virtual void Terminated()
        {
            Log($"{LogPrefix} Terminated called");
            
            // Clean up renderer pool on termination (matching C++ pattern)
            // CleanupAllRenderers ensures no leaks and threads are joinable
            if (_bitmapRendererManager != null)
            {
                _bitmapRendererManager.CleanupAllRenderers();
                _bitmapRendererManager = null;
                Log($"{LogPrefix} Bitmap renderer manager destroyed");
            }

            _dvcListener = null;
            _serviceProvider = null;
            _channelManager = null;
        }

        /// <summary>
        /// Idempotent cleanup of resources.
        /// </summary>
        public void Dispose()
        {
            // Idempotent and thread-safe disposal
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            // Clean up bitmap renderers if present (matching C++ destructor pattern)
            if (_bitmapRendererManager != null)
            {
                _bitmapRendererManager.CleanupAllRenderers();
                _bitmapRendererManager = null;
                Log($"{LogPrefix} Bitmap renderer manager destroyed");
            }

            _dvcListener = null;
            _serviceProvider = null;
            _channelManager = null;
        }

        #endregion

        #region IWTSListenerCallback

        /// <summary>
        /// Called when the remote side opens a DVC connection to your listener endpoint.
        /// You decide whether to accept, and you provide an IWTSVirtualChannelCallback for the channel.
        ///
        /// Flow doc: https://learn.microsoft.com/en-us/windows/win32/api/tsvirtualchannels/nf-tsvirtualchannels-iwtslistenercallback-onnewchannelconnection
        /// </summary>
        public virtual unsafe void OnNewChannelConnection(
            IWTSVirtualChannel channel,
            [Optional] BSTR data,
            BOOL* accept,
            out IWTSVirtualChannelCallback callback)
        {
            Log($"{LogPrefix} OnNewChannelConnection called for {DvcChannelName}");

            unsafe
            {
                if (data.Value != null)
                {
                    var dataStr = Marshal.PtrToStringBSTR((IntPtr)data.Value);
                    Log($"{LogPrefix} data parameter: '{dataStr}'");
                }
            }

            // Create per-channel callback object with unique ID.
            // This eliminates the need for global dictionaries and makes each channel independent.
            var channelId = System.Threading.Interlocked.Increment(ref _nextChannelId);
            callback = new ChannelCallback(_logger, _log, LogPrefix, channelId, channel, _bitmapRendererManager);

            // Accept the channel.
            *accept = true;
            
            Log($"{LogPrefix} Accepted channel {channelId}; returning dedicated callback");
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Helper method to log using ILogger (with structured logging) or fallback to Action&lt;string&gt;.
        /// </summary>
        private static void LogHelper(ILogger? logger, Action<string>? log, LogLevel level, string message)
        {
            if (logger != null)
                logger.Log(level, message);
            else
                log?.Invoke(message);
        }

        /// <summary>
        /// Instance logging method that uses the configured logger or log callback.
        /// </summary>
        private void Log(string message) => LogHelper(_logger, _log, LogLevel.Information, message);

        /// <summary>
        /// Called when data arrives on the channel.
        ///
        /// Important note from docs: “There is no hard limit on the size of the data … All packet
        /// reconstruction is handled by the DVC framework.” 
        ///
        /// That means: if the remote side sends a single “big write”, you can receive it as one coherent
        /// callback payload (reassembly done for you). Your own framing (PingMessageHelper) is still useful
        /// if you later switch to a stream of multiple messages in a single channel.
        /// </summary>
        private void LogException(string message, Exception ex)
        {
            Log(message + ": " + ex.Message);
            if (ex is COMException comEx)
                Log($"  HRESULT: 0x{comEx.HResult:X8}");
        }

        #endregion
    }
}
