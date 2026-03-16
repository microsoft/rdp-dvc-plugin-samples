// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// server_addon.cpp - Node.js addon for RDP DVC Server

#include <napi.h>
#include "simple_server.h"
#include <memory>
#include <mutex>
#include <queue>

namespace {

using namespace rdp::dvc::server;

// Thread-safe log queue for async communication to JS
struct ServerContext {
    std::unique_ptr<SimpleServer> server;
    Napi::ThreadSafeFunction tsfLog;
    Napi::ThreadSafeFunction tsfMessage;
    std::atomic<bool> destroyed{false};
};

static std::unique_ptr<ServerContext> g_ctx;
static std::mutex g_mutex;

// Callback invoked on the JavaScript thread for logging
void LogToJs(const std::string& msg) {
    std::lock_guard<std::mutex> lock(g_mutex);
    if (!g_ctx || g_ctx->destroyed.load()) return;

    auto callback = [msg](Napi::Env env, Napi::Function jsCallback) {
        jsCallback.Call({Napi::String::New(env, msg)});
    };

    g_ctx->tsfLog.NonBlockingCall(callback);
}

// Callback invoked on the JavaScript thread for message events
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

// start(options: { useFileHandle?: boolean, onLog: (msg: string) => void, onMessage: (msg) => void })
Napi::Value Start(const Napi::CallbackInfo& info) {
    Napi::Env env = info.Env();

    if (info.Length() < 1 || !info[0].IsObject()) {
        Napi::TypeError::New(env, "Expected options object").ThrowAsJavaScriptException();
        return env.Undefined();
    }

    Napi::Object opts = info[0].As<Napi::Object>();

    bool useFileHandle = false;
    if (opts.Has("useFileHandle")) {
        useFileHandle = opts.Get("useFileHandle").ToBoolean();
    }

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
        if (g_ctx && !g_ctx->destroyed.load()) {
            Napi::Error::New(env, "Server already running").ThrowAsJavaScriptException();
            return env.Undefined();
        }

        g_ctx = std::make_unique<ServerContext>();
        g_ctx->server = std::make_unique<SimpleServer>();

        // Create thread-safe functions
        g_ctx->tsfLog = Napi::ThreadSafeFunction::New(
            env,
            opts.Get("onLog").As<Napi::Function>(),
            "ServerLog",
            0, // unlimited queue
            1  // single thread
        );

        g_ctx->tsfMessage = Napi::ThreadSafeFunction::New(
            env,
            opts.Get("onMessage").As<Napi::Function>(),
            "ServerMessage",
            0,
            1
        );

        g_ctx->server->SetLogCallback(LogToJs);
        g_ctx->server->SetMessageCallback(MessageToJs);
        g_ctx->server->SetUseFileHandle(useFileHandle);

        if (!g_ctx->server->Start()) {
            g_ctx->tsfLog.Release();
            g_ctx->tsfMessage.Release();
            g_ctx.reset();
            Napi::Error::New(env, "Failed to start server").ThrowAsJavaScriptException();
            return env.Undefined();
        }
    }

    return Napi::Boolean::New(env, true);
}

// stop()
Napi::Value Stop(const Napi::CallbackInfo& info) {
    Napi::Env env = info.Env();

    // Extract what we need under the lock, then release lock before stopping
    // to avoid deadlock with callbacks trying to acquire the same lock
    SimpleServer* serverToStop = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_mutex);
        if (!g_ctx || g_ctx->destroyed.load()) {
            return Napi::Boolean::New(env, false);
        }

        g_ctx->destroyed.store(true);
        serverToStop = g_ctx->server.get();
    }

    // Stop the server without holding the lock
    // This allows any pending callbacks to complete
    if (serverToStop) {
        serverToStop->Stop();
    }

    // Now clean up under the lock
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
    bool running = g_ctx && !g_ctx->destroyed.load() && 
                   g_ctx->server && g_ctx->server->IsRunning();
    return Napi::Boolean::New(env, running);
}

Napi::Object Init(Napi::Env env, Napi::Object exports) {
    exports.Set("start", Napi::Function::New(env, Start));
    exports.Set("stop", Napi::Function::New(env, Stop));
    exports.Set("isRunning", Napi::Function::New(env, IsRunning));
    return exports;
}

NODE_API_MODULE(rdp_dvc_server, Init)

} // namespace
