// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// ServerDvcHost.cpp
//
// A small "server-side" helper app that runs *inside an RDP session* and talks to a
// Dynamic Virtual Channel (DVC) opened by the RDP client / RDP stack.
// =======================================================================================
// KEY API DOCS
// =======================================================================================
//
// Channel APIs:
// - WTSVirtualChannelOpenEx / Read / Write / Close:
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelopenex
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelread
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelwrite
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelclose
// - WTSVirtualChannelQuery (WTSVirtualFileHandle / WTSVirtualEventHandle):
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelquery
//
// Session APIs:
// - WTSQuerySessionInformation (WTSConnectState):
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsquerysessioninformationw
// - Session notifications:
//   https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsregistersessionnotificationex
//
// OVERLAPPED I/O:
// - ReadFile/WriteFile + GetOverlappedResult + CancelIoEx:
//   https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-readfile
//   https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-writefile
//   https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-getoverlappedresult
//   https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-cancelioex
//
// Window proc user-data (GWLP_USERDATA):
//   https://learn.microsoft.com/windows/win32/learnwin32/managing-application-state-
//   https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-setwindowlongptrw

#include <Windows.h>
#include <wtsapi32.h>
#include <pchannel.h>
#include <wtshintapi.h>
#include <thread>
#include <mutex>
#include <queue>

#include "../rdp-plugin-protocol/PingMessageHelper.h"


#pragma comment(lib, "wtsapi32.lib")
#pragma comment(lib, "user32.lib")

// -------------------------------------------------------------------------------------------------
// Constants / knobs
// -------------------------------------------------------------------------------------------------

static constexpr DWORD kReadTimeoutMs  = 10'000;
static constexpr DWORD kPingIntervalMs = 1'000;
static constexpr char  kChannelName[]  = "dvc::sample::advancedplugin";

// Lifecycle states (explicit state machine matching C# pattern)
enum class ServerState : int {
    Closed = 0,
    Opening = 1,
    Running = 2,
    Stopping = 3
};

// Write queue limits (prevent unbounded growth if client stops reading)
static constexpr size_t kMaxWriteQueueSize = 100;

// Private app message used to request a graceful shutdown from any thread.
static constexpr UINT WM_APP_REQUEST_EXIT = WM_APP + 42;

// Hotkey ID(s) for RegisterHotKey.
static constexpr int kHotKeyId_Esc = 1;

// -------------------------------------------------------------------------------------------------
// Tiny RAII helpers
// -------------------------------------------------------------------------------------------------

struct UniqueHandle {
    HANDLE h = nullptr;

    UniqueHandle() = default;
    explicit UniqueHandle(HANDLE x) : h(x) {}
    ~UniqueHandle() { reset(); }

    UniqueHandle(const UniqueHandle&) = delete;
    UniqueHandle& operator=(const UniqueHandle&) = delete;

    UniqueHandle(UniqueHandle&& o) noexcept : h(o.h) { o.h = nullptr; }
    UniqueHandle& operator=(UniqueHandle&& o) noexcept {
        if (this != &o) {
            reset();
            h = o.h;
            o.h = nullptr;
        }
        return *this;
    }

    void reset(HANDLE x = nullptr) {
        if (h && h != INVALID_HANDLE_VALUE) {
            CloseHandle(h); // https://learn.microsoft.com/windows/win32/api/handleapi/nf-handleapi-closehandle
        }
        h = x;
    }

    HANDLE get() const { return h; }
    explicit operator bool() const { return h && h != INVALID_HANDLE_VALUE; }
};

struct UniqueWtsMem {
    LPVOID p = nullptr;
    ~UniqueWtsMem() {
        if (p) {
            WTSFreeMemory(p); // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsfreememory
        }
    }
};

struct UniqueHwnd {
    HWND h = nullptr;
    ~UniqueHwnd() {
        if (h) {
            DestroyWindow(h); // https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-destroywindow
            h = nullptr;
        }
    }
};

// Simple logging (keep it boring, the RDP stack is exciting enough 🙂)
static void Log(const std::string& s) { std::cout << "[RdpPluginServer] " << s << "\n"; }

// 100ns ticks since Unix epoch, convenient for RTT math with your .proto.
static int64_t UtcTicks100ns() {
    using namespace std::chrono;
    const auto ns = duration_cast<nanoseconds>(system_clock::now().time_since_epoch()).count();
    return ns / 100;
}

// Safely parse the CHANNEL_PDU_HEADER from the front of a buffer.
static bool ParseChannelPduHeader(const uint8_t* buf, DWORD cb, uint32_t& outLen, uint32_t& outFlags) {
    if (!buf || cb < sizeof(CHANNEL_PDU_HEADER)) return false;
    std::memcpy(&outLen, buf + 0, sizeof(uint32_t));
    std::memcpy(&outFlags, buf + 4, sizeof(uint32_t));
    return true;
}

