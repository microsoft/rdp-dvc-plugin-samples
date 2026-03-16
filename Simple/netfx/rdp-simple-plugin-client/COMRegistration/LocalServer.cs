// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Collections.Generic;
using System.Diagnostics;

namespace COMRegistration
{
    /// <summary>
    /// Minimal helper for hosting an out-of-proc COM LocalServer (EXE) and registering
    /// one or more CLSIDs via CoRegisterClassObject.
    ///
    /// Big picture:
    /// - COM clients activate CLSIDs. For a LocalServer, COM launches your EXE and asks it
    ///   for an IClassFactory for each CLSID you register.
    /// - You must keep the process alive (typically by running a message loop).
    /// - On shutdown, revoke registrations to be polite and avoid dangling class objects.
    ///
    /// Key docs:
    /// - Out-of-proc (LocalServer) COM servers overview:
    ///   https://learn.microsoft.com/en-us/windows/win32/com/out-of-process-servers
    /// - CoRegisterClassObject:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
    /// - CoResumeClassObjects:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
    /// - CoRevokeClassObject:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-corevokeclassobject
    /// - REGCLS flags:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/ne-combaseapi-regcls
    /// - CLSCTX flags:
    ///   https://learn.microsoft.com/en-us/windows/win32/api/wtypesbase/ne-wtypesbase-clsctx
    ///
    /// Important nuance for real COM servers:
    /// - A robust LocalServer normally runs a Windows message loop (GetMessage/DispatchMessage)
    ///   so COM can deliver calls on apartments/threads as needed.
    /// - This sample "Run()" uses a ManualResetEventSlim to keep the process alive, which
    ///   is acceptable for console demos, but for COM-heavy scenarios you typically want a
    ///   true message loop (see note near Run()).
    /// </summary>
    public sealed class LocalServer : IDisposable
    {
        private readonly Action<string> _logger;

        // CoRegisterClassObject returns an opaque "registration cookie" for each CLSID.
        // You must keep these cookies to revoke registrations later via CoRevokeClassObject.
        private readonly List<int> registrationCookies = new List<int>();

        public LocalServer(Action<string> logger = null)
        {
            _logger = logger ?? Console.WriteLine;
        }

        /// <summary>
        /// Registers a CLSID and associates it with a managed IClassFactory implementation.
        ///
        /// How COM uses this:
        /// - A COM client requests activation of `clsid`.
        /// - COM launches your EXE (LocalServer) if it's not running.
        /// - COM calls into your registered class factory to create the object and
        ///   returns the requested interface pointer to the client.
        ///
        /// The factory used here is SimpleClassFactory&lt;T&gt; which:
        /// - constructs T via `new T()`
        /// - returns the requested interface pointer (riid) from the object
        ///
        /// Docs:
        /// - CoRegisterClassObject:
        ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
        /// </summary>
        public void RegisterClass<T>(Guid clsid) where T : new()
        {
            _logger("Registering class object:");
            _logger($"CLSID: {clsid:B}");
            _logger($"Type: {typeof(T)}");

            // Flags:
            // - REGCLS_MULTIPLEUSE: COM can hand out multiple activations from the same server
            //   (i.e., CreateInstance can be called multiple times). This is the common choice.
            // - REGCLS_SUSPENDED: register the class objects in a suspended state, then call
            //   CoResumeClassObjects() once registration is complete.
            //
            // Why use REGCLS_SUSPENDED?
            // - It avoids clients activating a partially-initialized server if you plan to
            //   register multiple CLSIDs before the server is "ready".
            //
            // Docs:
            // - REGCLS enum: https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/ne-combaseapi-regcls
            int flags = Ole32.REGCLS_MULTIPLEUSE | Ole32.REGCLS_SUSPENDED;

            // Context:
            // - CLSCTX_LOCAL_SERVER means out-of-proc COM server (EXE).
            //
            // Docs:
            // - CLSCTX: https://learn.microsoft.com/en-us/windows/win32/api/wtypesbase/ne-wtypesbase-clsctx
            int context = Ole32.CLSCTX_LOCAL_SERVER;

            int cookie;
            int hr = Ole32.CoRegisterClassObject(
                ref clsid,
                new SimpleClassFactory<T>(),                // object implementing IClassFactory
                context,
                flags,
                out cookie);

            // COM convention:
            // - HRESULT < 0 indicates failure (FAILED(hr)).
            // Docs: HRESULT basics: https://learn.microsoft.com/en-us/windows/win32/seccrypto/common-hresult-values
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            registrationCookies.Add(cookie);
            _logger($"Cookie: {cookie}");

            // CoResumeClassObjects ends the suspended-registration phase and makes all
            // registered class objects available for activation.
            //
            // If you registered multiple CLSIDs with REGCLS_SUSPENDED, it is typical
            // to call CoResumeClassObjects *once* after all registrations are complete.
            //
            // Docs:
            // - CoResumeClassObjects:
            //   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
            hr = Ole32.CoResumeClassObjects();
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }
        }

