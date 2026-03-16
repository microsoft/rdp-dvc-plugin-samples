// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Rdp.Plugin.Common;
using Rdp.Plugin.Protocol;

namespace Rdp.Plugin.Server
{
    /// <summary>
    /// Lifecycle states (explicit state machine matching C++ pattern)
    /// </summary>
    public enum ServerState
    {
        Closed = 0,
        Opening = 1,
        Running = 2,
        Stopping = 3
    }

    /// <summary>
    /// Reassembles fragments using CHANNEL_FLAG_FIRST / CHANNEL_FLAG_LAST.
    /// Strict state validation matching C++ implementation.
    /// </summary>
    internal class DvcReassembler
    {
        private readonly List<byte> _buffer = new();
        private bool _hasStarted = false;

        /// <summary>
        /// Returns true if outMessage now contains a complete message.
        /// </summary>
        public bool Push(byte[] payload, uint flags, out byte[] outMessage)
        {
            outMessage = Array.Empty<byte>();

            // Strict FIRST/LAST validation matching C++ state machine
            if ((flags & NativeMethods.WtsApi.CHANNEL_FLAG_FIRST) != 0)
            {
                if (_buffer.Count > 0)
                {
                    Console.WriteLine($"[DvcReassembler] CHANNEL_FLAG_FIRST with in-progress buffer, discarding {_buffer.Count} bytes");
                }
                _buffer.Clear();
                _hasStarted = true;
            }
            else if (!_hasStarted)
            {
                // Middle or LAST fragment without FIRST: discard
                Console.WriteLine($"[DvcReassembler] Fragment received without CHANNEL_FLAG_FIRST (flags=0x{flags:X}), discarding {payload.Length} bytes");
                return false;
            }

            if (payload != null && payload.Length > 0)
            {
                _buffer.AddRange(payload);
            }

            if ((flags & NativeMethods.WtsApi.CHANNEL_FLAG_LAST) != 0)
            {
                if (!_hasStarted)
                {
                    Console.WriteLine("[DvcReassembler] CHANNEL_FLAG_LAST without active buffer, discarding");
                    Reset();
                    return false;
                }
                outMessage = _buffer.ToArray();
                _buffer.Clear();
                _hasStarted = false;
                return true;
            }
            return false;
        }

        public void Reset()
        {
            _buffer.Clear();
            _hasStarted = false;
        }
    }

    /// <summary>
    /// Server-side RDP plugin that runs inside an RDP session.
    /// Opens a DVC channel and exchanges ping messages with the client plugin.
    /// Matches C++ rdp-plugin-server architecture.
    /// </summary>
    public class RdpPluginServerClient
    {
        private const int READ_TIMEOUT_MS = 10000;
        private const int PING_INTERVAL_MS = 1000;
        private const string CHANNEL_NAME = "dvc::sample::advancedplugin";
        private const int HOTKEY_ID_ESC = 1;

        // Write queue limits (prevent unbounded growth if client stops reading)
        private const int MAX_WRITE_QUEUE_SIZE = 100;

        // Channel state
        private IntPtr _channelHandle = IntPtr.Zero;
        private IntPtr _fileHandle = IntPtr.Zero;

        // Lifecycle state machine (matching C++ pattern)
        private volatile ServerState _state = ServerState.Closed;

        // Thread control
        private readonly bool _useFileHandle;
        private volatile bool _shouldExit = false;        // FINAL process exit only
        private volatile bool _sessionConnected = false;

        // Threads
        private Thread? _pingThread = null;
        private Thread? _readThread = null;
        private Thread? _writeThread = null;

        // Synchronization
        private readonly object _wtsApiLock = new object(); // WTS APIs are NOT thread-safe
        private readonly object _seqLock = new object();
        private uint _sequenceNumber = 0;

        // Reassembler for fragmented messages (matching C++ DvcReassembler)
        private readonly DvcReassembler _reassembler = new();

        // Events for overlapped I/O
        private IntPtr _readEvent = IntPtr.Zero;
        private IntPtr _writeEvent = IntPtr.Zero;
        private IntPtr _writeQueueEvent = IntPtr.Zero;

        // Windows
        private IntPtr _messageWindow = IntPtr.Zero;
        private IntPtr _renderWindow = IntPtr.Zero;
        private NativeMethods.User32.RECT _renderClientRect = new NativeMethods.User32.RECT();

        // Render hint bookkeeping
        private readonly object _renderHintLock = new object();
        private ulong _renderHintId = 0;

        // Exit event and thread ID for cross-thread shutdown
        private static IntPtr s_exitEvent = IntPtr.Zero;
        private static IntPtr s_msgWnd = IntPtr.Zero;
        private static uint s_msgTid = 0;

        // Keep delegates alive to prevent GC
        private NativeMethods.User32.WndProcDelegate? _msgWndProcDelegate;
        private NativeMethods.User32.WndProcDelegate? _renderWndProcDelegate;

        public RdpPluginServerClient(bool useFileHandle)
        {
            _useFileHandle = useFileHandle;
        }

