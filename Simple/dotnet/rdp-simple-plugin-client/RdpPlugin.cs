// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using System.Threading;
using Rdp.Simple.Plugin.Protocol;

namespace Rdp.Simple.Plugin.Client;

/// <summary>
/// RDP Dynamic Virtual Channel plugin implementation.
/// 
/// Implements IWTSPlugin and IWTSListenerCallback interfaces.
/// </summary>
[ComVisible(true)]
[Guid("D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3")]
internal sealed class RdpPlugin : IWTSPlugin, IWTSListenerCallback
{
    /// <summary>
    /// COM CLSID for the DVC plugin.
    /// </summary>
    public static readonly Guid PluginClsid = new("D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3");

    /// <summary>
    /// Channel name for DVC.
    /// </summary>
    private const string ChannelName = "dvc::sample::simpleplugin";

    private IWTSVirtualChannelManager? _channelManager;
    private int _channelCount = 0;

    public RdpPlugin()
    {
        Log("RdpPlugin created");
    }

    #region IWTSPlugin

    public int Initialize(IWTSVirtualChannelManager pChannelMgr)
    {
        Log($"Initialize: creating listener for '{ChannelName}'");
        _channelManager = pChannelMgr ?? throw new ArgumentNullException(nameof(pChannelMgr));

        try
        {
            int hr = pChannelMgr.CreateListener(ChannelName, 0, this, out _);
            if (hr != 0)
            {
                Log($"CreateListener failed: 0x{hr:X8}");
                return hr;
            }
            
            Log("Listener created successfully");
            return 0; // S_OK
        }
        catch (Exception ex)
        {
            Log($"CreateListener exception: {ex.Message}");
            return unchecked((int)0x80004005); // E_FAIL
        }
    }

    public int Connected()
    {
        Log("Connected");
        return 0; // S_OK
    }

    public int Disconnected(uint dwDisconnectCode)
    {
        Log($"Disconnected (code={dwDisconnectCode})");
        return 0; // S_OK
    }

    public int Terminated()
    {
        Log("Terminated");
        _channelManager = null;
        return 0; // S_OK
    }

    #endregion

    #region IWTSListenerCallback

    public int OnNewChannelConnection(
        IWTSVirtualChannel pChannel,
        string data,
        out bool pbAccept,
        out IWTSVirtualChannelCallback ppCallback)
    {
        int channelId = Interlocked.Increment(ref _channelCount);
        Log($"OnNewChannelConnection: channelId={channelId}, data='{data ?? "(null)"}'");

        try
        {
            // Accept the connection and create a callback handler
            pbAccept = true;
            ppCallback = new RdpChannelCallback(pChannel, channelId, Log);

            Log($"Channel {channelId} accepted");
            return 0; // S_OK
        }
        catch (Exception ex)
        {
            Log($"OnNewChannelConnection exception: {ex.Message}");
            pbAccept = false;
            ppCallback = null!;
            return unchecked((int)0x80004005); // E_FAIL
        }
    }

    #endregion

    private static void Log(string message)
    {
        Console.WriteLine($"[RdpPlugin] {message}");
    }
}

/// <summary>
/// Per-channel callback handler.
/// Simple echo behavior.
/// </summary>
[ComVisible(true)]
internal sealed class RdpChannelCallback : IWTSVirtualChannelCallback
{
    private readonly IWTSVirtualChannel _channel;
    private readonly int _channelId;
    private readonly Action<string> _log;

    public RdpChannelCallback(IWTSVirtualChannel channel, int channelId, Action<string> log)
    {
        _channel = channel;
        _channelId = channelId;
        _log = log;
        _log($"[Channel-{_channelId}] RdpChannelCallback created");
    }

    public int OnDataReceived(uint cbSize, IntPtr pBuffer)
    {
        _log($"[Channel-{_channelId}] OnDataReceived: {cbSize} bytes");

        if (cbSize == 0 || pBuffer == IntPtr.Zero)
            return 0; // S_OK

        try
        {
            // Copy data to managed array for parsing
            var data = new byte[cbSize];
            Marshal.Copy(pBuffer, data, 0, (int)cbSize);

            // Try to parse the message
            if (PingMessageCodec.TryParseFramed(data, out var message) && message != null)
            {
                _log($"[Channel-{_channelId}] Received: {message}");
            }
            else
            {
                _log($"[Channel-{_channelId}] Received raw data (not a valid PingMessage)");
            }

            // Echo data back (simple behavior)
            EchoData(data);
            return 0; // S_OK
        }
        catch (Exception ex)
        {
            _log($"[Channel-{_channelId}] OnDataReceived exception: {ex.Message}");
            return unchecked((int)0x80004005); // E_FAIL
        }
    }

    public int OnClose()
    {
        _log($"[Channel-{_channelId}] OnClose");
        return 0; // S_OK
    }

    private void EchoData(byte[] data)
    {
        try
        {
            // Allocate native memory for the data
            IntPtr buffer = Marshal.AllocHGlobal(data.Length);
            try
            {
                Marshal.Copy(data, 0, buffer, data.Length);
                int hr = _channel.Write((uint)data.Length, buffer, IntPtr.Zero);
                if (hr != 0)
                {
                    _log($"[Channel-{_channelId}] Write failed: 0x{hr:X8}");
                    return;
                }
                _log($"[Channel-{_channelId}] Echoed {data.Length} bytes");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex)
        {
            _log($"[Channel-{_channelId}] Echo failed: {ex.Message}");
        }
    }
}