        /// <summary>
        /// Keeps the LocalServer process alive until shutdown.
        ///
        /// IMPORTANT:
        /// - COM LocalServers traditionally run a Windows message loop, not just a wait.
        ///   That pattern looks like:
        ///     while (GetMessage(...)) { TranslateMessage; DispatchMessage; }
        ///   Docs (message loop): https://learn.microsoft.com/en-us/windows/win32/winmsg/about-messages-and-message-queues
        ///
        /// For a console-based sample, waiting on a shutdown event is OK if:
        /// - your COM objects don't rely on a message pump for marshaling callbacks, and
        /// - you use the MTA (or keep your COM interactions simple).
        ///
        /// If you want the most canonical LocalServer sample for RDP DVC scenarios,
        /// consider replacing this with an actual message loop and posting WM_QUIT on Ctrl+C.
        /// Docs (PostQuitMessage): https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-postquitmessage
        /// </summary>
        public void Run()
        {
            // Wait for Ctrl+C
            using var shutdownEvent = new ManualResetEventSlim(false);

            // Console.CancelKeyPress is raised when the user hits Ctrl+C in the console.
            // We set e.Cancel = true to prevent the process from being terminated abruptly.
            // Then signal our shutdown event to exit cleanly.
            //
            // Docs:
            // - Console.CancelKeyPress: https://learn.microsoft.com/en-us/dotnet/api/system.console.cancelkeypress
            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                shutdownEvent.Set();
            };

            shutdownEvent.Wait();
            _logger("Shutting down");
        }

        /// <summary>
        /// Revokes all class registrations.
        ///
        /// Why:
        /// - It tells COM this server is no longer providing the registered CLSIDs.
        /// - It prevents stale class objects from being used after shutdown.
        ///
        /// Docs:
        /// - CoRevokeClassObject:
        ///   https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-corevokeclassobject
        /// </summary>
        public void Dispose()
        {
            _logger("Revoking class object registrations:");
            foreach (int cookie in registrationCookies)
            {
                _logger($"Cookie: {cookie}");
                int hr = Ole32.CoRevokeClassObject(cookie);

                // Debug.Assert is fine for sample diagnostics; for production, handle failure.
                Debug.Assert(hr >= 0, $"CoRevokeClassObject failed (0x{hr:x8}). Cookie: {cookie}");
            }
        }

        /// <summary>
        /// P/Invoke declarations for COM base APIs in ole32.dll.
        /// </summary>
        private static class Ole32
        {
            // CLSCTX_LOCAL_SERVER:
            // Activates an out-of-proc server (EXE).
            //
            // Docs:
            // - CLSCTX enum: https://learn.microsoft.com/en-us/windows/win32/api/wtypesbase/ne-wtypesbase-clsctx
            public const int CLSCTX_LOCAL_SERVER = 0x4;

            // REGCLS_MULTIPLEUSE:
            // The class object stays registered until explicitly revoked; COM may
            // call the class factory multiple times for multiple activations.
            //
            // REGCLS_SUSPENDED:
            // Register in suspended state; call CoResumeClassObjects() to publish them.
            //
            // Docs:
            // - REGCLS enum: https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/ne-combaseapi-regcls
            public const int REGCLS_MULTIPLEUSE = 1;
            public const int REGCLS_SUSPENDED = 4;

            // CoRegisterClassObject:
            // Registers a class factory for a CLSID in this process.
            //
            // Signature notes:
            // - The second parameter is an IUnknown (class factory object). We pass a managed
            //   object that implements IClassFactory; .NET exposes it as a COM callable wrapper.
            //
            // Docs:
            // - https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coregisterclassobject
            [DllImport("Ole32.dll")]
            public static extern int CoRegisterClassObject(
                ref Guid guid,
                [MarshalAs(UnmanagedType.IUnknown)] object obj,
                int context,
                int flags,
                out int register);

            // CoResumeClassObjects:
            // Publishes any registrations made with REGCLS_SUSPENDED.
            //
            // Docs:
            // - https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-coresumeclassobjects
            [DllImport("Ole32.dll")]
            public static extern int CoResumeClassObjects();

            // CoRevokeClassObject:
            // Revokes a class object registration by cookie.
            //
            // Docs:
            // - https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-corevokeclassobject
            [DllImport("Ole32.dll")]
            public static extern int CoRevokeClassObject(int register);
        }
    }
}
