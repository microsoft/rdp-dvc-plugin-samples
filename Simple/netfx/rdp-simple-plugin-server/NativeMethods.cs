// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;

namespace Rdp.Simple.Plugin.Server
{
    /// <summary>
    /// Native method declarations for WTS API and Win32.
    /// Simplified version for Simple plugin.
    /// </summary>
    internal static class NativeMethods
    {
        #region WTS API

        public static readonly IntPtr WTS_CURRENT_SERVER_HANDLE = IntPtr.Zero;
        public const uint WTS_CURRENT_SESSION = 0xFFFFFFFF;

        public const uint WTS_CHANNEL_OPTION_DYNAMIC = 0x00000001;
        public const uint WTS_CHANNEL_OPTION_DYNAMIC_PRI_HIGH = 0x00000004;

        public const uint CHANNEL_FLAG_FIRST = 0x01;
        public const uint CHANNEL_FLAG_LAST = 0x02;

        public enum WTS_VIRTUAL_CLASS
        {
            WTSVirtualClientData = 0,
            WTSVirtualFileHandle = 1
        }

        [DllImport("Wtsapi32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        public static extern IntPtr WTSVirtualChannelOpenEx(
            uint SessionId,
            [MarshalAs(UnmanagedType.LPStr)] string pVirtualName,
            uint flags);

        [DllImport("Wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSVirtualChannelClose(IntPtr hChannelHandle);

        [DllImport("Wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSVirtualChannelRead(
            IntPtr hChannelHandle,
            uint TimeOut,
            byte[] Buffer,
            uint BufferSize,
            ref uint pBytesRead);

        [DllImport("Wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSVirtualChannelWrite(
            IntPtr hChannelHandle,
            byte[] Buffer,
            uint Length,
            out uint pBytesWritten);

        [DllImport("Wtsapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WTSVirtualChannelQuery(
            IntPtr hChannelHandle,
            WTS_VIRTUAL_CLASS WtsVirtualClass,
            out IntPtr ppBuffer,
            out uint pBytesReturned);

        [DllImport("Wtsapi32.dll", SetLastError = true)]
        public static extern void WTSFreeMemory(IntPtr pMemory);

        #endregion

        #region Kernel32

        public const int ERROR_IO_PENDING = 997;
        public const int ERROR_BROKEN_PIPE = 109;
        public const int ERROR_PIPE_NOT_CONNECTED = 233;
        public const int ERROR_OPERATION_ABORTED = 995;
        public const int ERROR_INVALID_HANDLE = 6;

        [DllImport("Kernel32.dll", SetLastError = true)]
        public static extern IntPtr CreateEvent(
            IntPtr lpEventAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
            [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
            string lpName);

        [DllImport("Kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetEvent(IntPtr hEvent);

        [DllImport("Kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ResetEvent(IntPtr hEvent);

        [DllImport("Kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("Kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("Kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool ReadFile(
            IntPtr hFile,
            byte[] lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            ref OVERLAPPED lpOverlapped);

        [DllImport("Kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool WriteFile(
            IntPtr hFile,
            byte[] lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            ref OVERLAPPED lpOverlapped);

        [DllImport("Kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetOverlappedResult(
            IntPtr hFile,
            ref OVERLAPPED lpOverlapped,
            out uint lpNumberOfBytesTransferred,
            [MarshalAs(UnmanagedType.Bool)] bool bWait);

        [DllImport("Kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CancelIoEx(IntPtr hFile, IntPtr lpOverlapped);

        public const uint WAIT_OBJECT_0 = 0;
        public const uint WAIT_TIMEOUT = 258;
        public const uint WAIT_FAILED = 0xFFFFFFFF;
        public const uint INFINITE = 0xFFFFFFFF;

        [StructLayout(LayoutKind.Sequential)]
        public struct OVERLAPPED
        {
            public UIntPtr Internal;
            public UIntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Checks if the error code indicates the channel was closed.
        /// </summary>
        public static bool IsChannelClosedError(int error)
        {
            return error == ERROR_BROKEN_PIPE ||
                   error == ERROR_PIPE_NOT_CONNECTED ||
                   error == ERROR_OPERATION_ABORTED ||
                   error == ERROR_INVALID_HANDLE;
        }

        #endregion
    }
}
