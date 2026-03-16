// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using Rdp.Simple.Plugin.Protocol;

namespace Rdp.Simple.Plugin.Client
{
    /// <summary>
    /// RDP Dynamic Virtual Channel (DVC) plugin implementation for a COM LocalServer host.
    ///
    /// Big picture flow (RDP client side):
    ///  1) The RDP client activates your COM class (CLSID) in a LocalServer EXE.
    ///  2) It calls IWTSPlugin.Initialize(...) and passes IWTSVirtualChannelManager.
    ///  3) You call IWTSVirtualChannelManager.CreateListener(channelName, ...) to listen.
    ///  4) When the server side opens that DVC, the client calls OnNewChannelConnection(...)
    ///     and hands you an IWTSVirtualChannel you can Write() to.
    ///  5) Incoming bytes arrive via IWTSVirtualChannelCallback.OnDataReceived(...).
    ///  6) When the channel ends, OnClose() is called.
    ///
    /// Primary docs (DVC overview):
    /// - Remote Desktop Services virtual channel API (overview):
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/remote-desktop-services-virtual-channel-api
    /// - Dynamic virtual channels (IWTS* interfaces):
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    /// <remarks>
    /// Threading note:
    /// - DVC callbacks can arrive on COM threads and are not guaranteed to be the same thread
    ///   that created the object. For LocalServer patterns, you typically run a message loop.
    /// - If you do any COM initialization yourself (e.g., in the EXE entrypoint), the usual
    ///   choice for plugins is MTA (COINIT_MULTITHREADED).
    ///
    /// Related docs:
    /// - CoInitializeEx / COM apartments:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coinitializeex
    /// - About processes and threads in COM:
    ///   https://learn.microsoft.com/en-us/windows/win32/com/processes--threads--and-apartments
    /// - Out-of-proc COM servers (LocalServer EXE):
    ///   https://learn.microsoft.com/en-us/windows/win32/com/out-of-process-servers
    /// </remarks>
    [ComVisible(true)] // Exposes this managed class as a COM class (creates a CCW).
    // Docs: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.comvisibleattribute
    [Guid("D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3")] // CLSID of this COM class.
    // Docs: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.guidattribute
    [ComDefaultInterface(typeof(RdpPlugin))]
    // NOTE: For COM consumers, ComDefaultInterface typically points to an *interface* type.
    // Using typeof(RdpPlugin) (the class itself) is unusual. Consider defaulting to IWTSPlugin
    // or another public COM interface you want exposed by default.
    // Docs: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.comdefaultinterfaceattribute
    public sealed class RdpPlugin :
        IWTSPlugin,               // RDP calls Initialize/Connected/Disconnected/Terminated through this.
        IWTSListenerCallback,     // RDP calls OnNewChannelConnection when a DVC is opened.
        IWTSVirtualChannelCallback// RDP calls OnDataReceived/OnClose for channel I/O lifecycle.
    {
        #region Constants

        // The dynamic virtual channel name.
        //
        // This must match what the server-side component uses when opening the DVC.
        // Keep it short and stable.
        //
        // Docs:
        // - Dynamic virtual channels (channel naming and CreateListener usage):
        //   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        private const string DvcChannelName = "dvc::sample::simpleplugin";

        // Safety limit so a malicious/buggy peer can't force massive allocations/log spam.
        private const int MaxBufferSize = 4 * 1024 * 1024; // 4 MB

        private const string LogPrefix = "[RdpPlugin]";

        #endregion

        #region Fields

        // Interfaces provided by the RDP client host.
        private IWTSVirtualChannelManager _channelManager;

        // Optional service-provider pattern. This sample does not use it beyond declaration.
        //
        // Docs (general COM IServiceProvider pattern):
        // - IServiceProvider: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nn-unknwn-iserviceprovider
        // RDP-specific usage is host-dependent; see dynamic virtual channels overview:
        // - https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
#pragma warning disable 0414
        private IWTSPluginServiceProvider _serviceProvider;
#pragma warning restore 0414

        // Listener returned by CreateListener. Often not used further in simple samples.
        private IWTSListener _dvcListener;

        // Current active channel (this sample assumes single-channel-at-a-time).
        // For "real" samples you may want a session object per channel (or a list) so you
        // can handle multiple concurrent connections or reconnections cleanly.
        private IWTSVirtualChannel _channel;

        #endregion

        #region Static Properties

        /// <summary>
        /// COM CLSID for this plugin class, extracted from its GuidAttribute.
        /// Used when registering the COM class in HKCU/HKLM and when calling CoRegisterClassObject.
        ///
        /// Docs:
        /// - GuidAttribute: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.guidattribute
        /// - CoRegisterClassObject (LocalServer class object registration):
        ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
        /// </summary>
        public static Guid PluginClsid => GetClassGuid();

        #endregion

        #region Constructor

        /// <summary>
        /// Called by COM runtime during activation (when the RDP client creates your plugin object).
        /// Keep work here minimal. The actual RDP wiring begins at Initialize(...).
        ///
        /// Docs:
        /// - Out-of-proc servers and activation:
        ///   https://learn.microsoft.com/en-us/windows/win32/com/out-of-process-servers
        /// </summary>
        public RdpPlugin()
        {
            Console.WriteLine($"{LogPrefix} RdpPlugin instance created");
        }

        #endregion

        #region IWTSPlugin

        /// <summary>
        /// Called by the RDP client to initialize the plugin and provide the channel manager.
        /// This is where you create your DVC listener.
        ///
        /// Typical pattern:
        ///   channelManager.CreateListener(channelName, flags, listenerCallback, out listener);
        ///
        /// Docs:
        /// - IWTSPlugin / Initialize and related DVC interfaces:
        ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        /// - PreserveSig (raw HRESULT):
        ///   https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.preservesigattribute
        /// </summary>
        public int Initialize(IWTSVirtualChannelManager channelManager)
        {
            Console.WriteLine($"{LogPrefix} Initialize called");

            // The RDP client guarantees a valid channel manager. Treat null as programmer error.
            _channelManager = channelManager ?? throw new ArgumentNullException(nameof(channelManager));

            try
            {
                // Create a listener for our channel name.
                //
                // uFlags is typically 0 in samples; host-defined flags may exist but are uncommon.
                //
                // Docs:
                // - IWTSVirtualChannelManager.CreateListener:
                //   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
                int hr = _channelManager.CreateListener(
                    DvcChannelName,
                    0,
                    this,              // IWTSListenerCallback receives OnNewChannelConnection
                    out _dvcListener); // Returned listener object (may be null depending on host)

                if (hr != 0)
                {
                    Console.WriteLine($"{LogPrefix} CreateListener failed: 0x{hr:X8}");
                    return hr; // Return HRESULT to COM caller (RDP client).
                }

                Console.WriteLine($"{LogPrefix} DVC listener created: {DvcChannelName}");

                // IWTSListener.GetConfiguration exists but is often unused for 3P channels.
                // If your host provides a property bag, you could read configuration there.
                //
                // Docs:
                // - IWTSListener.GetConfiguration:
                //   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
                return 0;
            }
            catch (Exception ex)
            {
                LogException("Initialize failed", ex);
                return unchecked((int)0x80004005); // E_FAIL
                // Common HRESULTs reference:
                // https://learn.microsoft.com/en-us/windows/win32/seccrypto/common-hresult-values
            }
        }

        /// <summary>
        /// Called when the RDP session is connected.
        /// Many plugins do nothing here and only react to channel connections.
        ///
        /// Docs:
        /// - IWTSPlugin lifecycle:
        ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        /// </summary>
        public int Connected()
        {
            Console.WriteLine($"{LogPrefix} Connected called");
            return 0;
        }

        /// <summary>
        /// Called when the session disconnects.
        /// A disconnect does not always mean the process terminates; you may later see reconnection.
        ///
        /// Docs:
        /// - IWTSPlugin lifecycle:
        ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        /// </summary>
        public int Disconnected(uint disconnectCode)
        {
            Console.WriteLine($"{LogPrefix} Disconnected called with code: 0x{disconnectCode:X8}");

            // Sample behavior: just log. For robust samples you often:
            // - stop per-channel worker threads
            // - release channel references
            // - prepare to accept a new channel connection later
            return 0;
        }

        /// <summary>
        /// Called when the plugin is being terminated/unloaded for this session.
        /// Release references and stop any background work.
        ///
        /// Docs:
        /// - IWTSPlugin lifecycle:
        ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        /// </summary>
        public int Terminated()
        {
            Console.WriteLine($"{LogPrefix} Terminated called");

            // Sample: clear references.
            // Note: Setting COM references to null allows RCWs to be released by GC later.
            // If you need deterministic release, consider Marshal.ReleaseComObject (carefully).
            //
            // Docs:
            // - Marshal.ReleaseComObject (deterministic COM RCW release):
            //   https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.releasecomobject
            _serviceProvider = null;
            _channelManager = null;
            _dvcListener = null;
            _channel = null;
            return 0;
        }

        #endregion

        #region IWTSListenerCallback

        /// <summary>
        /// Called when the server side opens a dynamic virtual channel with our name.
        ///
        /// You must:
        /// - Decide whether to accept the channel (accept = true/false)
        /// - Provide a callback object (IWTSVirtualChannelCallback) that will receive:
        ///     OnDataReceived(...) and OnClose()
        ///
        /// This sample:
        /// - Accepts all connections
        /// - Uses the plugin object itself as the per-channel callback
        /// - Stores the IWTSVirtualChannel in a field for Write() calls
        ///
        /// Docs:
        /// - IWTSListenerCallback.OnNewChannelConnection:
        ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        /// </summary>
        public int OnNewChannelConnection(
            IWTSVirtualChannel channel,
            string data,
            out bool accept,
            out IWTSVirtualChannelCallback callback)
        {
            // In a more robust sample, create a dedicated "session" object here
            // that owns the channel + reader/writer threads and return that session
            // as the callback.
            _channel = channel;

            // "callback = this" means this RdpPlugin instance will receive OnDataReceived / OnClose.
            // Works for single-channel-at-a-time demos.
            callback = this;

            // Always accept.
            accept = true;

            // `data` is optional metadata supplied by the opener (host-dependent).
            // Many hosts pass null/empty.
            return 0;
        }

        #endregion

        #region IWTSVirtualChannelCallback

        /// <summary>
        /// Called when bytes arrive on the channel.
        ///
        /// Important:
        /// - DVC does not guarantee message boundaries. Treat pBuffer as "a chunk of bytes".
        /// - If your protocol needs framing, implement it at a higher layer (length prefix, etc.).
        ///
        /// Docs:
        /// - IWTSVirtualChannelCallback.OnDataReceived:
        ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        /// </summary>
        public int OnDataReceived(uint cbSize, byte[] pBuffer)
        {
            Console.WriteLine($"{LogPrefix} OnDataReceived: {cbSize} bytes");

            // Basic validation:
            // - ignore empty buffers
            // - protect against unexpectedly large payloads (sample-level safety)
            // - require an active channel reference
            if (cbSize == 0 ||
                pBuffer is null ||
                cbSize > MaxBufferSize ||
                _channel is null)
            {
                return 0;
            }

            try
            {
                // Sample protocol: parse a "ping message" from the received bytes.
                // Make sure PingMessageCodec is resilient to partial frames if you want
                // to handle arbitrary chunking correctly.
                //
                // (Protocol framing is not a DVC requirement; it's your app protocol design.)
                if (PingMessageCodec.TryParseFramed(pBuffer, out var message) && message != null)
                {
                    Console.WriteLine($"{LogPrefix} Received ping packet:");
                    Console.WriteLine($"{LogPrefix}   SequenceNumber: {message.SequenceNumber}");
                }

                // Echo back the received bytes.
                //
                // Write sends bytes to the remote side of the DVC.
                //
                // Docs:
                // - IWTSVirtualChannel.Write:
                //   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
                int hr = _channel.Write((uint)pBuffer.Length, pBuffer, null);

                if (hr == 0)
                {
                    Console.WriteLine($"{LogPrefix} Echoed {pBuffer.Length} bytes back");
                }

                return hr;
            }
            catch (Exception ex)
            {
                LogException("OnDataReceived failed", ex);
                return unchecked((int)0x80004005); // E_FAIL
            }
        }

        /// <summary>
        /// Called when the channel is closed.
        /// After OnClose, the IWTSVirtualChannel should be treated as dead.
        ///
        /// Docs:
        /// - IWTSVirtualChannelCallback.OnClose:
        ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
        /// </summary>
        public int OnClose()
        {
            Console.WriteLine($"{LogPrefix} OnClose called");

            // Clearing the field is enough for this sample.
            // In a robust sample, you'd also signal any background loops and dispose session state.
            _channel = null;
            return 0;
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Helper to log exceptions, including HRESULT for COMException.
        /// </summary>
        private static void LogException(string message, Exception ex)
        {
            Console.WriteLine(message + ": " + ex.Message);
            if (ex is COMException comEx)
                Console.WriteLine($"  HRESULT: 0x{comEx.HResult:X8}");
        }

        /// <summary>
        /// Reads the GuidAttribute from this class and converts it to a Guid.
        /// This is a convenient way to keep your CLSID in one place (the attribute).
        ///
        /// Docs:
        /// - GuidAttribute: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.guidattribute
        /// - Attribute.GetCustomAttribute: https://learn.microsoft.com/en-us/dotnet/api/system.attribute.getcustomattribute
        /// </summary>
        private static Guid GetClassGuid()
        {
            var guidAttribute = (GuidAttribute)Attribute.GetCustomAttribute(typeof(RdpPlugin), typeof(GuidAttribute));
            if (guidAttribute == null)
                throw new InvalidOperationException($"Type {typeof(RdpPlugin).Name} must have a Guid attribute");

            return new Guid(guidAttribute.Value);
        }

        #endregion
    }
}
