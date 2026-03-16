// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Rdp.Simple.Plugin.Protocol;

namespace Rdp.Simple.Plugin.Server;

/// <summary>
/// Simple DVC server that runs inside an RDP session.
/// 
/// Features:
/// - WTS API mode (default): Uses WTSVirtualChannelRead/Write
/// - File handle mode (/filehandle): Uses ReadFile/WriteFile with OVERLAPPED I/O
/// - Ping/echo loop with RTT measurement
/// </summary>
internal class SimpleServer
{
    private const string CHANNEL_NAME = "dvc::sample::simpleplugin";
    private const int PING_INTERVAL_MS = 1000;
    private const int WTS_READ_TIMEOUT_MS = 10000;

    private readonly bool _useFileHandle;
    private IntPtr _channel = IntPtr.Zero;
    private IntPtr _fileHandle = IntPtr.Zero;

    // Events for overlapped I/O
    private IntPtr _readEvent = IntPtr.Zero;
    private IntPtr _writeEvent = IntPtr.Zero;

    // Sequence number
    private uint _sequence = 1;

    // Reassembler
    private readonly DvcReassembler _reassembler = new();

    // Stop flag
    private volatile bool _stop = false;

    // Write queue for file handle mode
    private readonly Queue<byte[]> _writeQueue = new();
    private readonly object _writeQueueLock = new();
    private readonly AutoResetEvent _writeQueueEvent = new(false);
    private const int MAX_WRITE_QUEUE_SIZE = 100;

    // Threads for file handle mode
    private Thread? _readThread;
    private Thread? _writeThread;

    public SimpleServer(bool useFileHandle)
    {
        _useFileHandle = useFileHandle;
    }

    /// <summary>
    /// Main entry point. Returns exit code.
    /// </summary>
    public int Run()
    {
        Log($"Starting SimpleServer (PID={Environment.ProcessId})");
        Log($"Mode: {(_useFileHandle ? "File Handle" : "WTS API")}");

        // Install Ctrl+C handler
        Console.CancelKeyPress += (s, e) =>
        {
            Log("Ctrl+C received, exiting...");
            e.Cancel = true;
            _stop = true;
            _writeQueueEvent.Set();
        };

        // Open channel
        if (!OpenChannel())
        {
            Log("Failed to open channel");
            return 1;
        }

        try
        {
            if (_useFileHandle)
            {
                RunFileHandleMode();
            }
            else
            {
                RunWtsApiMode();
            }
        }
        finally
        {
            CloseChannel();
        }

        Log("SimpleServer exiting");
        return 0;
    }

    private bool OpenChannel()
    {
        Log($"Opening channel '{CHANNEL_NAME}'...");

        _channel = NativeMethods.WTSVirtualChannelOpenEx(
            NativeMethods.WTS_CURRENT_SESSION,
            CHANNEL_NAME,
            NativeMethods.WTS_CHANNEL_OPTION_DYNAMIC);

        if (_channel == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            Log($"WTSVirtualChannelOpenEx failed: {error}");
            return false;
        }

        Log("Channel opened successfully");

        if (_useFileHandle)
        {
            // Query file handle for overlapped I/O
            if (!NativeMethods.WTSVirtualChannelQuery(
                _channel,
                NativeMethods.WTS_VIRTUAL_CLASS.WTSVirtualFileHandle,
                out IntPtr buffer,
                out uint bytesReturned))
            {
                int error = Marshal.GetLastWin32Error();
                Log($"WTSVirtualChannelQuery failed: {error}");
                return false;
            }

            try
            {
                if (bytesReturned != (uint)IntPtr.Size)
                {
                    Log($"Unexpected query result size: {bytesReturned}");
                    return false;
                }

                _fileHandle = Marshal.ReadIntPtr(buffer);
                Log($"File handle acquired: 0x{_fileHandle:X}");
            }
            finally
            {
                NativeMethods.WTSFreeMemory(buffer);
            }

            // Create events for overlapped I/O
            _readEvent = NativeMethods.CreateEvent(IntPtr.Zero, true, false, null);
            _writeEvent = NativeMethods.CreateEvent(IntPtr.Zero, true, false, null);

            if (_readEvent == IntPtr.Zero || _writeEvent == IntPtr.Zero)
            {
                Log($"CreateEvent failed: {Marshal.GetLastWin32Error()}");
                return false;
            }
        }

        return true;
    }

