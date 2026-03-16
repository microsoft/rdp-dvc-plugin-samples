// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;

namespace Rdp.Plugin.Common
{
    /// <summary>
    /// P/Invoke declarations for native Windows APIs used by DVC server.
    /// </summary>
    public static class NativeMethods
    {
        /// <summary>
        /// kernel32.dll - Windows Kernel functions.
        /// </summary>
        public static class Kernel32
        {
            // Error codes
            public const int ERROR_IO_PENDING = 997;
            public const int ERROR_PIPE_NOT_CONNECTED = 233;
            public const int ERROR_BROKEN_PIPE = 109;
            public const int ERROR_NO_DATA = 232;
            public const int ERROR_OPERATION_ABORTED = 995;

            // Wait constants
            public const uint WAIT_OBJECT_0 = 0x00000000;
            public const uint WAIT_TIMEOUT = 0x00000102;
            public const uint WAIT_FAILED = 0xFFFFFFFF;
            public const uint INFINITE = 0xFFFFFFFF;

            // DuplicateHandle constants
            public const uint DUPLICATE_SAME_ACCESS = 0x00000002;

            /// <summary>
            /// Overlapped structure for asynchronous I/O operations.
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public struct OVERLAPPED
            {
                public IntPtr Internal;
                public IntPtr InternalHigh;
                public uint Offset;
                public uint OffsetHigh;
                public IntPtr hEvent;
            }

            /// <summary>
            /// Reads data from a file or I/O device.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool ReadFile(
                IntPtr hFile,
                [Out] byte[] lpBuffer,
                uint nNumberOfBytesToRead,
                out uint lpNumberOfBytesRead,
                ref OVERLAPPED lpOverlapped);

            /// <summary>
            /// Writes data to a file or I/O device.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WriteFile(
                IntPtr hFile,
                [In] byte[] lpBuffer,
                uint nNumberOfBytesToWrite,
                out uint lpNumberOfBytesWritten,
                ref OVERLAPPED lpOverlapped);

            /// <summary>
            /// Closes an open object handle.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CloseHandle(IntPtr hObject);
        
            /// <summary>
            /// Creates or opens a named or unnamed event object.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr CreateEvent(
                IntPtr lpEventAttributes,
                [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
                [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
                string? lpName);
        
            /// <summary>
            /// Waits until the specified object is in the signaled state or the time-out interval elapses.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern uint WaitForSingleObject(
                IntPtr hHandle,
                uint dwMilliseconds);
        
