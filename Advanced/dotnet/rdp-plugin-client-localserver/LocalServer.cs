// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Rdp.Plugin.Client.Common;
namespace Rdp.Plugin.Client.LocalServer
{
    /// <summary>
    /// Minimal out-of-proc COM LocalServer helper.
    ///
    /// The key pattern for EXE COM servers:
    ///  1) CoInitializeEx (pick apartment model)
    ///  2) CoRegisterClassObject for each CLSID (often with REGCLS_SUSPENDED)
    ///  3) CoResumeClassObjects once, after all registrations are done
    ///  4) Pump/wait (keep process alive)
    ///  5) CoRevokeClassObject for each cookie
    ///  6) CoUninitialize
    ///
    /// Docs:
    /// - CoRegisterClassObject: https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
    /// - CoResumeClassObjects: https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
    /// - CoRevokeClassObject: https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-corevokeclassobject
    /// - IClassFactory: https://learn.microsoft.com/en-us/windows/win32/api/unknwn/nn-unknwn-iclassfactory
    /// </summary>
    public sealed class LocalServer : IDisposable
    {
        private readonly Action<string> _logger;
        private readonly List<int> _registrationCookies = new();

        private bool _comInitialized;

        public LocalServer(Action<string>? logger = null)
        {
            _logger = logger ?? Console.WriteLine;

            // Most DVC plugin local servers are fine as MTA.
            // If you need STA semantics, use COINIT_APARTMENTTHREADED instead.
            int hr = Ole32.CoInitializeEx(IntPtr.Zero, Ole32.COINIT_MULTITHREADED);
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            _comInitialized = true;
        }

        /// <summary>
        /// Registers a CLSID -> IClassFactory mapping with the COM runtime.
        ///
        /// Notes:
        /// - CLSCTX_LOCAL_SERVER means "activate via this EXE server". https://learn.microsoft.com/en-us/windows/win32/com/clsctx
        /// - REGCLS_MULTIPLEUSE allows multiple activations. https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
        /// - REGCLS_SUSPENDED defers SCM exposure until CoResumeClassObjects is called. https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
        /// </summary>
        public void RegisterClass<T>(Guid clsid) where T : class
        {
            _logger("Registering class object:");
            _logger($"  CLSID: {clsid:B}");
            _logger($"  Type : {typeof(T)}");

            int cookie;
            int hr = Ole32.CoRegisterClassObject(
                ref clsid,
                new BasicClassFactory<T>(),
                Ole32.CLSCTX_LOCAL_SERVER,
                Ole32.REGCLS_MULTIPLEUSE | Ole32.REGCLS_SUSPENDED,
                out cookie);

            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            _registrationCookies.Add(cookie);
            _logger($"  Cookie: {cookie}");

            // CoResumeClassObjects should be called once after registering all class objects.
            // For a single-class server it's fine to call it here, but if you register multiple classes,
            // you may prefer a separate "Resume()" method and call it once at the end. https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
            hr = Ole32.CoResumeClassObjects();
            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);
        }

        /// <summary>
        /// Keeps the server alive until Ctrl+C.
        /// For GUI servers, you'd typically run a message pump instead.
        /// </summary>
        public void Run()
        {
            using var shutdownEvent = new ManualResetEventSlim(false);

            Console.CancelKeyPress += (s, e) =>
            {
                // Prevent abrupt termination so Dispose() runs and revokes cookies cleanly.
                e.Cancel = true;
                shutdownEvent.Set();
            };

            shutdownEvent.Wait();
            _logger("Shutting down");
        }

        public void Dispose()
        {
            _logger("Revoking class object registrations:");
            foreach (int cookie in _registrationCookies)
            {
                _logger($"  Cookie: {cookie}");
                int hr = Ole32.CoRevokeClassObject(cookie);
                Debug.Assert(hr >= 0, $"CoRevokeClassObject failed (0x{hr:X8}). Cookie: {cookie}");
            }

            _registrationCookies.Clear();

            if (_comInitialized)
            {
                Ole32.CoUninitialize();
                _comInitialized = false;
            }
        }

        private static class Ole32
        {
            // Apartment init:
            // https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coinitializeex
            public const int COINIT_MULTITHREADED = 0x0;

            // CLSCTX enum: https://learn.microsoft.com/en-us/windows/win32/api/wtypesbase/ne-wtypesbase-clsctx
            public const int CLSCTX_LOCAL_SERVER = 0x4;

            // REGCLS enum: https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/ne-combaseapi-regcls
            public const int REGCLS_MULTIPLEUSE = 1;
            public const int REGCLS_SUSPENDED = 4;

            [DllImport(nameof(Ole32))]
            public static extern int CoInitializeEx(IntPtr pvReserved, int dwCoInit);

            [DllImport(nameof(Ole32))]
            public static extern void CoUninitialize();

            [DllImport(nameof(Ole32))]
            public static extern int CoRegisterClassObject(
                ref Guid guid,
                [MarshalAs(UnmanagedType.IUnknown)] object obj,
                int context,
                int flags,
                out int register);

            [DllImport(nameof(Ole32))]
            public static extern int CoResumeClassObjects();

            [DllImport(nameof(Ole32))]
            public static extern int CoRevokeClassObject(int register);
        }
    }
}
