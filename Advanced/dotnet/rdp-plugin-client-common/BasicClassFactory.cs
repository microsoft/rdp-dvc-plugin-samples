// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace Rdp.Plugin.Client.Common
{
    /// <summary>
    /// Managed definition of COM IClassFactory (IUnknown-based).
    ///
    /// Docs:
    /// - IClassFactory: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nn-unknwn-iclassfactory
    /// - IClassFactory::CreateInstance: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nf-unknwn-iclassfactory-createinstance
    /// </summary>
    [ComImport]
    [ComVisible(false)]
    [Guid("00000001-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [SupportedOSPlatform("windows")]
    public interface IClassFactory
    {
        [PreserveSig]
        int CreateInstance(
            [MarshalAs(UnmanagedType.Interface)] object? pUnkOuter,
            ref Guid riid,
            out IntPtr ppvObject);

        [PreserveSig]
        int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
    }

    /// <summary>
    /// Minimal generic class factory for out-of-proc COM LocalServer activation.
    ///
    /// Typical usage: CoRegisterClassObject(CLSID, new BasicClassFactory&lt;T&gt;(), ...).
    /// </summary>
    [ComVisible(true)]
    [SupportedOSPlatform("windows")]
    public sealed class BasicClassFactory<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
        T> : IClassFactory where T : class
    {
        private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");

        private const int S_OK = 0;
        private const int E_NOINTERFACE = unchecked((int)0x80004002);
        private const int E_FAIL = unchecked((int)0x80004005);
        private const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);

        private readonly Func<T> _create;

        /// <summary>
        /// Create factory with custom instance factory (DI-friendly, testable).
        /// </summary>
        public BasicClassFactory(Func<T> create)
            => _create = create ?? throw new ArgumentNullException(nameof(create));

        /// <summary>
        /// Create factory using default constructor (backward compatibility).
        /// </summary>
        public BasicClassFactory() : this(static () => Activator.CreateInstance<T>()!)
        {
        }

        public int CreateInstance(
            [MarshalAs(UnmanagedType.Interface)] object? pUnkOuter,
            ref Guid riid,
            out IntPtr ppvObject)
        {
            ppvObject = IntPtr.Zero;

            // Recommended default for most LocalServers: do not support aggregation.
            if (pUnkOuter is not null)
                return CLASS_E_NOAGGREGATION;

            // Defensive: reject empty IID
            if (riid == Guid.Empty)
                return E_NOINTERFACE;

            object instance;
            try
            {
                instance = _create();
            }
            catch (COMException comEx)
            {
                // Preserve COM HRESULT directly
                return comEx.HResult;
            }
            catch (Exception ex)
            {
                // Map managed exceptions to HRESULT
                return Marshal.GetHRForException(ex);
            }

            IntPtr unk = Marshal.GetIUnknownForObject(instance);
            try
            {
                if (riid == IID_IUnknown)
                {
                    ppvObject = unk;
                    unk = IntPtr.Zero; // transfer ownership to caller
                    return S_OK;
                }

                // Canonical COM behavior: QI on IUnknown
                return Marshal.QueryInterface(unk, ref riid, out ppvObject);
            }
            finally
            {
                if (unk != IntPtr.Zero)
                    Marshal.Release(unk);
            }
        }

        /// <summary>
        /// Lock/unlock server to prevent shutdown while clients hold references.
        /// </summary>
        public int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock)
        {
            if (fLock) ServerLifetime.AddLock();
            else ServerLifetime.ReleaseLock();
            return S_OK;
        }
    }

    /// <summary>
    /// Tracks LocalServer lifetime via explicit locks.
    /// Prevents premature server shutdown while clients hold references.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class ServerLifetime
    {
        private static int _lockCount;

        public static void AddLock() => Interlocked.Increment(ref _lockCount);

        public static void ReleaseLock()
        {
            var v = Interlocked.Decrement(ref _lockCount);
            if (v < 0)
                Interlocked.Exchange(ref _lockCount, 0);
        }

        /// <summary>
        /// Check if server can shutdown. Server main loop should periodically check this and exit when true.
        /// </summary>
        public static bool CanShutdown() => Volatile.Read(ref _lockCount) == 0;

        public static int GetLockCount() => Volatile.Read(ref _lockCount);
    }
}