// Reassembles fragments using CHANNEL_FLAG_FIRST / CHANNEL_FLAG_LAST.
// Strict state validation matching C# implementation.
class DvcReassembler {
public:
    // Returns true if outMessage now contains a complete message.
    bool Push(const uint8_t* payload, DWORD cbPayload, uint32_t flags, std::vector<uint8_t>& outMessage) {
        // Strict FIRST/LAST validation matching C# state machine
        if (flags & CHANNEL_FLAG_FIRST) {
            if (!m_buf.empty()) {
                Log("CHANNEL_FLAG_FIRST with in-progress buffer, discarding " + std::to_string(m_buf.size()) + " bytes");
            }
            m_buf.clear();
            m_hasStarted = true;
        } else if (!m_hasStarted) {
            // Middle or LAST fragment without FIRST: discard
            Log("Fragment received without CHANNEL_FLAG_FIRST (flags=0x" + 
                std::to_string(flags) + "), discarding " + std::to_string(cbPayload) + " bytes");
            return false;
        }

        if (payload && cbPayload) {
            m_buf.insert(m_buf.end(), payload, payload + cbPayload);
        }

        if (flags & CHANNEL_FLAG_LAST) {
            if (!m_hasStarted) {
                Log("CHANNEL_FLAG_LAST without active buffer, discarding");
                Reset();
                return false;
            }
            outMessage = std::move(m_buf);
            m_buf.clear();
            m_hasStarted = false;
            return true;
        }
        return false;
    }

    void Reset() { 
        m_buf.clear();
        m_hasStarted = false;
    }

private:
    std::vector<uint8_t> m_buf;
    bool m_hasStarted = false;
};

// -------------------------------------------------------------------------------------------------
// Globals used for "request exit" from any thread
// -------------------------------------------------------------------------------------------------

static HWND         g_msgWnd   = nullptr;   // hidden message window (created by server)
static DWORD        g_msgTid   = 0;         // thread id that owns the message loop
static UniqueHandle g_exitEvent;            // also wakes MsgWaitForMultipleObjects

// Posts an exit request that is safe from *any* thread:
// - Signals an event (so MsgWaitForMultipleObjects wakes even if queue is empty)
// - Posts WM_APP_REQUEST_EXIT to the message window (so we can call PostQuitMessage on the right thread)
static void RequestExit() {
    if (g_exitEvent) SetEvent(g_exitEvent.get());

    if (g_msgWnd) {
        PostMessageW(g_msgWnd, WM_APP_REQUEST_EXIT, 0, 0);
    } else if (g_msgTid != 0) {
        // Fallback: if window isn't available but we know the UI thread, force WM_QUIT into its queue.
        PostThreadMessageW(g_msgTid, WM_QUIT, 0, 0);
    }
}

// -------------------------------------------------------------------------------------------------
// Main server
// -------------------------------------------------------------------------------------------------

class RdpPluginServer final {
public:
    explicit RdpPluginServer(bool useFileHandleMode) : m_useFileHandle(useFileHandleMode) {}

    int Run() {
        Log("Starting. PID=" + std::to_string(GetCurrentProcessId()));

        // Record the thread id that owns the message loop.
        // We use this as a fallback in RequestExit().
        g_msgTid = GetCurrentThreadId();

        if (!CreateMessageWindow()) {
            Log("Failed to create message window.");
            return 1;
        }

        // Check if we're already in a connected session and try to open channel.
        // If not connected, session notifications will trigger OpenChannel later.
        CheckAndOpenChannel();

        // Standard message pump - runs until exit is requested.
        MessageLoop();

        // MessageLoop exited: final shutdown.
        m_shouldExit.store(true);

        StopWorkers();
        CloseChannel();
        DestroyMessageWindow();

        Log("Exit.");
        return 0;
    }

private:
    // ---- Session / window plumbing --------------------------------------------------

    void CheckAndOpenChannel() {
        Log("Checking initial session state...");

        LPWSTR raw = nullptr;
        DWORD bytes = 0;

        // WTSQuerySessionInformation(WTSConnectState) returns WTS_CONNECTSTATE_CLASS
        // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsquerysessioninformationw
        if (!WTSQuerySessionInformationW(
                WTS_CURRENT_SERVER_HANDLE,
                WTS_CURRENT_SESSION,
                WTSConnectState,
                &raw,
                &bytes)) {
            Log("WTSQuerySessionInformationW failed: " + std::to_string(GetLastError()) +
                " - will wait for session notifications");
            return;
        }

        UniqueWtsMem mem{ raw };
        auto state = *reinterpret_cast<WTS_CONNECTSTATE_CLASS*>(raw);

        if (state == WTSActive || state == WTSConnected) {
            Log("Session is connected, opening channel...");
            m_sessionConnected.store(true);
            OpenChannel();
        } else {
            Log("Session not connected yet (state=" + std::to_string(state) +
                "), waiting for session notifications...");
        }
    }

    bool CreateMessageWindow() {
        // Hidden window to receive WM_WTSSESSION_CHANGE and WM_HOTKEY and WM_APP_REQUEST_EXIT.
        // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsregistersessionnotificationex
        WNDCLASSW wc{};
        wc.lpfnWndProc   = &RdpPluginServer::StaticWndProc;
        wc.lpszClassName = L"DvcServerClientWindow";

        if (!RegisterClassW(&wc)) {
            const DWORD e = GetLastError();
            if (e != ERROR_CLASS_ALREADY_EXISTS) {
                Log("RegisterClassW failed: " + std::to_string(e));
                return false;
            }
        }

        HWND h = CreateWindowExW(
            0, wc.lpszClassName, L"DVC Server (Hidden)",
            0, 0, 0, 0, 0,
            nullptr, nullptr, nullptr, nullptr);

        if (!h) {
            Log("CreateWindowExW failed: " + std::to_string(GetLastError()));
            return false;
        }

        // Store `this` so StaticWndProc can dispatch.
        // https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-setwindowlongptrw
        SetWindowLongPtrW(h, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));

