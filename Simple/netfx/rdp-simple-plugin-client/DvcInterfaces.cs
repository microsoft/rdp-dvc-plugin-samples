// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;

namespace Rdp.Simple.Plugin.Client
{
    // -------------------------------------------------------------------------
    // RDP Dynamic Virtual Channel (DVC) COM interfaces used by Remote Desktop clients.
    //
    // What these are:
    // - The RDP client (Windows Remote Desktop) loads your
    //   COM LocalServer/COM object and talks to it via these interfaces.
    // - Your plugin registers a "listener" for a named dynamic virtual channel.
    // - When the server side opens that channel, the client invokes OnNewChannelConnection,
    //   giving you an IWTSVirtualChannel you can Write() to and receiving data via OnDataReceived.
    //
    // Primary docs:
    // - Remote Desktop Services Virtual Channel APIs (overview):
    //   https://learn.microsoft.com/en-us/windows/win32/termserv/remote-desktop-services-virtual-channel-api
    //
    // - Dynamic Virtual Channel (DVC) interfaces (IWTS* family):
    //   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    //
    // Notes:
    // - These GUIDs match the RDP client COM contract for DVC plugins.
    // - [PreserveSig] keeps the raw HRESULT return value (int) instead of converting
    //   failures into exceptions. This is typical for COM interop code.
    //   Docs: https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.preservesigattribute
    //
    // - Threading: callbacks may arrive on COM apartment threads; your LocalServer
    //   should typically run a message loop (or otherwise ensure COM apartments are happy).
    // -------------------------------------------------------------------------