    private void CloseChannel()
    {
        if (_readEvent != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_readEvent);
            _readEvent = IntPtr.Zero;
        }

        if (_writeEvent != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_writeEvent);
            _writeEvent = IntPtr.Zero;
        }

        if (_channel != IntPtr.Zero)
        {
            NativeMethods.WTSVirtualChannelClose(_channel);
            _channel = IntPtr.Zero;
            _fileHandle = IntPtr.Zero;
            Log("Channel closed");
        }
    }

    #region WTS API Mode

    private void RunWtsApiMode()
    {
        Log("Entering WTS API mode (Ctrl+C to exit)...");

        while (!_stop)
        {
            if (_channel == IntPtr.Zero)
            {
                Log("Channel closed, exiting");
                break;
            }

            // Send ping
            uint seq = _sequence++;
            byte[] framed = BuildPingFrame(seq);
            if (framed.Length == 0)
            {
                Log("Failed to build ping frame");
                break;
            }

            if (!NativeMethods.WTSVirtualChannelWrite(_channel, framed, (uint)framed.Length, out uint written))
            {
                int error = Marshal.GetLastWin32Error();
                Log($"WTSVirtualChannelWrite failed: {error}");
                break;
            }

            Log($"Sent ping seq={seq}, size={framed.Length}");

            // Read response
            _reassembler.Reset();
            if (!ReadAndHandleResponse_WtsApi())
            {
                break;
            }

            Thread.Sleep(PING_INTERVAL_MS);
        }
    }

    private bool ReadAndHandleResponse_WtsApi()
    {
        byte[] buf = new byte[4096];
        uint cb = 0;

        while (true)
        {
            if (!NativeMethods.WTSVirtualChannelRead(_channel, WTS_READ_TIMEOUT_MS, buf, (uint)buf.Length, ref cb))
            {
                int error = Marshal.GetLastWin32Error();
                Log($"WTSVirtualChannelRead failed: {error}");
                return false;
            }

            if (cb == 0)
            {
                Log("Channel closed (read 0)");
                return false;
            }

            // WTS API provides CHANNEL_PDU_HEADER (8 bytes) + payload
            if (cb < 8)
            {
                Log($"Read too few bytes: {cb}");
                continue;
            }

            uint len = BitConverter.ToUInt32(buf, 0);
            uint flags = BitConverter.ToUInt32(buf, 4);

            byte[] payload = new byte[cb - 8];
            Array.Copy(buf, 8, payload, 0, (int)(cb - 8));

            if (_reassembler.Push(payload, flags, out byte[] full))
            {
                HandleReceivedPayload(full);
                return true;
            }
        }
    }

    #endregion

    #region File Handle Mode

    private void RunFileHandleMode()
    {
        Log("Entering file handle mode (Ctrl+C to exit)...");

        // Start read/write threads
        _readThread = new Thread(FileHandleReadLoop) { IsBackground = true };
        _writeThread = new Thread(FileHandleWriteLoop) { IsBackground = true };
        _readThread.Start();
        _writeThread.Start();

        // Main thread: send pings
        while (!_stop)
        {
            if (_fileHandle == IntPtr.Zero)
                break;

            uint seq = _sequence++;
            byte[] framed = BuildPingFrame(seq);
            if (framed.Length > 0)
            {
                EnqueueWrite(framed);
                Log($"Queued ping seq={seq}");
            }

            Thread.Sleep(PING_INTERVAL_MS);
        }

        // Signal stop and wait for threads
        _stop = true;
        _writeQueueEvent.Set();

        if (_fileHandle != IntPtr.Zero)
        {
            NativeMethods.CancelIoEx(_fileHandle, IntPtr.Zero);
        }

        _readThread?.Join(1000);
        _writeThread?.Join(1000);

        Log("File handle threads stopped");
    }

    private void FileHandleReadLoop()
    {
        Log("Read loop started");

        byte[] buf = new byte[4096];
        var ov = new NativeMethods.OVERLAPPED { hEvent = _readEvent };

        while (!_stop)
        {
            if (_fileHandle == IntPtr.Zero)
                break;

            NativeMethods.ResetEvent(_readEvent);

            bool ok = NativeMethods.ReadFile(_fileHandle, buf, (uint)buf.Length, out uint cb, ref ov);
            if (!ok)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == NativeMethods.ERROR_IO_PENDING)
                {
                    // Wait for completion
                    uint waitResult = NativeMethods.WaitForSingleObject(_readEvent, NativeMethods.INFINITE);
                    if (waitResult != NativeMethods.WAIT_OBJECT_0 || _stop)
                        break;

                    if (!NativeMethods.GetOverlappedResult(_fileHandle, ref ov, out cb, false))
                    {
                        error = Marshal.GetLastWin32Error();
                        if (NativeMethods.IsChannelClosedError(error))
                        {
                            Log("ReadFile: channel closed");
                        }
                        else
                        {
                            Log($"GetOverlappedResult(read) failed: {error}");
                        }
                        break;
                    }
                }
                else
                {
                    if (NativeMethods.IsChannelClosedError(error))
                    {
                        Log("ReadFile: channel closed");
                    }
                    else
                    {
                        Log($"ReadFile failed: {error}");
                    }
                    break;
                }
            }

            if (cb == 0)
            {
                Log("Channel closed (read 0)");
                break;
            }

            // Process received data
            byte[]? full = _reassembler.PushRead(buf, (int)cb);
            if (full != null && full.Length > 0)
            {
                HandleReceivedPayload(full);
            }
        }

        Log("Read loop exited");
    }

    private void FileHandleWriteLoop()
    {
        Log("Write loop started");

        var ov = new NativeMethods.OVERLAPPED { hEvent = _writeEvent };

        while (!_stop)
        {
            // Wait for data to write
            _writeQueueEvent.WaitOne();

            if (_stop)
                break;

            byte[]? data;
            lock (_writeQueueLock)
            {
                if (_writeQueue.Count == 0)
                    continue;
                data = _writeQueue.Dequeue();
            }

            if (data == null || _fileHandle == IntPtr.Zero)
                continue;

            NativeMethods.ResetEvent(_writeEvent);

            bool ok = NativeMethods.WriteFile(_fileHandle, data, (uint)data.Length, out uint written, ref ov);
            if (!ok)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == NativeMethods.ERROR_IO_PENDING)
                {
                    // Wait for completion
                    uint waitResult = NativeMethods.WaitForSingleObject(_writeEvent, NativeMethods.INFINITE);
                    if (waitResult != NativeMethods.WAIT_OBJECT_0 || _stop)
                        break;

                    if (!NativeMethods.GetOverlappedResult(_fileHandle, ref ov, out written, false))
                    {
                        error = Marshal.GetLastWin32Error();
                        Log($"GetOverlappedResult(write) failed: {error}");
                        break;
                    }
                }
                else
                {
                    Log($"WriteFile failed: {error}");
                    break;
                }
            }
        }

        Log("Write loop exited");
    }

    private void EnqueueWrite(byte[] data)
    {
        lock (_writeQueueLock)
        {
            if (_writeQueue.Count >= MAX_WRITE_QUEUE_SIZE)
            {
                Log("Write queue full, dropping message");
                return;
            }
            _writeQueue.Enqueue(data);
        }
        _writeQueueEvent.Set();
    }

    #endregion

    #region Helpers

    private byte[] BuildPingFrame(uint seq)
    {
        long ticks = UtcTicks100ns();
        var message = PingMessageCodec.CreateMessage(seq, ticks);
        return PingMessageCodec.SerializeWithFraming(message);
    }

    private void HandleReceivedPayload(byte[] data)
    {
        if (data == null || data.Length == 0)
            return;

        // Try to parse multiple frames (if any)
        int offset = 0;
        while (offset < data.Length)
        {
            var remaining = data.AsSpan(offset);
            if (!PingMessageCodec.TryParseFramed(remaining, out var message, out int bytesConsumed) || message == null)
            {
                break;
            }

            if (bytesConsumed == 0)
                break;

            // Calculate RTT
            long now = UtcTicks100ns();
            long rtt = Math.Max(0, now - message.UtcTicks);
            double rttMs = rtt / 10000.0; // 100ns ticks to ms

            Log($"Received echo seq={message.SequenceNumber}, payload={message.Payload.Length} bytes, RTT={rttMs:F2} ms");

            offset += bytesConsumed;
        }

        if (offset != data.Length)
        {
            Log($"WARNING: Received {data.Length} bytes but consumed {offset}");
        }
    }

    private static long UtcTicks100ns()
    {
        return DateTime.UtcNow.Ticks;
    }

    private static void Log(string message)
    {
        Console.WriteLine($"[SimpleServer] {message}");
    }

    #endregion
}
