// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

#pragma once
#include <windows.h>
#include <atomic>

/// <summary>
/// Tracks server lifetime via lock counts for LocalServer or InprocServer.
///
/// Why lock-count-only:
/// - COM doesn't give you deterministic object destruction callbacks
/// - You can't reliably decrement "active object count" from Release()
///   unless you intercept every COM object's final Release
/// - LockServer is the only COM mechanism you control both sides of
///
/// Pattern:
/// - IClassFactory::LockServer(TRUE) -> AddLock()
/// - IClassFactory::LockServer(FALSE) -> ReleaseLock()
/// - LocalServer main loop: periodically check CanShutdown() and exit when true + idle
/// - InprocServer: DllCanUnloadNow() returns S_OK when CanShutdown() is true
///
/// Docs:
/// - IClassFactory::LockServer:
///   https://learn.microsoft.com/windows/win32/api/unknwn/nf-unknwn-iclassfactory-lockserver
/// - DllCanUnloadNow:
///   https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-dllcanunloadnow
/// </summary>
class ServerLifetime
{
public:
    ServerLifetime() = default;
    ~ServerLifetime() = default;

    // Non-copyable, non-movable
    ServerLifetime(const ServerLifetime&) = delete;
    ServerLifetime& operator=(const ServerLifetime&) = delete;

    /// <summary>
    /// Increment the lock count (called from IClassFactory::LockServer(TRUE)).
    /// Uses InterlockedIncrement for thread-safe atomic increment.
    /// Docs: https://learn.microsoft.com/windows/win32/api/winnt/nf-winnt-interlockedincrement
    /// </summary>
    void AddLock() noexcept
    {
        InterlockedIncrement(&m_lockCount);
    }

    /// <summary>
    /// Decrement the lock count (called from IClassFactory::LockServer(FALSE)).
    /// Uses InterlockedDecrement for thread-safe atomic decrement.
    /// Defensively clamps at 0 to prevent underflow from unbalanced calls.
    /// Docs: https://learn.microsoft.com/windows/win32/api/winnt/nf-winnt-interlockeddecrement
    /// </summary>
    void ReleaseLock() noexcept
    {
        // Defensive: prevent underflow from unbalanced LockServer calls
        LONG oldValue = m_lockCount;
        if (oldValue > 0)
        {
            InterlockedDecrement(&m_lockCount);
        }
    }

    /// <summary>
    /// Returns true when the server has no outstanding locks and may shut down.
    /// 
    /// LocalServer usage:
    /// - Check periodically in main loop
    /// - When true AND no active work, revoke class objects and exit
    ///
    /// InprocServer usage:
    /// - DllCanUnloadNow() returns S_OK when CanShutdown() is true
    /// </summary>
    bool CanShutdown() const noexcept
    {
        return m_lockCount == 0;
    }

    /// <summary>
    /// Get current lock count (for diagnostics/logging).
    /// </summary>
    long GetLockCount() const noexcept
    {
        return m_lockCount;
    }

private:
    // Use volatile LONG for Interlocked* APIs.
    // Modern alternative: std::atomic<long>, but Interlocked* is canonical for COM servers.
    volatile LONG m_lockCount{ 0 };
};