    /// <summary>
    /// Main plugin interface implemented by your DVC plugin object.
    ///
    /// Lifecycle (typical):
    /// 1) Initialize(...) called first: you receive IWTSVirtualChannelManager and call CreateListener().
    /// 2) Connected(): RDP session connected.
    /// 3) Disconnected(code): session disconnected (may reconnect later).
    /// 4) Terminated(): plugin being unloaded / session ending.
    ///
    /// Docs:
    /// - Dynamic Virtual Channels (IWTSPlugin etc.):
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    [ComImport]
    [Guid("A1230201-1439-4e62-a414-190d0ac3d40e")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSPlugin
    {
        /// <summary>
        /// Called by the RDP client to initialize the plugin and provide the channel manager.
        /// Your plugin typically calls IWTSVirtualChannelManager.CreateListener(...) here.
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int Initialize([In, MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannelManager pChannelMgr);

        /// <summary>
        /// Notifies the plugin that the client session is connected.
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int Connected();

        /// <summary>
        /// Notifies the plugin that the session was disconnected.
        /// dwDisconnectCode indicates why the disconnect happened.
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int Disconnected([In] uint dwDisconnectCode);

        /// <summary>
        /// Notifies the plugin it is being terminated/unloaded for this session.
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int Terminated();
    }

    /// <summary>
    /// Represents a registered listener for a DVC channel name.
    /// Usually you don't need this interface beyond creation; it's returned by CreateListener.
    ///
    /// Docs:
    /// - Dynamic Virtual Channels / IWTSListener:
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    [ComImport]
    [Guid("A1230206-9a39-4d58-8674-cdb4dff4e73b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSListener
    {
        /// <summary>
        /// Retrieves configuration for the listener (property bag).
        /// Many samples ignore this and treat it as optional plumbing.
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int GetConfiguration([Out, MarshalAs(UnmanagedType.Interface)] out object ppPropertyBag);
    }

    /// <summary>
    /// Callback invoked when the server side opens a new dynamic virtual channel connection.
    ///
    /// What happens:
    /// - The RDP client calls OnNewChannelConnection(...) and gives you:
    ///   - IWTSVirtualChannel (the channel object)
    ///   - optional "data" (string) provided by the opener
    /// - You decide whether to accept the channel (pbAccept).
    /// - You return an IWTSVirtualChannelCallback instance (ppCallback) that will receive:
    ///   - OnDataReceived(...)
    ///   - OnClose()
    ///
    /// Docs:
    /// - Dynamic Virtual Channels / IWTSListenerCallback:
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    [ComImport]
    [Guid("A1230203-d6a7-11d8-b9fd-000bdbd1f198")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSListenerCallback
    {
        /// <summary>
        /// Called by the client when a new channel connection is established.
        ///
        /// Parameters:
        /// - pChannel: the channel instance you can Write() to.
        /// - data: optional connection metadata (BSTR).
        /// - pbAccept: set true to accept, false to reject.
        /// - ppCallback: return your callback object to receive data/close notifications.
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int OnNewChannelConnection(
            [In, MarshalAs(UnmanagedType.Interface)] IWTSVirtualChannel pChannel,
            [In, MarshalAs(UnmanagedType.BStr)] string data,
            [Out, MarshalAs(UnmanagedType.Bool)] out bool pbAccept,
            [Out, MarshalAs(UnmanagedType.Interface)] out IWTSVirtualChannelCallback ppCallback);
    }

    /// <summary>
    /// Per-channel callback for receiving data and close notifications.
    ///
    /// Docs:
    /// - Dynamic Virtual Channels / IWTSVirtualChannelCallback:
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    [ComImport]
    [Guid("A1230204-d6a7-11d8-b9fd-000bdbd1f198")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannelCallback
    {
        /// <summary>
        /// Called when the remote side sends data on this channel.
        ///
        /// Notes:
        /// - cbSize indicates the number of bytes in pBuffer.
        /// - The RDP client provides the bytes; do not assume this is message-framed.
        ///   You often need to implement framing (length prefix, etc.) at a higher level.
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int OnDataReceived(
            [In] uint cbSize,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] byte[] pBuffer);

        /// <summary>
        /// Called when the channel is closing (disconnect, session end, etc.).
        /// After this, you should stop using the IWTSVirtualChannel.
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int OnClose();
    }

    /// <summary>
    /// Used during initialization to create a listener on a specific channel name.
    ///
    /// Common usage:
    /// - pChannelMgr.CreateListener("yourchannel", 0, yourListenerCallback, out listener)
    ///
    /// Docs:
    /// - Dynamic Virtual Channels / IWTSVirtualChannelManager:
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    [ComImport]
    [Guid("A1230205-d6a7-11d8-b9fd-000bdbd1f198")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannelManager
    {
        /// <summary>
        /// Creates a listener for a named dynamic virtual channel.
        ///
        /// Parameters:
        /// - pszChannelName: ANSI string channel name.
        ///   (Many DVC names are limited in length; keep them short and stable.)
        /// - uFlags: reserved/flags (often 0).
        /// - pListenerCallback: your callback for new channel connections.
        /// - ppListener: optional listener object.
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int CreateListener(
            [In, MarshalAs(UnmanagedType.LPStr)] string pszChannelName,
            [In] uint uFlags,
            [In, MarshalAs(UnmanagedType.Interface)] IWTSListenerCallback pListenerCallback,
            [Out, MarshalAs(UnmanagedType.Interface)] out IWTSListener ppListener);
    }

    /// <summary>
    /// Represents an established dynamic virtual channel connection that you can write to.
    /// Incoming data is delivered to IWTSVirtualChannelCallback.OnDataReceived.
    ///
    /// Docs:
    /// - Dynamic Virtual Channels / IWTSVirtualChannel:
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    [ComImport]
    [Guid("A1230207-d6a7-11d8-b9fd-000bdbd1f198")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSVirtualChannel
    {
        /// <summary>
        /// Sends bytes to the remote side over the channel.
        ///
        /// Parameters:
        /// - cbSize: number of bytes in pBuffer
        /// - pBuffer: payload bytes
        /// - pReserved: reserved (typically null)
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int Write(
            [In] uint cbSize,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] byte[] pBuffer,
            [In, MarshalAs(UnmanagedType.IUnknown)] object pReserved);

        /// <summary>
        /// Closes the channel from the client side.
        /// You typically also stop your read/write loops when you receive OnClose().
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int Close();
    }

    /// <summary>
    /// Optional service provider interface (a COM "service locator") sometimes available
    /// from the channel manager via QueryInterface for IWTSPluginServiceProvider.
    ///
    /// Why you might care:
    /// - Some RDP client hosts expose extra services (objects) via GetService(...)
    ///   that aren't part of the core IWTS* interfaces.
    ///
    /// Docs / related concept:
    /// - IServiceProvider (COM pattern): https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nn-unknwn-iserviceprovider
    /// - IWTSPluginServiceProvider is RDP-specific and may not exist in all hosts.
    /// - Dynamic Virtual Channels overview (mentions service provider usage patterns):
    ///   https://learn.microsoft.com/en-us/windows/win32/termserv/dynamic-virtual-channels
    /// </summary>
    [ComImport]
    [Guid("D3E07363-087C-476C-86A7-DBB15F46DDB4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IWTSPluginServiceProvider
    {
        /// <summary>
        /// Retrieves a service object by ServiceId (GUID).
        ///
        /// Parameters:
        /// - ServiceId: GUID identifying a service
        /// - ppunkObject: returned service object as IUnknown/COM interface
        ///
        /// Returns: HRESULT
        /// </summary>
        [PreserveSig]
        int GetService(
            [In, MarshalAs(UnmanagedType.LPStruct)] Guid ServiceId,
            [Out, MarshalAs(UnmanagedType.Interface)] out object ppunkObject);
    }
}
