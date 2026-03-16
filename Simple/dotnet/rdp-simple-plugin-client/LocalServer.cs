// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Rdp.Simple.Plugin.Client;

/// <summary>
/// COM LocalServer helper for Simple plugin.
/// </summary>
internal sealed class LocalServer : IDisposable
{
    private readonly List<int> _registrationCookies = new();
    private bool _comInitialized;

    public LocalServer()
    {
        // Initialize COM in MTA mode (required for DVC plugins)
        int hr = NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.COINIT_MULTITHREADED);
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);

        _comInitialized = true;
        Log("COM initialized (MTA)");
    }

    /// <summary>
    /// Registers a CLSID -> IClassFactory mapping with the COM runtime.
    /// </summary>
    public void RegisterClass<T>(Guid clsid) where T : class, new()
    {
        Log($"Registering class object:");
        Log($"  CLSID: {clsid:B}");
        Log($"  Type : {typeof(T)}");

        int hr = NativeMethods.CoRegisterClassObject(
            ref clsid,
            new SimpleClassFactory<T>(),
            NativeMethods.CLSCTX_LOCAL_SERVER,
            NativeMethods.REGCLS_MULTIPLEUSE | NativeMethods.REGCLS_SUSPENDED,
            out int cookie);

        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);

        _registrationCookies.Add(cookie);
        Log($"  Cookie: {cookie}");

        // Resume class objects to allow activation
        hr = NativeMethods.CoResumeClassObjects();
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr);

        Log("Class object registered and resumed");
    }

    /// <summary>
    /// Runs the LocalServer until Ctrl+C is pressed.
    /// </summary>
    public void Run()
    {
        Log("LocalServer running (Ctrl+C to exit)...");

        using var shutdownEvent = new ManualResetEventSlim(false);

        Console.CancelKeyPress += (s, e) =>
        {
            e.Cancel = true;
            shutdownEvent.Set();
            Log("Shutdown requested");
        };

        shutdownEvent.Wait();
        Log("Shutting down");
    }

    public void Dispose()
    {
        Log("Revoking class object registrations:");
        foreach (int cookie in _registrationCookies)
        {
            Log($"  Cookie: {cookie}");
            NativeMethods.CoRevokeClassObject(cookie);
        }
        _registrationCookies.Clear();

        if (_comInitialized)
        {
            NativeMethods.CoUninitialize();
            _comInitialized = false;
            Log("COM uninitialized");
        }
    }

    private static void Log(string message)
    {
        Console.WriteLine($"[LocalServer] {message}");
    }
}