            /// <summary>
            /// Retrieves the results of an overlapped operation on the specified file, named pipe, or communications device.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetOverlappedResult(
                IntPtr hFile,
                ref OVERLAPPED lpOverlapped,
                out uint lpNumberOfBytesTransferred,
                [MarshalAs(UnmanagedType.Bool)] bool bWait);

            /// <summary>
            /// Duplicates an object handle.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DuplicateHandle(
                IntPtr hSourceProcessHandle,
                IntPtr hSourceHandle,
                IntPtr hTargetProcessHandle,
                out IntPtr lpTargetHandle,
                uint dwDesiredAccess,
                [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
                uint dwOptions);

            /// <summary>
            /// Retrieves a pseudo handle for the current process.
            /// </summary>
            [DllImport("kernel32.dll")]
            public static extern IntPtr GetCurrentProcess();

            /// <summary>
            /// Cancels all pending asynchronous I/O operations issued by the calling thread for the specified file.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool CancelIoEx(
                IntPtr hFile,
                IntPtr lpOverlapped);

            /// <summary>
            /// Sets an event object to the signaled state.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool SetEvent(IntPtr hEvent);

            /// <summary>
            /// Resets an event object to the nonsignaled state.
            /// </summary>
            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool ResetEvent(IntPtr hEvent);
        }

        /// <summary>
        /// user32.dll - Essential User Interface functions for server.
        /// </summary>
        public static class User32
        {
            // Window message constants
            public const uint WM_DESTROY = 0x0002;
            public const uint WM_SIZE = 0x0005;
            public const uint WM_PAINT = 0x000F;
            public const uint WM_CLOSE = 0x0010;
            public const uint WM_QUIT = 0x0012;
            public const uint WM_KEYDOWN = 0x0100;
            public const uint WM_HOTKEY = 0x0312;
            public const uint WM_APP = 0x8000;

            // Custom app messages
            public const uint WM_APP_REQUEST_EXIT = WM_APP + 42;

            // PeekMessage options
            public const uint PM_REMOVE = 0x0001;

            // MsgWaitForMultipleObjects constants
            public const uint QS_ALLINPUT = 0x04FF;
            public const uint WAIT_OBJECT_0 = 0x00000000;

            // Virtual key codes
            public const int VK_ESCAPE = 0x1B;

            // Stock objects for painting
            public const int WHITE_BRUSH = 0;
            public const int BLACK_BRUSH = 4;

            // Text drawing constants
            public const int TRANSPARENT = 1;

            // Window styles
            public const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
            public const uint WS_VISIBLE = 0x10000000;

            // System metrics constants
            public const int SM_CXSCREEN = 0;
            public const int SM_CYSCREEN = 1;

            /// <summary>
            /// Window procedure delegate for handling window messages.
            /// </summary>
            public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

            /// <summary>
            /// Message structure used by GetMessage and related functions.
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public struct MSG
            {
                public IntPtr hwnd;
                public uint message;
                public IntPtr wParam;
                public IntPtr lParam;
                public uint time;
                public POINT pt;
            }

            /// <summary>
            /// Point structure for coordinates.
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public struct POINT
            {
                public int x;
                public int y;
            }

            /// <summary>
            /// Rectangle structure for window dimensions.
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public struct RECT
            {
                public int left;
                public int top;
                public int right;
                public int bottom;
            }

            /// <summary>
            /// PAINTSTRUCT for BeginPaint/EndPaint.
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public struct PAINTSTRUCT
            {
                public IntPtr hdc;
                public int fErase;
                public RECT rcPaint;
                public int fRestore;
                public int fIncUpdate;
                [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
                public byte[] rgbReserved;
            }

            /// <summary>
            /// SIZE structure for text measurements.
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public struct SIZE
            {
                public int cx;
                public int cy;
            }

            /// <summary>
            /// Window class structure for RegisterClass.
            /// </summary>
            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct WNDCLASS
            {
                public uint style;
                public WndProcDelegate lpfnWndProc;
                public int cbClsExtra;
                public int cbWndExtra;
                public IntPtr hInstance;
                public IntPtr hIcon;
                public IntPtr hCursor;
                public IntPtr hbrBackground;
                [MarshalAs(UnmanagedType.LPWStr)]
                public string? lpszMenuName;
                [MarshalAs(UnmanagedType.LPWStr)]
                public string lpszClassName;
            }

            /// <summary>
            /// Retrieves a message from the calling thread's message queue.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

            /// <summary>
            /// Dispatches a message to a window procedure.
            /// </summary>
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr DispatchMessageW(ref MSG lpmsg);

            /// <summary>
            /// Translates virtual-key messages into character messages.
            /// </summary>
            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool TranslateMessage(ref MSG lpMsg);

            /// <summary>
            /// Registers a window class for subsequent use in calls to CreateWindow.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

            /// <summary>
            /// Creates an overlapped, pop-up, or child window.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            public static extern IntPtr CreateWindowExW(
                uint dwExStyle,
                [MarshalAs(UnmanagedType.LPWStr)] string lpClassName,
                [MarshalAs(UnmanagedType.LPWStr)] string? lpWindowName,
                uint dwStyle,
                int x,
                int y,
                int nWidth,
                int nHeight,
                IntPtr hWndParent,
                IntPtr hMenu,
                IntPtr hInstance,
                IntPtr lpParam);

            /// <summary>
            /// Destroys the specified window.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool DestroyWindow(IntPtr hWnd);

            /// <summary>
            /// Retrieves various system metrics and configuration information.
            /// </summary>
            [DllImport("user32.dll")]
            public static extern int GetSystemMetrics(int nIndex);

            /// <summary>
            /// Calls the default window procedure to provide default processing for window messages.
            /// </summary>
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

            /// <summary>
            /// Gets the client rectangle of a window.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

            /// <summary>
            /// Registers a hot key with the system.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool RegisterHotKey(
                IntPtr hWnd,
                int id,
                uint fsModifiers,
                uint vk);

            /// <summary>
            /// Unregisters a hot key previously registered by RegisterHotKey.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool UnregisterHotKey(
                IntPtr hWnd,
                int id);

            /// <summary>
            /// Waits for input events or window messages.
            /// </summary>
            [DllImport("user32.dll", SetLastError = true)]
            public static extern uint MsgWaitForMultipleObjects(
                uint nCount,
                IntPtr[] pHandles,
                [MarshalAs(UnmanagedType.Bool)] bool fWaitAll,
                uint dwMilliseconds,
                uint dwWakeMask);

            /// <summary>
            /// Checks a thread message queue for a message and retrieves it if available.
            /// </summary>
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool PeekMessageW(
                out MSG lpMsg,
                IntPtr hWnd,
                uint wMsgFilterMin,
                uint wMsgFilterMax,
                uint wRemoveMsg);

            /// <summary>
            /// Posts a quit message to the thread's message queue.
            /// </summary>
            [DllImport("user32.dll")]
            public static extern void PostQuitMessage(int nExitCode);

            /// <summary>
            /// Posts a message to a window.
            /// </summary>
            [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool PostMessageW(
                IntPtr hWnd,
                uint Msg,
                IntPtr wParam,
                IntPtr lParam);

            /// <summary>
            /// Retrieves the thread identifier of the calling thread.
            /// </summary>
            [DllImport("kernel32.dll")]
            public static extern uint GetCurrentThreadId();

            /// <summary>
            /// Posts a message to a thread's message queue.
            /// </summary>
            [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool PostThreadMessageW(
                uint idThread,
                uint Msg,
                IntPtr wParam,
                IntPtr lParam);

            /// <summary>
            /// Sets window-specific data.
            /// </summary>
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr SetWindowLongPtrW(
                IntPtr hWnd,
                int nIndex,
                IntPtr dwNewLong);

            /// <summary>
            /// Retrieves window-specific data.
            /// </summary>
            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr GetWindowLongPtrW(
                IntPtr hWnd,
                int nIndex);

            // SetWindowLongPtr indices
            public const int GWLP_USERDATA = -21;

            /// <summary>
            /// Prepares a window for painting.
            /// </summary>
            [DllImport("user32.dll")]
            public static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

            /// <summary>
            /// Marks the end of painting in a window.
            /// </summary>
            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

            /// <summary>
            /// Fills a rectangle with the specified brush.
            /// </summary>
            [DllImport("user32.dll")]
            public static extern int FillRect(IntPtr hDC, ref RECT lprc, IntPtr hbr);

            /// <summary>
            /// Sets the background mode for text output.
            /// </summary>
            [DllImport("gdi32.dll")]
            public static extern int SetBkMode(IntPtr hdc, int mode);

            /// <summary>
            /// Sets the text color.
            /// </summary>
            [DllImport("gdi32.dll")]
            public static extern uint SetTextColor(IntPtr hdc, uint color);

            /// <summary>
            /// Writes text at the specified location.
            /// </summary>
            [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool TextOutW(
                IntPtr hdc,
                int x,
                int y,
                string lpString,
                int c);

            /// <summary>
            /// Gets the dimensions of a string.
            /// </summary>
            [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetTextExtentPoint32W(
                IntPtr hdc,
                string lpString,
                int c,
                out SIZE psizl);

            /// <summary>
            /// Gets a stock object.
            /// </summary>
            [DllImport("gdi32.dll")]
            public static extern IntPtr GetStockObject(int i);

            /// <summary>
            /// Helper to create RGB color value.
            /// </summary>
            public static uint RGB(byte r, byte g, byte b)
            {
                return (uint)((r) | ((g) << 8) | ((b) << 16));
            }
        }

        /// <summary>
        /// wtsapi32.dll - Windows Terminal Services Virtual Channel API.
        /// </summary>
        public static class WtsApi
        {
            /// <summary>
            /// Handle representing the current server (local machine).
            /// </summary>
            public static readonly IntPtr WTS_CURRENT_SERVER_HANDLE = IntPtr.Zero;

            /// <summary>
            /// Constant representing the current session ID.
            /// </summary>
            public const int WTS_CURRENT_SESSION = -1;

            // WTSVirtualChannelOpenEx flags
        
            /// <summary>
            /// Open the channel as a Dynamic Virtual Channel (DVC).
            /// Use this flag with WTSVirtualChannelOpenEx to open a DVC instead of a static virtual channel (SVC).
            /// </summary>
            public const int WTS_CHANNEL_OPTION_DYNAMIC = 0x00000001;
        
            /// <summary>
            /// Low priority for DVC data transfer. Use in combination with WTS_CHANNEL_OPTION_DYNAMIC.
            /// </summary>
            public const int WTS_CHANNEL_OPTION_DYNAMIC_PRI_LOW = 0x00000000;
        
            /// <summary>
            /// Medium priority for DVC data transfer (default). Use in combination with WTS_CHANNEL_OPTION_DYNAMIC.
            /// </summary>
            public const int WTS_CHANNEL_OPTION_DYNAMIC_PRI_MED = 0x00000002;
        
            /// <summary>
            /// High priority for DVC data transfer. Use in combination with WTS_CHANNEL_OPTION_DYNAMIC.
            /// </summary>
            public const int WTS_CHANNEL_OPTION_DYNAMIC_PRI_HIGH = 0x00000004;
        
            /// <summary>
            /// Real-time priority for DVC data transfer. Use in combination with WTS_CHANNEL_OPTION_DYNAMIC.
            /// </summary>
            public const int WTS_CHANNEL_OPTION_DYNAMIC_PRI_REAL = 0x00000006;

            /// <summary>
            /// Header prepended to all DVC data reads.
            /// When using WTSVirtualChannelOpenEx (DVC), all reads include this header.
            /// </summary>
            [StructLayout(LayoutKind.Sequential, Pack = 1)]
            public struct CHANNEL_PDU_HEADER
            {
                public uint length;      // Length of data following this header
                public uint flags;       // PDU flags
            }

            /// <summary>
            /// Minimum buffer size for DVC reads (header + data).
            /// </summary>
            public const int CHANNEL_PDU_LENGTH = 8; // sizeof(CHANNEL_PDU_HEADER)

            // CHANNEL_PDU_HEADER flag constants (pchannel.h)
        
            /// <summary>
            /// The chunk is the beginning of the data written by a single write operation.
            /// Use bitwise comparisons when testing this flag.
            /// </summary>
            public const uint CHANNEL_FLAG_FIRST = 0x01;
        
            /// <summary>
            /// The chunk is the end of the data written by a single write operation.
            /// Use bitwise comparisons when testing this flag.
            /// </summary>
            public const uint CHANNEL_FLAG_LAST = 0x02;
        
            /// <summary>
            /// The chunk is in the middle of a block of data (neither first nor last).
            /// This is the default value (0). Test using: !(flags & CHANNEL_FLAG_FIRST) && !(flags & CHANNEL_FLAG_LAST)
            /// </summary>
            public const uint CHANNEL_FLAG_MIDDLE = 0x00;
        
            /// <summary>
            /// Indicates the end of available data for reading.
            /// Use bitwise comparisons when testing this flag.
            /// </summary>
            public const uint CHANNEL_FLAG_ONLY = (CHANNEL_FLAG_FIRST | CHANNEL_FLAG_LAST);

            /// <summary>
            /// Opens a handle to a virtual channel.
            /// </summary>
            /// <param name="hServer">Handle to server (use WTS_CURRENT_SERVER_HANDLE for local)</param>
            /// <param name="SessionId">Session ID (use WTS_CURRENT_SESSION for current)</param>
            /// <param name="pVirtualName">Virtual channel name (max 7 chars for SVC, max 31 for DVC)</param>
            /// <param name="flags">Channel options (0 for SVC, WTS_CHANNEL_OPTION_DYNAMIC for DVC)</param>
            /// <returns>Handle to virtual channel, or INVALID_HANDLE_VALUE on failure</returns>
            [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
            public static extern IntPtr WTSVirtualChannelOpenEx(
                IntPtr hServer,
                [MarshalAs(UnmanagedType.LPStr)] string pVirtualName,
                int flags);

            /// <summary>
            /// Reads data from a virtual channel.
            /// </summary>
            /// <param name="hChannelHandle">Handle to the virtual channel</param>
            /// <param name="TimeOut">Timeout in milliseconds (0 for immediate return)</param>
            /// <param name="Buffer">Buffer to receive data (PCHAR)</param>
            /// <param name="BufferSize">Size of the buffer (ULONG)</param>
            /// <param name="pBytesRead">Number of bytes actually read (PULONG)</param>
            /// <returns>true on success, false on failure</returns>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WTSVirtualChannelRead(
                IntPtr hChannelHandle,
                uint TimeOut,
                [Out] byte[] Buffer,
                uint BufferSize,
                ref uint pBytesRead);

            /// <summary>
            /// Writes data to a virtual channel.
            /// </summary>
            /// <param name="hChannelHandle">Handle to the virtual channel</param>
            /// <param name="Buffer">Buffer containing data to write (PCHAR)</param>
            /// <param name="Length">Length of data to write (ULONG)</param>
            /// <param name="pBytesWritten">Number of bytes actually written (PULONG)</param>
            /// <returns>true on success, false on failure</returns>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WTSVirtualChannelWrite(
                IntPtr hChannelHandle,
                [In] byte[] Buffer,
                uint Length,
                out uint pBytesWritten);

            /// <summary>
            /// Queries information about a virtual channel.
            /// </summary>
            /// <param name="hChannelHandle">Handle to the virtual channel</param>
            /// <param name="WtsVirtualClass">Type of information to query</param>
            /// <param name="ppBuffer">Pointer to receive the queried information</param>
            /// <param name="pBytesReturned">Number of bytes returned</param>
            /// <returns>true on success, false on failure</returns>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WTSVirtualChannelQuery(
                IntPtr hChannelHandle,
                WTS_VIRTUAL_CLASS WtsVirtualClass,
                out IntPtr ppBuffer,
                out uint pBytesReturned);

            public enum WTS_VIRTUAL_CLASS
            {
                /// <summary>This value is not currently supported.</summary>
                WTSVirtualClientData = 0,
            
                /// <summary>Indicates a request for the file handle of a virtual channel that can be used for asynchronous I/O.</summary>
                WTSVirtualFileHandle = 1
            }

            /// <summary>
            /// Closes a virtual channel handle.
            /// </summary>
            /// <param name="hChannelHandle">Handle to close</param>
            /// <returns>true on success, false on failure</returns>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WTSVirtualChannelClose(IntPtr hChannelHandle);

            /// <summary>
            /// Sets a render hint for a virtual channel to optimize rendering.
            /// </summary>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            public static extern int WTSSetRenderHint(
                ref ulong pRenderHintID,
                IntPtr hwndOwner,
                uint renderHintType,
                uint cbHintDataLength,
                IntPtr pHintData);

            // Render hint types (from HINTAPI.H)
            public const uint WTS_RENDER_HINT_CLEAR = 0;
            public const uint WTS_RENDER_HINT_VIDEO = 1;
            public const uint WTS_RENDER_HINT_MAPPEDWINDOW = 2;

            /// <summary>
            /// Render hint data structure for WTS_RENDER_HINT_VIDEO.
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            public struct WTS_RENDER_HINT_VIDEO_DATA
            {
                public ulong pMappingID;
            }

            // Session state constants
            public enum WTS_CONNECTSTATE_CLASS
            {
                WTSActive,              // User logged on to WinStation
                WTSConnected,           // WinStation connected to client
                WTSConnectQuery,        // In the process of connecting to client
                WTSShadow,              // Shadowing another WinStation
                WTSDisconnected,        // WinStation logged on without client
                WTSIdle,                // Waiting for client to connect
                WTSListen,              // WinStation is listening for connection
                WTSReset,               // WinStation is being reset
                WTSDown,                // WinStation is down due to error
                WTSInit,                // WinStation in initialization
            }

            public enum WTS_INFO_CLASS
            {
                WTSInitialProgram,
                WTSApplicationName,
                WTSWorkingDirectory,
                WTSOEMId,
                WTSSessionId,
                WTSUserName,
                WTSWinStationName,
                WTSDomainName,
                WTSConnectState,
                WTSClientBuildNumber,
                WTSClientName,
                WTSClientDirectory,
                WTSClientProductId,
                WTSClientHardwareId,
                WTSClientAddress,
                WTSClientDisplay,
                WTSClientProtocolType,
            }

            // Session notification constants
            public const int NOTIFY_FOR_THIS_SESSION = 0;
            public const int NOTIFY_FOR_ALL_SESSIONS = 1;

            // WM_WTSSESSION_CHANGE notification values
            public const int WM_WTSSESSION_CHANGE = 0x02B1;
            public const int WTS_CONSOLE_CONNECT = 0x1;
            public const int WTS_CONSOLE_DISCONNECT = 0x2;
            public const int WTS_REMOTE_CONNECT = 0x3;
            public const int WTS_REMOTE_DISCONNECT = 0x4;
            public const int WTS_SESSION_LOGON = 0x5;
            public const int WTS_SESSION_LOGOFF = 0x6;
            public const int WTS_SESSION_LOCK = 0x7;
            public const int WTS_SESSION_UNLOCK = 0x8;
            public const int WTS_SESSION_REMOTE_CONTROL = 0x9;

            /// <summary>
            /// Queries session information for a specific session.
            /// </summary>
            [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WTSQuerySessionInformationW(
                IntPtr hServer,
                int SessionId,
                WTS_INFO_CLASS WTSInfoClass,
                out IntPtr ppBuffer,
                out uint pBytesReturned);

            /// <summary>
            /// Frees memory allocated by WTS functions.
            /// </summary>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            public static extern void WTSFreeMemory(IntPtr pMemory);

            /// <summary>
            /// Registers a window to receive session change notifications.
            /// </summary>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WTSRegisterSessionNotificationEx(
                IntPtr hServer,
                IntPtr hWnd,
                int dwFlags);

            /// <summary>
            /// Unregisters a window from receiving session change notifications.
            /// </summary>
            [DllImport("wtsapi32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);
        }
    }
}