        /// <summary>
        /// Main run loop: monitors session state, opens channel, sends pings, reads responses, displays RTT.
        /// </summary>
        public int Run()
        {
            Console.WriteLine($"[RdpPluginServer] Starting. PID={System.Diagnostics.Process.GetCurrentProcess().Id}");

            // Record the thread id that owns the message loop
            s_msgTid = NativeMethods.User32.GetCurrentThreadId();

            // Create exit event for cross-thread shutdown
            s_exitEvent = NativeMethods.Kernel32.CreateEvent(IntPtr.Zero, true, false, null);
            if (s_exitEvent == IntPtr.Zero)
            {
                Console.WriteLine($"[RdpPluginServer] Failed to create exit event: {Marshal.GetLastWin32Error()}");
                return 1;
            }

            // Install console Ctrl+C handler
            Console.CancelKeyPress += (sender, e) =>
            {
                Console.WriteLine("[RdpPluginServer] Ctrl+C received, initiating shutdown...");
                e.Cancel = true; // Prevent immediate termination
                RequestExit();
            };

            if (!CreateMessageWindow())
            {
                Console.WriteLine("[RdpPluginServer] Failed to create message window.");
                return 1;
            }

            // Check if already in connected session and try to open channel
            CheckAndOpenChannel();

            // Run message loop until exit requested
            MessageLoop();

            // Final shutdown
            _shouldExit = true;
            StopWorkers();
            CloseChannel();
            DestroyMessageWindow();

            if (s_exitEvent != IntPtr.Zero)
            {
                NativeMethods.Kernel32.CloseHandle(s_exitEvent);
                s_exitEvent = IntPtr.Zero;
            }

            Console.WriteLine("[RdpPluginServer] Exit.");
            return 0;
        }

        private void CheckAndOpenChannel()
        {
            Console.WriteLine("[RdpPluginServer] Checking initial session state...");

            IntPtr buffer = IntPtr.Zero;
            try
            {
                if (!NativeMethods.WtsApi.WTSQuerySessionInformationW(
                    NativeMethods.WtsApi.WTS_CURRENT_SERVER_HANDLE,
                    NativeMethods.WtsApi.WTS_CURRENT_SESSION,
                    NativeMethods.WtsApi.WTS_INFO_CLASS.WTSConnectState,
                    out buffer,
                    out uint bytesReturned))
                {
                    Console.WriteLine($"[RdpPluginServer] WTSQuerySessionInformationW failed: {Marshal.GetLastWin32Error()} - will wait for session notifications");
                    return;
                }

                var state = (NativeMethods.WtsApi.WTS_CONNECTSTATE_CLASS)Marshal.ReadInt32(buffer);

                if (state == NativeMethods.WtsApi.WTS_CONNECTSTATE_CLASS.WTSActive ||
                    state == NativeMethods.WtsApi.WTS_CONNECTSTATE_CLASS.WTSConnected)
                {
                    Console.WriteLine("[RdpPluginServer] Session is connected, opening channel...");
                    _sessionConnected = true;
                    OpenChannel();
                }
                else
                {
                    Console.WriteLine($"[RdpPluginServer] Session not connected yet (state={state}), waiting for session notifications...");
                }
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    NativeMethods.WtsApi.WTSFreeMemory(buffer);
            }
        }

        private bool CreateMessageWindow()
        {
            _msgWndProcDelegate = MessageWndProc;

            var wc = new NativeMethods.User32.WNDCLASS
            {
                lpfnWndProc = _msgWndProcDelegate,
                lpszClassName = "DvcServerClientWindow"
            };

            ushort atom = NativeMethods.User32.RegisterClassW(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 0x0582) // ERROR_CLASS_ALREADY_EXISTS
                {
                    Console.WriteLine($"[RdpPluginServer] RegisterClassW failed: {err}");
                    return false;
                }
            }

            IntPtr hwnd = NativeMethods.User32.CreateWindowExW(
                0, "DvcServerClientWindow", "DVC Server (Hidden)", 0,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                Console.WriteLine($"[RdpPluginServer] CreateWindowExW failed: {Marshal.GetLastWin32Error()}");
                return false;
            }

            // Store this pointer for static callback
            NativeMethods.User32.SetWindowLongPtrW(hwnd, NativeMethods.User32.GWLP_USERDATA, 
                GCHandle.ToIntPtr(GCHandle.Alloc(this)));

            _messageWindow = hwnd;
            s_msgWnd = hwnd;

            if (!NativeMethods.WtsApi.WTSRegisterSessionNotificationEx(
                NativeMethods.WtsApi.WTS_CURRENT_SERVER_HANDLE,
                _messageWindow,
                NativeMethods.WtsApi.NOTIFY_FOR_THIS_SESSION))
            {
                Console.WriteLine($"[RdpPluginServer] WTSRegisterSessionNotificationEx failed: {Marshal.GetLastWin32Error()}");
                return false;
            }

            // Register Esc hotkey
            if (!NativeMethods.User32.RegisterHotKey(_messageWindow, HOTKEY_ID_ESC, 0, NativeMethods.User32.VK_ESCAPE))
            {
                Console.WriteLine($"[RdpPluginServer] RegisterHotKey(VK_ESCAPE) failed: {Marshal.GetLastWin32Error()} (Esc may not work, Ctrl+C still should)");
            }

            Console.WriteLine("[RdpPluginServer] Registered for session notifications + hotkeys.");
            return true;
        }