        m_msgWnd.h = h;
        g_msgWnd = h;

        if (!WTSRegisterSessionNotificationEx(WTS_CURRENT_SERVER_HANDLE, m_msgWnd.h, NOTIFY_FOR_THIS_SESSION)) {
            Log("WTSRegisterSessionNotificationEx failed: " + std::to_string(GetLastError()));
            return false;
        }

        // Make Esc work *without* relying on console focus:
        // - RegisterHotKey delivers WM_HOTKEY to this window's message queue.
        // https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-registerhotkey
        if (!RegisterHotKey(m_msgWnd.h, kHotKeyId_Esc, 0, VK_ESCAPE)) {
            Log("RegisterHotKey(VK_ESCAPE) failed: " + std::to_string(GetLastError()) +
                " (Esc may not work, Ctrl+C still should if console is present)");
        }

        Log("Registered for session notifications + hotkeys.");
        return true;
    }

    void DestroyMessageWindow() {
        if (m_msgWnd.h) {
            // Unregister hotkey (best effort).
            UnregisterHotKey(m_msgWnd.h, kHotKeyId_Esc);

            WTSUnRegisterSessionNotificationEx(WTS_CURRENT_SERVER_HANDLE, m_msgWnd.h);
            SetWindowLongPtrW(m_msgWnd.h, GWLP_USERDATA, 0);

            g_msgWnd = nullptr;
        }
    }

    static LRESULT CALLBACK StaticWndProc(HWND hWnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        if (msg == WM_NCDESTROY) {
            SetWindowLongPtrW(hWnd, GWLP_USERDATA, 0);
        }

        auto* self = reinterpret_cast<RdpPluginServer*>(GetWindowLongPtrW(hWnd, GWLP_USERDATA));
        if (self) return self->WndProc(hWnd, msg, wParam, lParam);

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    LRESULT WndProc(HWND hWnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        switch (msg) {
            case WM_APP_REQUEST_EXIT:
                Log("Exit requested.");
                // WM_QUIT must be generated on the message-loop thread.
                // https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-postquitmessage
                PostQuitMessage(0);
                return 0;

            case WM_HOTKEY:
                if ((int)wParam == kHotKeyId_Esc) {
                    Log("Esc hotkey pressed, initiating shutdown...");
                    RequestExit(); // will post WM_APP_REQUEST_EXIT back here (idempotent)
                    return 0;
                }
                break;

            case WM_WTSSESSION_CHANGE: {
                const int eventType = static_cast<int>(wParam);
                const int sessionId = static_cast<int>(lParam);

                std::ostringstream oss;
                oss << "WM_WTSSESSION_CHANGE event=" << eventType << " sessionId=" << sessionId;
                Log(oss.str());

                switch (eventType) {
                    case WTS_REMOTE_CONNECT:
                    case WTS_SESSION_LOGON:
                        m_sessionConnected.store(true);
                        Log("Session connected: opening channel");
                        StopWorkers();
                        CloseChannel();
                        OpenChannel();
                        break;

                    case WTS_REMOTE_DISCONNECT:
                    case WTS_SESSION_LOGOFF:
                        if (m_sessionConnected.exchange(false)) {
                            Log("Session disconnected: closing channel");
                            StopWorkers();
                            CloseChannel();
                        }
                        break;
                }
                return 0;
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    void MessageLoop() {
        Log("Entering message loop (Ctrl+C or Esc to exit)...");

        // MsgWaitForMultipleObjects wakes on:
        // - g_exitEvent set by Ctrl+C handler (or other threads)
        // - queued messages (WTS session changes, hotkeys, exit requests)
        for (;;) {
            const HANDLE handles[] = { g_exitEvent.get() };
            DWORD r = MsgWaitForMultipleObjects(
                1,
                handles,
                FALSE,
                INFINITE,
                QS_ALLINPUT);

            if (r == WAIT_OBJECT_0) {
                Log("Exit event signaled.");
                // Ensure we actually terminate the message pump.
                PostQuitMessage(0);
            }

            // Process all pending messages (including WM_QUIT).
            MSG msg;
            while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
                if (msg.message == WM_QUIT) {
                    Log("WM_QUIT received.");
                    return;
                }
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        }
    }

    // ---- Channel open/close ---------------------------------------------------------

    void OpenChannel() {
        if (!m_sessionConnected.load()) {
            Log("Not opening channel: session not connected.");
            return;
        }

        m_state.store(ServerState::Opening);
        StopWorkers();
        CloseChannel();

        Log("[OPEN START] Opening DVC '" + std::string(kChannelName) + "' mode=" +
            (m_useFileHandle ? "filehandle" : "wts"));

        // Open the DVC for current session.
        // Returns NULL on failure (not INVALID_HANDLE_VALUE).
        // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelopenex
        HANDLE h = WTSVirtualChannelOpenEx(
            WTS_CURRENT_SESSION,
            const_cast<LPSTR>(kChannelName),
            WTS_CHANNEL_OPTION_DYNAMIC);

        if (!h) {
            DWORD e = GetLastError();
            Log("WTSVirtualChannelOpenEx failed: " + std::to_string(e) +
                " (will retry on session reconnect)");
            m_channel = INVALID_HANDLE_VALUE;
            return;
        }

        m_channel = h;

        if (m_useFileHandle) {
            PVOID buf = nullptr;
            DWORD cb = 0;

            // Query the underlying file handle used for I/O.
            // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelquery
            if (!WTSVirtualChannelQuery(m_channel, WTSVirtualFileHandle, &buf, &cb)) {
                Log("WTSVirtualChannelQuery(WTSVirtualFileHandle) failed: " +
                    std::to_string(GetLastError()));
                m_state.store(ServerState::Closed);
                CloseChannel();
                return;
            }

            UniqueWtsMem mem{ buf };
            if (cb != sizeof(HANDLE)) {
                Log("WTSVirtualChannelQuery unexpected size: " + std::to_string(cb));
                m_state.store(ServerState::Closed);
                CloseChannel();
                return;
            }

            m_file = *reinterpret_cast<HANDLE*>(buf);
            Log("[MODE] File-handle mode activated");

            // Manual-reset events used to wake waiting OVERLAPPED operations.
            m_readEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
            m_writeEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
            m_writeQueueEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
            if (!m_readEvent || !m_writeEvent || !m_writeQueueEvent) {
                Log("CreateEventW failed: " + std::to_string(GetLastError()));
                m_state.store(ServerState::Closed);
                CloseChannel();
                return;
            }
        } else {
            Log("[MODE] WTS API mode activated");
        }

        m_state.store(ServerState::Running);
        Log("[OPEN SUCCESS] Channel opened successfully");

        CreateOrUpdateRenderWindow();
        StartWorkers();
    }

    void CloseChannel() {
        m_state.store(ServerState::Stopping);
        ClearRenderHint();

        if (m_renderWnd.h) {
            SetWindowLongPtrW(m_renderWnd.h, GWLP_USERDATA, 0);
            DestroyWindow(m_renderWnd.h);
            m_renderWnd.h = nullptr;
        }

        // Clear write queue
        {
            std::lock_guard<std::mutex> lock(m_writeQueueMutex);
            while (!m_writeQueue.empty()) {
                m_writeQueue.pop();
            }
        }

        m_readEvent.reset();
        m_writeEvent.reset();
        m_writeQueueEvent.reset();

        if (m_channel != INVALID_HANDLE_VALUE) {
            // https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelclose
            WTSVirtualChannelClose(m_channel);
            m_channel = INVALID_HANDLE_VALUE;
            Log("[CHANNEL CLOSED] WTSVirtualChannelClose completed");
        }

        m_file = INVALID_HANDLE_VALUE;
        m_reassembler.Reset();
        m_state.store(ServerState::Closed);
    }

    // ---- Render window + render hint ------------------------------------------------

    void CreateOrUpdateRenderWindow() {
        if (m_renderWnd.h) {
            UpdateRenderHintFromClientRect();
            return;
        }

        WNDCLASSW wc{};
        wc.lpfnWndProc   = &RdpPluginServer::StaticRenderWndProc;
        wc.lpszClassName = L"DvcRenderWindow";

        if (!RegisterClassW(&wc)) {
            const DWORD e = GetLastError();
            if (e != ERROR_CLASS_ALREADY_EXISTS) {
                Log("RegisterClassW(render) failed: " + std::to_string(e));
                return;
            }
        }

        const int screenW = GetSystemMetrics(SM_CXSCREEN);
        const int screenH = GetSystemMetrics(SM_CYSCREEN);

        const int winW = static_cast<int>(screenW * 0.8);
        const int winH = static_cast<int>(screenH * 0.8);
        const int x = (screenW - winW) / 2;
        const int y = (screenH - winH) / 2;

        HWND h = CreateWindowExW(
            0, wc.lpszClassName, L"DVC Render (Esc exits)",
            WS_OVERLAPPEDWINDOW | WS_VISIBLE,
            x, y, winW, winH,
            nullptr, nullptr, nullptr, nullptr);

        if (!h) {
            Log("CreateWindowExW(render) failed: " + std::to_string(GetLastError()));
            return;
        }

        SetWindowLongPtrW(h, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));
        m_renderWnd.h = h;

        GetClientRect(m_renderWnd.h, &m_renderClientRect);
        UpdateRenderHintFromClientRect();
    }

    static LRESULT CALLBACK StaticRenderWndProc(HWND hWnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        if (msg == WM_NCDESTROY) {
            SetWindowLongPtrW(hWnd, GWLP_USERDATA, 0);
        }

        auto* self = reinterpret_cast<RdpPluginServer*>(GetWindowLongPtrW(hWnd, GWLP_USERDATA));
        if (self) return self->RenderWndProc(hWnd, msg, wParam, lParam);

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    LRESULT RenderWndProc(HWND hWnd, UINT msg, WPARAM wParam, LPARAM lParam) {
        switch (msg) {
            case WM_KEYDOWN:
                if (wParam == VK_ESCAPE) {
                    Log("Esc pressed in render window, exiting...");
                    RequestExit();
                    return 0;
                }
                break;

            case WM_CLOSE:
                Log("Render window closed, exiting...");
                RequestExit();
                return 0;

            case WM_SIZE:
                if (GetClientRect(hWnd, &m_renderClientRect)) {
                    UpdateRenderHintFromClientRect();
                    InvalidateRect(hWnd, nullptr, TRUE);
                }
                return 0;

            case WM_PAINT:
                PaintPlaceholder(hWnd);
                return 0;

            case WM_DESTROY:
                m_renderWnd.h = nullptr;
                // If channel is still active, recreate the window (optional behavior).
                if (m_channel != INVALID_HANDLE_VALUE && m_sessionConnected.load() && !m_shouldExit.load()) {
                    Log("Render window destroyed while channel active; recreating.");
                    CreateOrUpdateRenderWindow();
                }
                return 0;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    void PaintPlaceholder(HWND hWnd) {
        PAINTSTRUCT ps{};
        HDC hdc = BeginPaint(hWnd, &ps);

        RECT client{};
        GetClientRect(hWnd, &client);

        FillRect(hdc, &client, (HBRUSH)GetStockObject(WHITE_BRUSH));
        SetBkMode(hdc, TRANSPARENT);

        // Light gray "REMOTE" tiling on white.
        SetTextColor(hdc, RGB(192, 192, 192));
        const wchar_t* remoteText = L"REMOTE";
        SIZE remoteSize{};
        GetTextExtentPoint32W(hdc, remoteText, (int)wcslen(remoteText), &remoteSize);

        for (int y = 0; y < client.bottom; y += remoteSize.cy + 6) {
            for (int x = 0; x < client.right; x += remoteSize.cx + 12) {
                TextOutW(hdc, x, y, remoteText, (int)wcslen(remoteText));
            }
        }

        // Center black rect: 80% of client.
        const int cw = client.right - client.left;
        const int ch = client.bottom - client.top;

        RECT black{};
        black.left   = (cw - (int)(cw * 0.8)) / 2;
        black.top    = (ch - (int)(ch * 0.8)) / 2;
        black.right  = black.left + (int)(cw * 0.8);
        black.bottom = black.top  + (int)(ch * 0.8);

        FillRect(hdc, &black, (HBRUSH)GetStockObject(BLACK_BRUSH));

        // Gray "PLACEHOLDER" tiling inside black rect.
        SetTextColor(hdc, RGB(128, 128, 128));
        const wchar_t* ph = L"PLACEHOLDER";
        SIZE phSize{};
        GetTextExtentPoint32W(hdc, ph, (int)wcslen(ph), &phSize);

        for (int y = black.top; y < black.bottom; y += phSize.cy + 6) {
            for (int x = black.left; x < black.right; x += phSize.cx + 12) {
                TextOutW(hdc, x, y, ph, (int)wcslen(ph));
            }
        }

        EndPaint(hWnd, &ps);
    }

    void UpdateRenderHintFromClientRect() {
        if (!m_renderWnd.h) return;

        // Hint rect: 80% of client, centered.
        RECT r = m_renderClientRect;
        const int w = r.right - r.left;
        const int h = r.bottom - r.top;

        RECT hint{};
        hint.left   = (w - (int)(w * 0.8)) / 2;
        hint.top    = (h - (int)(h * 0.8)) / 2;
        hint.right  = hint.left + (int)(w * 0.8);
        hint.bottom = hint.top  + (int)(h * 0.8);

        std::lock_guard<std::mutex> lock(m_renderHintLock);

        // Keep exactly one active hint id to avoid unbounded growth / leaks.
        ClearRenderHint_NoLock();

        UINT64 newId = 0;
        const int hr = WTSSetRenderHint(
            &newId,
            m_renderWnd.h,
            RENDER_HINT_MAPPEDWINDOW,
            sizeof(RECT),
            reinterpret_cast<BYTE*>(&hint));

        if (hr == 0) {
            m_renderHintId = newId;
            std::ostringstream oss;
            oss << "WTSSetRenderHint OK. id=0x" << std::hex << newId;
            Log(oss.str());
        } else {
            std::ostringstream oss;
            oss << "WTSSetRenderHint FAILED. hr=0x" << std::hex << hr;
            Log(oss.str());
        }
    }

    void ClearRenderHint() {
        std::lock_guard<std::mutex> lock(m_renderHintLock);
        ClearRenderHint_NoLock();
    }

    void ClearRenderHint_NoLock() {
        if (m_renderHintId != 0 && m_renderWnd.h) {
            UINT64 id = m_renderHintId;
            WTSSetRenderHint(&id, m_renderWnd.h, RENDER_HINT_CLEAR, 0, nullptr);
            m_renderHintId = 0;
        }
    }

    // ---- Worker threads -------------------------------------------------------------

    void StartWorkers() {
        // m_shouldExit is ONLY for final process shutdown.
        // Worker threads exit when:
        //  - m_shouldExit becomes true (final shutdown), OR
        //  - channel / file handle becomes invalid, OR
        //  - I/O fails and session disconnect closes channel.
        if (m_useFileHandle) {
            Log("[WORKERS START] Starting file-handle read/write threads");
            m_readThread  = std::thread(&RdpPluginServer::FileHandleReadLoop, this);
            m_writeThread = std::thread(&RdpPluginServer::FileHandleWriteLoop, this);
        } else {
            Log("[WORKERS START] Starting WTS ping thread");
            m_pingThread = std::thread(&RdpPluginServer::PingLoop, this);
        }
    }

    void StopWorkers() {
        // Idempotent stop matching C# cancellation-token pattern
        ServerState expected = ServerState::Running;
        if (!m_state.compare_exchange_strong(expected, ServerState::Stopping)) {
            // Already stopping or not running
            if (expected == ServerState::Stopping) {
                Log("[WORKERS STOP] Already stopping (idempotent)");
            }
            // Still join threads if they exist
        } else {
            Log("[WORKERS STOP] Initiating worker shutdown");
        }

        // Do NOT set m_shouldExit here (that would break reconnection behavior).
        // Instead:
        //  - Cancel I/O (file-handle mode)
        //  - Signal events to wake waiters
        //  - Join if running
        if (m_useFileHandle && m_file != INVALID_HANDLE_VALUE) {
            // https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-cancelioex
            CancelIoEx(m_file, nullptr);
        }

        if (m_readEvent)  SetEvent(m_readEvent.get());
        if (m_writeEvent) SetEvent(m_writeEvent.get());
        if (m_writeQueueEvent) SetEvent(m_writeQueueEvent.get());

        JoinIfJoinable(m_pingThread,  "ping");
        JoinIfJoinable(m_readThread,  "read");
        JoinIfJoinable(m_writeThread, "write");

        Log("[WORKERS STOP] All workers stopped");
    }

    static void JoinIfJoinable(std::thread& t, const char* name) {
        if (t.joinable()) {
            t.join();
            Log("[THREAD EXIT] " + std::string(name) + " thread joined");
        }
    }

    void PingLoop() {
        while (!m_shouldExit.load()) {
            if (m_channel == INVALID_HANDLE_VALUE) {
                // Channel closed due to disconnect or teardown.
                break;
            }

            if (m_sessionConnected.load()) {
                SendAndReceivePing_WtsApi();
            }
            Sleep(kPingIntervalMs);
        }
    }

    void SendAndReceivePing_WtsApi() {
        const char testData[] = "Hello from C++ DVC Server!";
        std::vector<uint8_t> payload(testData, testData + std::strlen(testData));

        const uint32_t seq = NextSequence();
        const int64_t ticks = UtcTicks100ns();
        const UINT64 hintId = CurrentRenderHintId();

        auto msg = PingMessageHelper::CreatePingMessage(
            seq, ticks, (int)payload.size(),
            hintId, RENDER_HINT_MAPPEDWINDOW);

        msg->set_payload(std::string(reinterpret_cast<const char*>(payload.data()), payload.size()));
        std::vector<uint8_t> framed = PingMessageHelper::SerializeWithFraming(*msg);
        if (framed.empty()) return;

        {
            // Many samples treat WTSVirtualChannelRead/Write as not thread-safe.
            std::lock_guard<std::mutex> lock(m_wtsApiLock);

            DWORD written = 0;
            if (!WTSVirtualChannelWrite(m_channel, (PCHAR)framed.data(), (ULONG)framed.size(), &written)) {
                Log("WTSVirtualChannelWrite failed: " + std::to_string(GetLastError()));
                return;
            }
        }

        // Read PDUs until we have a complete message (handles fragmentation via reassembler).
        for (;;) {
            uint8_t buf[4096];
            DWORD cb = 0;

            {
                std::lock_guard<std::mutex> lock(m_wtsApiLock);

                if (!WTSVirtualChannelRead(m_channel, kReadTimeoutMs, (PCHAR)buf, sizeof(buf), &cb)) {
                    Log("WTSVirtualChannelRead failed: " + std::to_string(GetLastError()));
                    return;
                }
            }

            if (cb == 0) return;

            uint32_t len = 0, flags = 0;
            if (!ParseChannelPduHeader(buf, cb, len, flags)) return;

            const uint8_t* frag  = buf + sizeof(CHANNEL_PDU_HEADER);
            const DWORD    cbFrag = cb - sizeof(CHANNEL_PDU_HEADER);

            std::vector<uint8_t> full;
            if (m_reassembler.Push(frag, cbFrag, flags, full)) {
                HandleReceivedPayload(full.data(), (DWORD)full.size());
                break;
            }
        }
    }

    void FileHandleReadLoop() {
        Log("[READ LOOP] File-handle read loop started");

        while (!m_shouldExit.load()) {
            if (m_file == INVALID_HANDLE_VALUE) break;

            m_reassembler.Reset();

            for (;;) {
                uint8_t buf[4096];
                DWORD cb = 0;

                ResetEvent(m_readEvent.get());

                OVERLAPPED ov{};
                ov.hEvent = m_readEvent.get();

                // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-readfile
                BOOL ok = ReadFile(m_file, buf, (DWORD)sizeof(buf), &cb, &ov);
                if (!ok) {
                    const DWORD e = GetLastError();
                    if (e == ERROR_IO_PENDING) {
                        WaitForSingleObject(m_readEvent.get(), INFINITE);

                        // https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-getoverlappedresult
                        if (!GetOverlappedResult(m_file, &ov, &cb, FALSE)) {
                            const DWORD overlappedError = GetLastError();
                            
                            // Classify errors matching C# behavior
                            if (m_shouldExit.load() || overlappedError == ERROR_OPERATION_ABORTED) {
                                Log("Read cancelled (shutdown)");
                            } else if (overlappedError == ERROR_BROKEN_PIPE || 
                                       overlappedError == ERROR_PIPE_NOT_CONNECTED ||
                                       overlappedError == ERROR_NO_DATA) {
                                Log("Channel closed (broken pipe/disconnect), triggering reconnect");
                            } else {
                                Log("GetOverlappedResult(read) failed: " + std::to_string(overlappedError));
                            }
                            break;
                        }
                    } else if (m_shouldExit.load()) {
                        Log("Read loop exit (shutdown requested)");
                        break;
                    } else {
                        // Classify synchronous errors
                        if (e == ERROR_BROKEN_PIPE || e == ERROR_PIPE_NOT_CONNECTED || e == ERROR_NO_DATA) {
                            Log("ReadFile failed: broken pipe/disconnect (" + std::to_string(e) + "), triggering reconnect");
                        } else {
                            Log("ReadFile failed: " + std::to_string(e));
                        }
                        break;
                    }
                }

                if (cb == 0) {
                    Log("Channel closed (read 0).");
                    break;
                }

                uint32_t len = 0, flags = 0;
                if (!ParseChannelPduHeader(buf, cb, len, flags)) break;

                const uint8_t* frag  = buf + sizeof(CHANNEL_PDU_HEADER);
                const DWORD    cbFrag = cb - sizeof(CHANNEL_PDU_HEADER);

                std::vector<uint8_t> full;
                if (m_reassembler.Push(frag, cbFrag, flags, full)) {
                    HandleReceivedPayload(full.data(), (DWORD)full.size());
                    break;
                }
            }

            // No automatic reopen here: session notifications / outer logic own that policy.
            break;
        }

        Log("[READ LOOP] File-handle read loop exiting");
    }

    void FileHandleWriteLoop() {
        while (!m_shouldExit.load()) {
            if (m_file == INVALID_HANDLE_VALUE) break;

            const uint32_t seq   = NextSequence();
            const int64_t  ticks = UtcTicks100ns();
            const UINT64   hintId = CurrentRenderHintId();

            auto msg = PingMessageHelper::CreatePingMessage(
                seq, ticks, PingMessageHelper::DEFAULT_PAYLOAD_SIZE,
                hintId, (hintId != 0) ? RENDER_HINT_MAPPEDWINDOW : RENDER_HINT_CLEAR);

            std::vector<uint8_t> framed = PingMessageHelper::SerializeWithFraming(*msg);
            if (framed.empty()) {
                Sleep(kPingIntervalMs);
                continue;
            }

            DWORD written = 0;

            ResetEvent(m_writeEvent.get());

            OVERLAPPED ov{};
            ov.hEvent = m_writeEvent.get();

            // https://learn.microsoft.com/windows/win32/api/fileapi/nf-fileapi-writefile
            BOOL ok = WriteFile(m_file, framed.data(), (DWORD)framed.size(), &written, &ov);
            if (!ok) {
                const DWORD e = GetLastError();
                if (e == ERROR_IO_PENDING) {
                    WaitForSingleObject(m_writeEvent.get(), INFINITE);
                    if (!GetOverlappedResult(m_file, &ov, &written, FALSE)) {
                        Log("GetOverlappedResult(write) failed: " + std::to_string(GetLastError()));
                    }
                } else if (!m_shouldExit.load()) {
                    Log("WriteFile failed: " + std::to_string(e));
                }
            }

            Sleep(kPingIntervalMs);
        }
    }

    void HandleReceivedPayload(const uint8_t* payload, DWORD cbPayload) {
        if (!payload || cbPayload == 0) return;

        // Match C# bytesConsumed loop: consume multiple frames if present in one buffer
        size_t offset = 0;
        size_t frameCount = 0;

        while (offset < cbPayload) {
            std::unique_ptr<rdp::plugin::protocol::PingMessage> msg;
            size_t bytesConsumed = 0;

            // TryParseFramed with bytesConsumed (matching C# PingProtocolHandler.ProcessMessage)
            const uint8_t* frameStart = payload + offset;
            const size_t remaining = cbPayload - offset;

            if (!PingMessageHelper::TryParseFramed(frameStart, remaining, msg, bytesConsumed)) {
                if (remaining >= PingMessageHelper::FRAME_HEADER_SIZE) {
                    Log("TryParseFramed failed with " + std::to_string(remaining) + " bytes remaining");
                }
                break; // Partial frame or invalid data
            }

            if (bytesConsumed == 0) {
                Log("TryParseFramed returned 0 bytesConsumed, breaking to prevent infinite loop");
                break;
            }

            frameCount++;

            // Process message
            const int64_t now = UtcTicks100ns();
            const double rttMs = double(now - msg->utc_ticks()) / 10000.0;

            std::ostringstream oss;
            oss << "Ping#" << msg->sequence_number()
                << " payload=" << msg->payload().size()
                << " rttMs=" << rttMs
                << " hintId=0x" << std::hex << msg->render_hint_id() << std::dec
                << " hintType=" << msg->render_hint_type();
            Log(oss.str());

            offset += bytesConsumed;
        }

        // Match C# warning: log if not all bytes consumed
        if (offset != cbPayload) {
            std::ostringstream oss;
            oss << "WARNING: Received " << cbPayload << " bytes but consumed " << offset
                << " (remaining=" << (cbPayload - offset) << ", frames=" << frameCount << ")";
            Log(oss.str());
        }
    }

    uint32_t NextSequence() {
        std::lock_guard<std::mutex> lock(m_seqLock);
        return ++m_seq;
    }

    UINT64 CurrentRenderHintId() {
        std::lock_guard<std::mutex> lock(m_renderHintLock);
        return m_renderHintId;
    }

private:
    // Channel state
    HANDLE m_channel = INVALID_HANDLE_VALUE; // Owned by WTS; close with WTSVirtualChannelClose
    HANDLE m_file    = INVALID_HANDLE_VALUE; // Valid only while channel open (file-handle mode)

    // Lifecycle state machine (matching C# pattern)
    std::atomic<ServerState> m_state{ ServerState::Closed };

    // Thread control
    bool m_useFileHandle = false;
    std::atomic<bool> m_shouldExit{ false };        // FINAL process exit only
    std::atomic<bool> m_sessionConnected{ false };

    // Write queue (bounded to prevent runaway growth)
    std::queue<std::vector<uint8_t>> m_writeQueue;
    std::mutex m_writeQueueMutex;
    UniqueHandle m_writeQueueEvent;

    std::thread m_pingThread;
    std::thread m_readThread;
    std::thread m_writeThread;

    // Synchronization
    std::mutex m_wtsApiLock;
    std::mutex m_seqLock;
    uint32_t m_seq = 0;

    DvcReassembler m_reassembler;

    // Events for overlapped mode
    UniqueHandle m_readEvent;
    UniqueHandle m_writeEvent;

    // Windows
    UniqueHwnd m_msgWnd;
    UniqueHwnd m_renderWnd;
    RECT m_renderClientRect{};

    // Render hint bookkeeping
    std::mutex m_renderHintLock;
    UINT64 m_renderHintId = 0;
};

// -------------------------------------------------------------------------------------------------
// Console handling (Ctrl+C)
// -------------------------------------------------------------------------------------------------

static BOOL WINAPI ConsoleCtrlHandler(DWORD dwCtrlType) {
    std::ostringstream oss;
    oss << "ConsoleCtrlHandler event type: " << dwCtrlType;
    Log(oss.str());

    switch (dwCtrlType) {
        case CTRL_C_EVENT:
        case CTRL_BREAK_EVENT:
            Log("Ctrl+C / Break received, initiating shutdown...");
            RequestExit();
            return TRUE;

        case CTRL_CLOSE_EVENT:
        case CTRL_LOGOFF_EVENT:
        case CTRL_SHUTDOWN_EVENT:
            // Often you want to keep running for reconnect; you asked specifically to quit on Ctrl+C/Esc.
            // Returning TRUE prevents default termination.
            Log("Console close/logoff/shutdown event received; ignoring for reconnect behavior.");
            return TRUE;

        default:
            return FALSE;
    }
}

static void EnsureConsole() {
    if (GetConsoleWindow()) return;

    // Attach to parent's console if launched from cmd/pwsh.
    if (AttachConsole(ATTACH_PARENT_PROCESS)) return;

    // Otherwise create one so Ctrl+C exists.
    if (!AllocConsole()) return;

    FILE* f = nullptr;
    freopen_s(&f, "CONOUT$", "w", stdout);
    freopen_s(&f, "CONOUT$", "w", stderr);
    freopen_s(&f, "CONIN$",  "r", stdin);
}

// -------------------------------------------------------------------------------------------------
// main
// -------------------------------------------------------------------------------------------------

int main(int argc, char* argv[]) {
    bool useFileHandle = false;

    for (int i = 1; i < argc; ++i) {
        if (_stricmp(argv[i], "/filehandle") == 0 || _stricmp(argv[i], "-filehandle") == 0 ||
            _stricmp(argv[i], "/f") == 0 || _stricmp(argv[i], "-f") == 0) {
            useFileHandle = true;
            std::cout << "[Program] File-handle mode enabled\n";
        } else if (_stricmp(argv[i], "/?") == 0 || _stricmp(argv[i], "-?") == 0 ||
                   _stricmp(argv[i], "/help") == 0 || _stricmp(argv[i], "-help") == 0 ||
                   _stricmp(argv[i], "/h") == 0 || _stricmp(argv[i], "-h") == 0) {
            std::cout << "Usage: rdp-plugin-server [/filehandle]\n";
            std::cout << "  /filehandle, /f  Use file handle mode instead of WTS API mode\n";
            return 0;
        }
    }

    // Make Ctrl+C possible even when launched from Explorer (no inherited console).
    EnsureConsole();

    // Create exit event used to wake MsgWaitForMultipleObjects.
    g_exitEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
    if (!g_exitEvent) {
        std::cerr << "Failed to create exit event: " << GetLastError() << "\n";
        return 1;
    }

    // Install console control handler (Ctrl+C).
    SetConsoleCtrlHandler(ConsoleCtrlHandler, TRUE);

    RdpPluginServer server(useFileHandle);
    const int result = server.Run();

    // Cleanup
    SetConsoleCtrlHandler(ConsoleCtrlHandler, FALSE);
    g_exitEvent.reset();

    return result;
}
