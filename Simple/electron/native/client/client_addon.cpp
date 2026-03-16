// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// client_addon.cpp - Node.js addon for RDP DVC Client

#include <napi.h>
#include "rdp_plugin.h"
#include <thread>
#include <mutex>
#include <atomic>

namespace {

using namespace rdp::dvc::client;

struct ClientContext {
    Napi::ThreadSafeFunction tsfLog;
    Napi::ThreadSafeFunction tsfMessage;
    std::thread comThread;
    std::atomic<bool> running{false};
    std::atomic<bool> destroyed{false};
};

static std::unique_ptr<ClientContext> g_ctx;
static std::mutex g_mutex;

void LogToJs(const std::string& msg) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!g_ctx || g_ctx->destroyed.load()) return;

    auto callback = [msg](Napi::Env env, Napi::Function jsCallback) {
        jsCallback.Call({Napi::String::New(env, msg)});
    };

    g_ctx->tsfLog.NonBlockingCall(callback);
}

void MessageToJs(uint32_t seq, int64_t ticks, size_t payloadSize) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!g_ctx || g_ctx->destroyed.load()) return;

    auto callback = [seq, ticks, payloadSize](Napi::Env env, Napi::Function jsCallback) {
        Napi::Object obj = Napi::Object::New(env);
        obj.Set("sequence", Napi::Number::New(env, seq));
        obj.Set("ticks", Napi::BigInt::New(env, static_cast<int64_t>(ticks)));
        obj.Set("payloadSize", Napi::Number::New(env, static_cast<double>(payloadSize)));
        jsCallback.Call({obj});
    };

    g_ctx->tsfMessage.NonBlockingCall(callback);
}

void ComThreadMain() {
    HRESULT hr = RegisterLocalServer();
    if (FAILED(hr)) {
        LogToJs("Failed to register COM LocalServer: " + std::to_string(hr));
        return;
    }

    LogToJs("COM LocalServer registered. PID=" + std::to_string(GetCurrentProcessId()));

    // Set up callbacks on the global plugin instance when created
    // The plugin is created by COM when the RDP client activates it
    
    RunMessageLoop();

    LogToJs("COM LocalServer thread exiting without unregister (kept for reuse)");
}

// start(options: { onLog: (msg: string) => void, onMessage: (msg) => void })
Napi::Value Start(const Napi::CallbackInfo& info) {
    Napi::Env env = info.Env();

    if (info.Length() < 1 || !info[0].IsObject()) {
        Napi::TypeError::New(env, "Expected options object").ThrowAsJavaScriptException();
        return env.Undefined();
    }

    Napi::Object opts = info[0].As<Napi::Object>();

    if (!opts.Has("onLog") || !opts.Get("onLog").IsFunction()) {
        Napi::TypeError::New(env, "onLog callback required").ThrowAsJavaScriptException();
        return env.Undefined();
    }
    if (!opts.Has("onMessage") || !opts.Get("onMessage").IsFunction()) {
        Napi::TypeError::New(env, "onMessage callback required").ThrowAsJavaScriptException();
        return env.Undefined();
    }

    {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (g_ctx && g_ctx->running.load()) {
            Napi::Error::New(env, "Client already running").ThrowAsJavaScriptException();
            return env.Undefined();
        }

        g_ctx = std::make_unique<ClientContext>();

        g_ctx->tsfLog = Napi::ThreadSafeFunction::New(
            env,
            opts.Get("onLog").As<Napi::Function>(),
            "ClientLog",
            0, 1
        );

        g_ctx->tsfMessage = Napi::ThreadSafeFunction::New(
            env,
            opts.Get("onMessage").As<Napi::Function>(),
            "ClientMessage",
            0, 1
        );

        g_ctx->running.store(true);
        g_ctx->comThread = std::thread(ComThreadMain);
    }

    // Continuously (lightly) poll for new plugin instances so we re-wire callbacks after the RDP client reconnects.
    std::thread([](){
        rdp::dvc::client::RdpPlugin* lastSeen = nullptr;
        while (true) {
            {
                std::lock_guard<std::mutex> lock(g_mutex);
                if (!g_ctx || g_ctx->destroyed.load()) {
                    break;
                }
            }

            if (g_plugin && g_plugin != lastSeen) {
                g_plugin->SetLogCallback(LogToJs);
                g_plugin->SetMessageCallback(MessageToJs);
                lastSeen = g_plugin;
            }

            Sleep(100);
        }
    }).detach();

    return Napi::Boolean::New(env, true);
}

// stop()
Napi::Value Stop(const Napi::CallbackInfo& info) {
    Napi::Env env = info.Env();

    std::thread threadToJoin;
    
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (!g_ctx || !g_ctx->running.load()) {
            return Napi::Boolean::New(env, false);
        }

        g_ctx->destroyed.store(true);
        g_ctx->running.store(false);
        ReleaseServerProcessHold();
        
        // Move thread out so we can join without holding the lock
        threadToJoin = std::move(g_ctx->comThread);
    }

    // Request shutdown and join OUTSIDE the lock to avoid deadlock
    // (LogToJs in ComThreadMain needs g_mutex)
    RequestShutdown();

    if (threadToJoin.joinable()) {
        threadToJoin.join();
    }

    {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (g_ctx) {
            g_ctx->tsfLog.Release();
            g_ctx->tsfMessage.Release();
            g_ctx.reset();
        }
    }

    return Napi::Boolean::New(env, true);
}

// isRunning() -> boolean
Napi::Value IsRunning(const Napi::CallbackInfo& info) {
    Napi::Env env = info.Env();

    std::lock_guard<std::mutex> lock(g_mutex);
    bool running = g_ctx && g_ctx->running.load();
    return Napi::Boolean::New(env, running);
}

// getClsid() -> string (for registry registration)
Napi::Value GetClsid(const Napi::CallbackInfo& info) {
    Napi::Env env = info.Env();
    // Same CLSID as C++ sample
    return Napi::String::New(env, "{D9B80669-C06A-4BD1-9CB1-3B7168C9E3A3}");
}

Napi::Object Init(Napi::Env env, Napi::Object exports) {
    exports.Set("start", Napi::Function::New(env, Start));
    exports.Set("stop", Napi::Function::New(env, Stop));
    exports.Set("isRunning", Napi::Function::New(env, IsRunning));
    exports.Set("getClsid", Napi::Function::New(env, GetClsid));
    return exports;
}

NODE_API_MODULE(rdp_dvc_client, Init)

} // namespace