        private void DestroyMessageWindow()
        {
            if (_messageWindow != IntPtr.Zero)
            {
                NativeMethods.User32.UnregisterHotKey(_messageWindow, HOTKEY_ID_ESC);
                NativeMethods.WtsApi.WTSUnRegisterSessionNotification(_messageWindow);
                
                IntPtr userData = NativeMethods.User32.GetWindowLongPtrW(_messageWindow, NativeMethods.User32.GWLP_USERDATA);
                if (userData != IntPtr.Zero)
                {
                    GCHandle.FromIntPtr(userData).Free();
                    NativeMethods.User32.SetWindowLongPtrW(_messageWindow, NativeMethods.User32.GWLP_USERDATA, IntPtr.Zero);
                }

                NativeMethods.User32.DestroyWindow(_messageWindow);
                s_msgWnd = IntPtr.Zero;
                _messageWindow = IntPtr.Zero;
            }
        }

        private static void RequestExit()
        {
            if (s_exitEvent != IntPtr.Zero)
                NativeMethods.Kernel32.SetEvent(s_exitEvent);

            if (s_msgWnd != IntPtr.Zero)
            {
                NativeMethods.User32.PostMessageW(s_msgWnd, NativeMethods.User32.WM_APP_REQUEST_EXIT, IntPtr.Zero, IntPtr.Zero);
            }
            else if (s_msgTid != 0)
            {
                NativeMethods.User32.PostThreadMessageW(s_msgTid, NativeMethods.User32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private IntPtr MessageWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case NativeMethods.User32.WM_APP_REQUEST_EXIT:
                    Console.WriteLine("[RdpPluginServer] Exit requested.");
                    NativeMethods.User32.PostQuitMessage(0);
                    return IntPtr.Zero;

                case NativeMethods.User32.WM_HOTKEY:
                    if (wParam.ToInt32() == HOTKEY_ID_ESC)
                    {
                        Console.WriteLine("[RdpPluginServer] Esc hotkey pressed, initiating shutdown...");
                        RequestExit();
                        return IntPtr.Zero;
                    }
                    break;

                case NativeMethods.WtsApi.WM_WTSSESSION_CHANGE:
                    int eventType = wParam.ToInt32();
                    int sessionId = lParam.ToInt32();
                    Console.WriteLine($"[RdpPluginServer] WM_WTSSESSION_CHANGE event={eventType} sessionId={sessionId}");

                    switch (eventType)
                    {
                        case NativeMethods.WtsApi.WTS_REMOTE_CONNECT:
                        case NativeMethods.WtsApi.WTS_SESSION_LOGON:
                            _sessionConnected = true;
                            Console.WriteLine("[RdpPluginServer] Session connected: opening channel");
                            StopWorkers();
                            CloseChannel();
                            OpenChannel();
                            break;

                        case NativeMethods.WtsApi.WTS_REMOTE_DISCONNECT:
                        case NativeMethods.WtsApi.WTS_SESSION_LOGOFF:
                            if (_sessionConnected)
                            {
                                Console.WriteLine("[RdpPluginServer] Session disconnected: closing channel");
                                _sessionConnected = false;
                                StopWorkers();
                                CloseChannel();
                            }
                            break;
                    }
                    return IntPtr.Zero;
            }

            return NativeMethods.User32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void MessageLoop()
        {
            Console.WriteLine("[RdpPluginServer] Entering message loop (Ctrl+C or Esc to exit)...");

            while (true)
            {
                IntPtr[] handles = { s_exitEvent };
                uint result = NativeMethods.User32.MsgWaitForMultipleObjects(
                    1, handles, false, 0xFFFFFFFF, NativeMethods.User32.QS_ALLINPUT);

                if (result == NativeMethods.User32.WAIT_OBJECT_0)
                {
                    Console.WriteLine("[RdpPluginServer] Exit event signaled.");
                    NativeMethods.User32.PostQuitMessage(0);
                }

                // Process all pending messages
                NativeMethods.User32.MSG msg;
                while (NativeMethods.User32.PeekMessageW(out msg, IntPtr.Zero, 0, 0, NativeMethods.User32.PM_REMOVE))
                {
                    if (msg.message == NativeMethods.User32.WM_QUIT)
                    {
                        Console.WriteLine("[RdpPluginServer] WM_QUIT received.");
                        return;
                    }
                    NativeMethods.User32.TranslateMessage(ref msg);
                    NativeMethods.User32.DispatchMessageW(ref msg);
                }
            }
        }

        private void StartWorkers()
        {
            // m_shouldExit is ONLY for final process shutdown.
            // Worker threads exit when:
            //  - _shouldExit becomes true (final shutdown), OR
            //  - channel / file handle becomes invalid, OR
            //  - I/O fails and session disconnect closes channel.
            if (_useFileHandle)
            {
                Console.WriteLine("[WORKERS START] Starting file-handle read/write threads");
                _readThread = new Thread(FileHandleReadLoop) { IsBackground = false };
                _writeThread = new Thread(FileHandleWriteLoop) { IsBackground = false };
                _readThread.Start();
                _writeThread.Start();
            }
            else
            {
                Console.WriteLine("[WORKERS START] Starting WTS ping thread");
                _pingThread = new Thread(PingLoop) { IsBackground = false };
                _pingThread.Start();
            }
        }

        private void StopWorkers()
        {
            // Idempotent stop matching C++ cancellation-token pattern
            if (_state == ServerState.Running)
            {
                _state = ServerState.Stopping;
                Console.WriteLine("[WORKERS STOP] Initiating worker shutdown");
            }
            else if (_state == ServerState.Stopping)
            {
                Console.WriteLine("[WORKERS STOP] Already stopping (idempotent)");
            }

            // Do NOT set _shouldExit here (that would break reconnection behavior).
            // Instead:
            //  - Cancel I/O (file-handle mode)
            //  - Signal events to wake waiters
            //  - Join if running
            if (_useFileHandle && _fileHandle != IntPtr.Zero)
            {
                // https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-cancelioex
                NativeMethods.Kernel32.CancelIoEx(_fileHandle, IntPtr.Zero);
            }

            // Signal events to wake waiters
            if (_readEvent != IntPtr.Zero)
                NativeMethods.Kernel32.SetEvent(_readEvent);
            if (_writeEvent != IntPtr.Zero)
                NativeMethods.Kernel32.SetEvent(_writeEvent);
            if (_writeQueueEvent != IntPtr.Zero)
                NativeMethods.Kernel32.SetEvent(_writeQueueEvent);

            JoinIfJoinable(ref _pingThread, "ping");
            JoinIfJoinable(ref _readThread, "read");
            JoinIfJoinable(ref _writeThread, "write");

            Console.WriteLine("[WORKERS STOP] All workers stopped");
        }

        private void JoinIfJoinable(ref Thread? thread, string name)
        {
            if (thread != null)
            {
                thread.Join();
                Console.WriteLine($"[THREAD EXIT] {name} thread joined");
                thread = null;
            }
        }

        private void PingLoop()
        {
            while (!_shouldExit)
            {
                if (_channelHandle == IntPtr.Zero)
                    break;

                if (_sessionConnected)
                    SendAndReceivePing_WtsApi();

                Thread.Sleep(PING_INTERVAL_MS);
            }
        }

        private void SendAndReceivePing_WtsApi()
        {
            uint seq = NextSequence();
            long ticks = DateTime.UtcNow.Ticks;
            ulong hintId = CurrentRenderHintId();

            var msg = PingMessageHelper.CreatePingMessage(
                seq, ticks, PingMessageHelper.DefaultPayloadSize,
                hintId, hintId != 0 ? NativeMethods.WtsApi.WTS_RENDER_HINT_MAPPEDWINDOW : NativeMethods.WtsApi.WTS_RENDER_HINT_CLEAR);

            byte[] framed = PingMessageHelper.SerializeWithFraming(msg);
            if (framed.Length == 0) return;

            lock (_wtsApiLock)
            {
                if (!NativeMethods.WtsApi.WTSVirtualChannelWrite(
                    _channelHandle, framed, (uint)framed.Length, out uint written))
                {
                    Console.WriteLine($"[RdpPluginServer] WTSVirtualChannelWrite failed: {Marshal.GetLastWin32Error()}");
                    return;
                }
            }

            // Read PDUs until complete message (handles fragmentation via reassembler)
            _reassembler.Reset();
            while (true)
            {
                byte[] buf = new byte[4096];
                uint cb = 0;

                lock (_wtsApiLock)
                {
                    if (!NativeMethods.WtsApi.WTSVirtualChannelRead(
                        _channelHandle, READ_TIMEOUT_MS, buf, (uint)buf.Length, ref cb))
                    {
                        Console.WriteLine($"[RdpPluginServer] WTSVirtualChannelRead failed: {Marshal.GetLastWin32Error()}");
                        return;
                    }
                }

                if (cb == 0) return;
                if (cb < 8) return; // Need at least CHANNEL_PDU_HEADER

                uint len = BitConverter.ToUInt32(buf, 0);
                uint flags = BitConverter.ToUInt32(buf, 4);

                byte[] payload = new byte[cb - 8];
                Array.Copy(buf, 8, payload, 0, (int)(cb - 8));

                if (_reassembler.Push(payload, flags, out byte[] full))
                {
                    HandleReceivedPayload(full);
                    break;
                }
            }
        }

        private void HandleReceivedPayload(byte[] payload)
        {
            if (payload == null || payload.Length == 0)
                return;

            // Match C++ bytesConsumed loop: consume multiple frames if present in one buffer
            int offset = 0;
            int frameCount = 0;

            while (offset < payload.Length)
            {
                int remaining = payload.Length - offset;
                if (remaining < PingMessageHelper.FrameHeaderSize)
                    break;

                // Create a span/array starting at offset
                var frameData = new byte[remaining];
                Array.Copy(payload, offset, frameData, 0, remaining);

                if (!PingMessageHelper.TryParseFramed(frameData, out var msg, out int bytesConsumed) || msg == null)
                {
                    if (remaining >= PingMessageHelper.FrameHeaderSize)
                    {
                        Console.WriteLine($"[RdpPluginServer] TryParseFramed failed with {remaining} bytes remaining");
                    }
                    break; // Partial frame or invalid data
                }

                if (bytesConsumed == 0)
                {
                    Console.WriteLine("[RdpPluginServer] TryParseFramed returned 0 bytesConsumed, breaking to prevent infinite loop");
                    break;
                }

                frameCount++;

                // Process message
                long now = DateTime.UtcNow.Ticks;
                double rttMs = (double)(now - msg.UtcTicks) / TimeSpan.TicksPerMillisecond;

                Console.WriteLine($"[RdpPluginServer] Ping#{msg.SequenceNumber} payload={msg.Payload.Length} rttMs={rttMs:F2} hintId=0x{msg.RenderHintId:X} hintType={msg.RenderHintType}");

                offset += bytesConsumed;
            }

            // Match C++ warning: log if not all bytes consumed
            if (offset != payload.Length)
            {
                Console.WriteLine($"[RdpPluginServer] WARNING: Received {payload.Length} bytes but consumed {offset} (remaining={payload.Length - offset}, frames={frameCount})");
            }
        }

        private uint NextSequence()
        {
            lock (_seqLock)
            {
                return ++_sequenceNumber;
            }
        }

        private ulong CurrentRenderHintId()
        {
            lock (_renderHintLock)
            {
                return _renderHintId;
            }
        }

        private void ClearRenderHint()
        {
            lock (_renderHintLock)
            {
                ClearRenderHintNoLock();
            }
        }

        private void ClearRenderHintNoLock()
        {
            if (_renderHintId != 0)
            {
                ulong id = _renderHintId;
                NativeMethods.WtsApi.WTSSetRenderHint(ref id, _renderWindow, NativeMethods.WtsApi.WTS_RENDER_HINT_CLEAR, 0, IntPtr.Zero);
                _renderHintId = 0;
            }
        }

        private void OpenChannel()
        {
            if (!_sessionConnected)
            {
                Console.WriteLine("[RdpPluginServer] Not opening channel: session not connected.");
                return;
            }

            _state = ServerState.Opening;
            StopWorkers();
            CloseChannel();

            Console.WriteLine($"[OPEN START] Opening DVC '{CHANNEL_NAME}' mode={(_useFileHandle ? "filehandle" : "wts")}");

            if (_useFileHandle)
            {
                // Open the DVC for current session.
                // Returns IntPtr.Zero on failure (not INVALID_HANDLE_VALUE).
                // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelopenex
                _channelHandle = NativeMethods.WtsApi.WTSVirtualChannelOpenEx(
                    NativeMethods.WtsApi.WTS_CURRENT_SESSION,
                    CHANNEL_NAME,
                    NativeMethods.WtsApi.WTS_CHANNEL_OPTION_DYNAMIC);

                if (_channelHandle == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    Console.WriteLine($"[RdpPluginServer] WTSVirtualChannelOpenEx failed: {error} (will retry on session reconnect)");
                    _state = ServerState.Closed;
                    return;
                }

                // Query the underlying file handle used for I/O.
                // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelquery
                if (!NativeMethods.WtsApi.WTSVirtualChannelQuery(
                    _channelHandle,
                    NativeMethods.WtsApi.WTS_VIRTUAL_CLASS.WTSVirtualFileHandle,
                    out IntPtr buffer,
                    out uint bytesReturned))
                {
                    int error = Marshal.GetLastWin32Error();
                    Console.WriteLine($"[RdpPluginServer] WTSVirtualChannelQuery(WTSVirtualFileHandle) failed: {error}");
                    _state = ServerState.Closed;
                    CloseChannel();
                    return;
                }

                try
                {
                    if (bytesReturned != (uint)IntPtr.Size)
                    {
                        Console.WriteLine($"[RdpPluginServer] WTSVirtualChannelQuery unexpected size: {bytesReturned}");
                        _state = ServerState.Closed;
                        CloseChannel();
                        return;
                    }

                    _fileHandle = Marshal.ReadIntPtr(buffer);
                    Console.WriteLine("[MODE] File-handle mode activated");

                    // Manual-reset events used to wake waiting OVERLAPPED operations.
                    _readEvent = NativeMethods.Kernel32.CreateEvent(IntPtr.Zero, true, false, null);
                    _writeEvent = NativeMethods.Kernel32.CreateEvent(IntPtr.Zero, true, false, null);
                    _writeQueueEvent = NativeMethods.Kernel32.CreateEvent(IntPtr.Zero, true, false, null);

                    if (_readEvent == IntPtr.Zero || _writeEvent == IntPtr.Zero || _writeQueueEvent == IntPtr.Zero)
                    {
                        Console.WriteLine($"[RdpPluginServer] CreateEventW failed: {Marshal.GetLastWin32Error()}");
                        _state = ServerState.Closed;
                        CloseChannel();
                        return;
                    }
                }
                finally
                {
                    NativeMethods.WtsApi.WTSFreeMemory(buffer);
                }
            }
            else
            {
                // WTS API mode
                _channelHandle = NativeMethods.WtsApi.WTSVirtualChannelOpenEx(
                    NativeMethods.WtsApi.WTS_CURRENT_SESSION,
                    CHANNEL_NAME,
                    NativeMethods.WtsApi.WTS_CHANNEL_OPTION_DYNAMIC);

                if (_channelHandle == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    Console.WriteLine($"[RdpPluginServer] WTSVirtualChannelOpenEx failed: {error} (will retry on session reconnect)");
                    _state = ServerState.Closed;
                    return;
                }

                Console.WriteLine("[MODE] WTS API mode activated");
            }

            _state = ServerState.Running;
            Console.WriteLine("[OPEN SUCCESS] Channel opened successfully");

            _sequenceNumber = 0; // Reset sequence
        
            // Create render window and set render hint
            CreateOrUpdateRenderWindow();
            StartWorkers();
        }

        private void CreateOrUpdateRenderWindow()
        {
            if (_renderWindow != IntPtr.Zero)
            {
                UpdateRenderHintFromClientRect();
                return;
            }

            _renderWndProcDelegate = RenderWndProc;

            var wc = new NativeMethods.User32.WNDCLASS
            {
                lpfnWndProc = _renderWndProcDelegate,
                lpszClassName = "DvcRenderWindow"
            };

            ushort atom = NativeMethods.User32.RegisterClassW(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 0x0582) // ERROR_CLASS_ALREADY_EXISTS
                {
                    Console.WriteLine($"[RdpPluginServer] RegisterClassW(render) failed: {err}");
                    return;
                }
            }

            int screenW = NativeMethods.User32.GetSystemMetrics(NativeMethods.User32.SM_CXSCREEN);
            int screenH = NativeMethods.User32.GetSystemMetrics(NativeMethods.User32.SM_CYSCREEN);

            int winW = (int)(screenW * 0.8);
            int winH = (int)(screenH * 0.8);
            int x = (screenW - winW) / 2;
            int y = (screenH - winH) / 2;

            IntPtr hwnd = NativeMethods.User32.CreateWindowExW(
                0, "DvcRenderWindow", "DVC Render (Esc exits)",
                NativeMethods.User32.WS_OVERLAPPEDWINDOW | NativeMethods.User32.WS_VISIBLE,
                x, y, winW, winH, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                Console.WriteLine($"[RdpPluginServer] CreateWindowExW(render) failed: {Marshal.GetLastWin32Error()}");
                return;
            }

            NativeMethods.User32.SetWindowLongPtrW(hwnd, NativeMethods.User32.GWLP_USERDATA,
                GCHandle.ToIntPtr(GCHandle.Alloc(this)));
            _renderWindow = hwnd;

            NativeMethods.User32.GetClientRect(_renderWindow, out _renderClientRect);
            UpdateRenderHintFromClientRect();
        }

        private void PaintPlaceholder(IntPtr hWnd)
        {
            NativeMethods.User32.PAINTSTRUCT ps = new NativeMethods.User32.PAINTSTRUCT();
            IntPtr hdc = NativeMethods.User32.BeginPaint(hWnd, out ps);

            NativeMethods.User32.RECT client = new NativeMethods.User32.RECT();
            NativeMethods.User32.GetClientRect(hWnd, out client);

            // Fill with white
            NativeMethods.User32.FillRect(hdc, ref client, NativeMethods.User32.GetStockObject(NativeMethods.User32.WHITE_BRUSH));
            NativeMethods.User32.SetBkMode(hdc, NativeMethods.User32.TRANSPARENT);

            // Light gray "REMOTE" tiling
            NativeMethods.User32.SetTextColor(hdc, NativeMethods.User32.RGB(192, 192, 192));
            string remoteText = "REMOTE";
            NativeMethods.User32.SIZE remoteSize;
            NativeMethods.User32.GetTextExtentPoint32W(hdc, remoteText, remoteText.Length, out remoteSize);

            for (int y = 0; y < client.bottom; y += remoteSize.cy + 6)
            {
                for (int x = 0; x < client.right; x += remoteSize.cx + 12)
                {
                    NativeMethods.User32.TextOutW(hdc, x, y, remoteText, remoteText.Length);
                }
            }

            // Center black rect: 80% of client
            int cw = client.right - client.left;
            int ch = client.bottom - client.top;

            NativeMethods.User32.RECT black = new NativeMethods.User32.RECT();
            black.left = (cw - (int)(cw * 0.8)) / 2;
            black.top = (ch - (int)(ch * 0.8)) / 2;
            black.right = black.left + (int)(cw * 0.8);
            black.bottom = black.top + (int)(ch * 0.8);

            NativeMethods.User32.FillRect(hdc, ref black, NativeMethods.User32.GetStockObject(NativeMethods.User32.BLACK_BRUSH));

            // Gray "PLACEHOLDER" tiling inside black rect
            NativeMethods.User32.SetTextColor(hdc, NativeMethods.User32.RGB(128, 128, 128));
            string ph = "PLACEHOLDER";
            NativeMethods.User32.SIZE phSize;
            NativeMethods.User32.GetTextExtentPoint32W(hdc, ph, ph.Length, out phSize);

            for (int y = black.top; y < black.bottom; y += phSize.cy + 6)
            {
                for (int x = black.left; x < black.right; x += phSize.cx + 12)
                {
                    NativeMethods.User32.TextOutW(hdc, x, y, ph, ph.Length);
                }
            }

            NativeMethods.User32.EndPaint(hWnd, ref ps);
        }

        private void UpdateRenderHintFromClientRect()
        {
            if (_renderWindow == IntPtr.Zero)
                return;

       

            // Calculate 80% centered rect from client area (logical pixels)
            int width = _renderClientRect.right - _renderClientRect.left;
            int height = _renderClientRect.bottom - _renderClientRect.top;
        
            int targetWidth = (int)(width * 0.8);
            int targetHeight = (int)(height * 0.8);
            int offsetX = (width - targetWidth) / 2;
            int offsetY = (height - targetHeight) / 2;

            var hintRect = new NativeMethods.User32.RECT
            {
                left = offsetX,
                top = offsetY,
                right = offsetX + targetWidth,
                bottom = offsetY + targetHeight
            };

            Console.WriteLine($"[DvcServerClient] Setting render hint with 80% centered rect: ({hintRect.left},{hintRect.top}) - ({hintRect.right},{hintRect.bottom})");

            // Marshal rect to unmanaged memory
            IntPtr pHintData = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeMethods.User32.RECT)));
            try
            {
                Marshal.StructureToPtr(hintRect, pHintData, false);

                int hr = NativeMethods.WtsApi.WTSSetRenderHint(
                    ref _renderHintId,
                    _renderWindow,
                    NativeMethods.WtsApi.WTS_RENDER_HINT_MAPPEDWINDOW,
                    (uint)Marshal.SizeOf(typeof(NativeMethods.User32.RECT)),
                    pHintData);

                if (hr == 0) // S_OK
                {
                    Console.WriteLine($"[DvcServerClient] WTSSetRenderHint succeeded: RenderHintID=0x{_renderHintId:X}");
                }
                else
                {
                    Console.WriteLine($"[DvcServerClient] WTSSetRenderHint failed: HRESULT=0x{hr:X8}");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pHintData);
            }
        }

        private IntPtr RenderWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case NativeMethods.User32.WM_KEYDOWN:
                    if (wParam.ToInt32() == NativeMethods.User32.VK_ESCAPE)
                    {
                        Console.WriteLine("[RdpPluginServer] Esc pressed in render window, exiting...");
                        RequestExit();
                        return IntPtr.Zero;
                    }
                    break;

                case NativeMethods.User32.WM_CLOSE:
                    Console.WriteLine("[RdpPluginServer] Render window closed, exiting...");
                    RequestExit();
                    return IntPtr.Zero;

                case NativeMethods.User32.WM_SIZE:
                    if (NativeMethods.User32.GetClientRect(hWnd, out _renderClientRect))
                    {
                        UpdateRenderHintFromClientRect();
                        // InvalidateRect would go here if we had it
                    }
                    return IntPtr.Zero;

                case NativeMethods.User32.WM_PAINT:
                    PaintPlaceholder(hWnd);
                    return IntPtr.Zero;

                case NativeMethods.User32.WM_DESTROY:
                    IntPtr userData = NativeMethods.User32.GetWindowLongPtrW(hWnd, NativeMethods.User32.GWLP_USERDATA);
                    if (userData != IntPtr.Zero)
                    {
                        GCHandle.FromIntPtr(userData).Free();
                        NativeMethods.User32.SetWindowLongPtrW(hWnd, NativeMethods.User32.GWLP_USERDATA, IntPtr.Zero);
                    }
                    _renderWindow = IntPtr.Zero;
                    // Recreate if channel still active
                    if (_channelHandle != IntPtr.Zero && _sessionConnected && !_shouldExit)
                    {
                        Console.WriteLine("[RdpPluginServer] Render window destroyed while channel active; recreating.");
                        CreateOrUpdateRenderWindow();
                    }
                    return IntPtr.Zero;
            }

            return NativeMethods.User32.DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private void CloseChannel()
        {
            _state = ServerState.Stopping;
            ClearRenderHint();

            if (_renderWindow != IntPtr.Zero)
            {
                NativeMethods.User32.SetWindowLongPtrW(_renderWindow, NativeMethods.User32.GWLP_USERDATA, IntPtr.Zero);
                NativeMethods.User32.DestroyWindow(_renderWindow);
                _renderWindow = IntPtr.Zero;
            }

            if (_readEvent != IntPtr.Zero)
            {
                NativeMethods.Kernel32.CloseHandle(_readEvent);
                _readEvent = IntPtr.Zero;
            }

            if (_writeEvent != IntPtr.Zero)
            {
                NativeMethods.Kernel32.CloseHandle(_writeEvent);
                _writeEvent = IntPtr.Zero;
            }

            if (_writeQueueEvent != IntPtr.Zero)
            {
                NativeMethods.Kernel32.CloseHandle(_writeQueueEvent);
                _writeQueueEvent = IntPtr.Zero;
            }

            if (_channelHandle != IntPtr.Zero)
            {
                // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelclose
                NativeMethods.WtsApi.WTSVirtualChannelClose(_channelHandle);
                _channelHandle = IntPtr.Zero;
                Console.WriteLine("[CHANNEL CLOSED] WTSVirtualChannelClose completed");
            }

            _fileHandle = IntPtr.Zero;
            _reassembler.Reset();
            _state = ServerState.Closed;
        }

        private void FileHandleWriteLoop()
        {
            while (!_shouldExit)
            {
                if (_fileHandle == IntPtr.Zero) break;

                uint seq = NextSequence();
                long ticks = DateTime.UtcNow.Ticks;
                ulong hintId = CurrentRenderHintId();

                var msg = PingMessageHelper.CreatePingMessage(
                    seq, ticks, PingMessageHelper.DefaultPayloadSize,
                    hintId, hintId != 0 ? NativeMethods.WtsApi.WTS_RENDER_HINT_MAPPEDWINDOW : NativeMethods.WtsApi.WTS_RENDER_HINT_CLEAR);

                byte[] framed = PingMessageHelper.SerializeWithFraming(msg);
                if (framed.Length == 0)
                {
                    Thread.Sleep(PING_INTERVAL_MS);
                    continue;
                }

                var overlapped = new NativeMethods.Kernel32.OVERLAPPED { hEvent = _writeEvent };
                NativeMethods.Kernel32.ResetEvent(_writeEvent);

                bool ok = NativeMethods.Kernel32.WriteFile(_fileHandle, framed, (uint)framed.Length, out uint written, ref overlapped);
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == NativeMethods.Kernel32.ERROR_IO_PENDING)
                    {
                        NativeMethods.Kernel32.WaitForSingleObject(_writeEvent, NativeMethods.Kernel32.INFINITE);
                        if (!NativeMethods.Kernel32.GetOverlappedResult(_fileHandle, ref overlapped, out written, false))
                        {
                            if (!_shouldExit)
                                Console.WriteLine($"[RdpPluginServer] GetOverlappedResult(write) failed: {Marshal.GetLastWin32Error()}");
                        }
                    }
                    else if (err == NativeMethods.Kernel32.ERROR_PIPE_NOT_CONNECTED)
                    {
                        Console.WriteLine($"[RdpPluginServer] WriteFile failed: {err} - pipe disconnected, closing channel");
                        CloseChannel();
                        break;
                    }
                    else if (!_shouldExit)
                    {
                        Console.WriteLine($"[RdpPluginServer] WriteFile failed: {err}");
                    }
                }

                Thread.Sleep(PING_INTERVAL_MS);
            }
        }

        private void FileHandleReadLoop()
        {
            Console.WriteLine("[READ LOOP] File-handle read loop started");

            while (!_shouldExit)
            {
                if (_fileHandle == IntPtr.Zero) break;

                _reassembler.Reset();

                while (true)
                {
                    byte[] buf = new byte[4096];
                    var overlapped = new NativeMethods.Kernel32.OVERLAPPED { hEvent = _readEvent };
                    NativeMethods.Kernel32.ResetEvent(_readEvent);

                    // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-readfile
                    bool ok = NativeMethods.Kernel32.ReadFile(_fileHandle, buf, (uint)buf.Length, out uint cb, ref overlapped);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == NativeMethods.Kernel32.ERROR_IO_PENDING)
                        {
                            NativeMethods.Kernel32.WaitForSingleObject(_readEvent, NativeMethods.Kernel32.INFINITE);

                            // https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-getoverlappedresult
                            if (!NativeMethods.Kernel32.GetOverlappedResult(_fileHandle, ref overlapped, out cb, false))
                            {
                                int overlappedError = Marshal.GetLastWin32Error();

                                // Classify errors matching C++ behavior
                                if (_shouldExit || overlappedError == NativeMethods.Kernel32.ERROR_OPERATION_ABORTED)
                                {
                                    Console.WriteLine("[RdpPluginServer] Read cancelled (shutdown)");
                                }
                                else if (overlappedError == NativeMethods.Kernel32.ERROR_BROKEN_PIPE ||
                                         overlappedError == NativeMethods.Kernel32.ERROR_PIPE_NOT_CONNECTED ||
                                         overlappedError == NativeMethods.Kernel32.ERROR_NO_DATA)
                                {
                                    Console.WriteLine("[RdpPluginServer] Channel closed (broken pipe/disconnect), triggering reconnect");
                                }
                                else
                                {
                                    Console.WriteLine($"[RdpPluginServer] GetOverlappedResult(read) failed: {overlappedError}");
                                }
                                break;
                            }
                        }
                        else if (_shouldExit)
                        {
                            Console.WriteLine("[RdpPluginServer] Read loop exit (shutdown requested)");
                            break;
                        }
                        else
                        {
                            // Classify synchronous errors
                            if (err == NativeMethods.Kernel32.ERROR_BROKEN_PIPE ||
                                err == NativeMethods.Kernel32.ERROR_PIPE_NOT_CONNECTED ||
                                err == NativeMethods.Kernel32.ERROR_NO_DATA)
                            {
                                Console.WriteLine($"[RdpPluginServer] ReadFile failed: broken pipe/disconnect ({err}), triggering reconnect");
                            }
                            else
                            {
                                Console.WriteLine($"[RdpPluginServer] ReadFile failed: {err}");
                            }
                            break;
                        }
                    }

                    if (cb == 0)
                    {
                        Console.WriteLine("[RdpPluginServer] Channel closed (read 0).");
                        break;
                    }

                    if (cb < 8) break; // Need at least CHANNEL_PDU_HEADER

                    uint len = BitConverter.ToUInt32(buf, 0);
                    uint flags = BitConverter.ToUInt32(buf, 4);

                    byte[] payload = new byte[cb - 8];
                    Array.Copy(buf, 8, payload, 0, (int)(cb - 8));

                    if (_reassembler.Push(payload, flags, out byte[] full))
                    {
                        HandleReceivedPayload(full);
                        break;
                    }
                }

                // No automatic reopen here: session notifications / outer logic own that policy.
                break;
            }

            Console.WriteLine("[READ LOOP] File-handle read loop exiting");
        }

        /// <summary>
        /// Closes the virtual channel handle and cleans up resources.
        /// </summary>
        private void Cleanup()
        {
            Console.WriteLine($"[RdpPluginServer] Cleanup() called");

            // Close channel
            CloseChannel();

            // Unregister session notifications
            if (_messageWindow != IntPtr.Zero)
            {
                Console.WriteLine("[RdpPluginServer] Unregistering session notifications");
                NativeMethods.WtsApi.WTSUnRegisterSessionNotification(_messageWindow);

                Console.WriteLine("[RdpPluginServer] Destroying message window");
                NativeMethods.User32.DestroyWindow(_messageWindow);
                _messageWindow = IntPtr.Zero;
            }

            Console.WriteLine("[RdpPluginServer] Cleanup complete");
        }
    }
}
