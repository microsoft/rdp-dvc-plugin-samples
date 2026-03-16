// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Rdp.Simple.Plugin.Protocol;

namespace Rdp.Simple.Plugin.Server
{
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
        private readonly DvcReassembler _reassembler = new DvcReassembler();

        // Stop flag
        private volatile bool _stop = false;

        // Write queue for file handle mode
        private readonly Queue<byte[]> _writeQueue = new Queue<byte[]>();
        private readonly object _writeQueueLock = new object();
        private readonly AutoResetEvent _writeQueueEvent = new AutoResetEvent(false);
        private const int MAX_WRITE_QUEUE_SIZE = 100;

        // Threads for file handle mode
        private Thread _readThread;
        private Thread _writeThread;

        public SimpleServer(bool useFileHandle)
        {
            _useFileHandle = useFileHandle;
        }

        /// <summary>
        /// Main entry point. Returns exit code.
        /// </summary>
        public int Run()
        {
            Log(string.Format("Starting SimpleServer (PID={0})", System.Diagnostics.Process.GetCurrentProcess().Id));
            Log(string.Format("Mode: {0}", _useFileHandle ? "File Handle" : "WTS API"));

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
            Log(string.Format("Opening channel '{0}'...", CHANNEL_NAME));

            _channel = NativeMethods.WTSVirtualChannelOpenEx(
                NativeMethods.WTS_CURRENT_SESSION,
                CHANNEL_NAME,
                NativeMethods.WTS_CHANNEL_OPTION_DYNAMIC);

            if (_channel == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                Log(string.Format("WTSVirtualChannelOpenEx failed: {0}", error));
                return false;
            }

            Log("Channel opened successfully");

            if (_useFileHandle)
            {
                // Query file handle for overlapped I/O
                IntPtr buffer;
                uint bytesReturned;
                if (!NativeMethods.WTSVirtualChannelQuery(
                    _channel,
                    NativeMethods.WTS_VIRTUAL_CLASS.WTSVirtualFileHandle,
                    out buffer,
                    out bytesReturned))
                {
                    int error = Marshal.GetLastWin32Error();
                    Log(string.Format("WTSVirtualChannelQuery failed: {0}", error));
                    return false;
                }

                try
                {
                    if (bytesReturned != (uint)IntPtr.Size)
                    {
                        Log(string.Format("Unexpected query result size: {0}", bytesReturned));
                        return false;
                    }

                    _fileHandle = Marshal.ReadIntPtr(buffer);
                    Log(string.Format("File handle acquired: 0x{0:X}", _fileHandle.ToInt64()));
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
                    Log(string.Format("CreateEvent failed: {0}", Marshal.GetLastWin32Error()));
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

                uint written;
                if (!NativeMethods.WTSVirtualChannelWrite(_channel, framed, (uint)framed.Length, out written))
                {
                    int error = Marshal.GetLastWin32Error();
                    Log(string.Format("WTSVirtualChannelWrite failed: {0}", error));
                    break;
                }

                Log(string.Format("Sent ping seq={0}, size={1}", seq, framed.Length));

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
                    Log(string.Format("WTSVirtualChannelRead failed: {0}", error));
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
                    Log(string.Format("Read too few bytes: {0}", cb));
                    continue;
                }

                uint len = BitConverter.ToUInt32(buf, 0);
                uint flags = BitConverter.ToUInt32(buf, 4);

                byte[] payload = new byte[cb - 8];
                Array.Copy(buf, 8, payload, 0, (int)(cb - 8));

                byte[] full;
                if (_reassembler.Push(payload, flags, out full))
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
                    Log(string.Format("Queued ping seq={0}", seq));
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

            if (_readThread != null) _readThread.Join(1000);
            if (_writeThread != null) _writeThread.Join(1000);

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

                uint cb;
                bool ok = NativeMethods.ReadFile(_fileHandle, buf, (uint)buf.Length, out cb, ref ov);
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
                                Log(string.Format("GetOverlappedResult(read) failed: {0}", error));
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
                            Log(string.Format("ReadFile failed: {0}", error));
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
                byte[] full = _reassembler.PushRead(buf, (int)cb);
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

                byte[] data;
                lock (_writeQueueLock)
                {
                    if (_writeQueue.Count == 0)
                        continue;
                    data = _writeQueue.Dequeue();
                }

                if (data == null || _fileHandle == IntPtr.Zero)
                    continue;

                NativeMethods.ResetEvent(_writeEvent);

                uint written;
                bool ok = NativeMethods.WriteFile(_fileHandle, data, (uint)data.Length, out written, ref ov);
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
                            Log(string.Format("GetOverlappedResult(write) failed: {0}", error));
                            break;
                        }
                    }
                    else
                    {
                        Log(string.Format("WriteFile failed: {0}", error));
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
            long ticks = DateTime.UtcNow.Ticks;
            var message = PingMessageCodec.CreateMessage(seq, ticks);
            return PingMessageCodec.SerializeWithFraming(message);
        }

        private void HandleReceivedPayload(byte[] data)
        {
            if (data == null || data.Length == 0)
                return;

            // Try to parse frame
            PingMessage message;
            if (!PingMessageCodec.TryParseFramed(data, out message) || message == null)
            {
                Log(string.Format("WARNING: Failed to parse {0} bytes as PingMessage", data.Length));
                return;
            }

            // Calculate RTT
            long now = DateTime.UtcNow.Ticks;
            long rtt = Math.Max(0, now - message.UtcTicks);
            double rttMs = rtt / 10000.0; // 100ns ticks to ms

            Log(string.Format("Received echo seq={0}, payload={1} bytes, RTT={2:F2} ms",
                message.SequenceNumber, message.Payload.Length, rttMs));
        }

        private static void Log(string message)
        {
            Console.WriteLine("[SimpleServer] " + message);
        }

        #endregion
    }
}
