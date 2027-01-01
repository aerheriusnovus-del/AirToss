#include "equalizer_dsp.h"
#include <windows.h>
#include <audioclient.h>
#include <audioclientactivationparams.h>
#include <avrt.h>
#include <mmdeviceapi.h>
#include <wrl.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cstring>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>

using namespace Microsoft::WRL;

static void check(HRESULT hr) {
    if (FAILED(hr)) throw hr;
}

struct ComInit {
    bool uninit = false;
    explicit ComInit(DWORD model = COINIT_MULTITHREADED) {
        HRESULT hr = CoInitializeEx(nullptr, model);
        if (hr == S_OK || hr == S_FALSE) uninit = true;
        else if (hr != RPC_E_CHANGED_MODE) check(hr);
    }
    ~ComInit() { if (uninit) CoUninitialize(); }
};

struct Event {
    HANDLE handle = nullptr;
    explicit Event(bool manual) {
        handle = CreateEventW(nullptr, manual ? TRUE : FALSE, FALSE, nullptr);
        if (!handle) throw HRESULT_FROM_WIN32(GetLastError());
    }
    ~Event() { if (handle) CloseHandle(handle); }
    Event(const Event&) = delete;
    Event& operator=(const Event&) = delete;
};

struct ClientStopGuard {
    IAudioClient* client = nullptr;
    ~ClientStopGuard() { if (client) client->Stop(); }
};

struct CaptureBufferGuard {
    IAudioCaptureClient* client = nullptr;
    UINT32 frames = 0;
    ~CaptureBufferGuard() { if (client) client->ReleaseBuffer(frames); }
    HRESULT release() {
        HRESULT hr = client->ReleaseBuffer(frames);
        client = nullptr;
        return hr;
    }
};

struct RenderBufferGuard {
    IAudioRenderClient* client = nullptr;
    UINT32 frames = 0;
    ~RenderBufferGuard() {
        if (client) client->ReleaseBuffer(frames, AUDCLNT_BUFFERFLAGS_SILENT);
    }
    HRESULT release(DWORD flags) {
        HRESULT hr = client->ReleaseBuffer(frames, flags);
        client = nullptr;
        return hr;
    }
};


struct MmcssGuard {
    HANDLE handle = nullptr;
    MmcssGuard() {
        DWORD taskIndex = 0;
        handle = AvSetMmThreadCharacteristicsW(L"Pro Audio", &taskIndex);
    }
    ~MmcssGuard() { if (handle) AvRevertMmThreadCharacteristics(handle); }
};

struct Activate final : RuntimeClass<RuntimeClassFlags<ClassicCom>, IActivateAudioInterfaceCompletionHandler, FtmBase> {
    Event done{false};
    ComPtr<IAudioClient> client;
    HRESULT result = E_PENDING;

    STDMETHOD(ActivateCompleted)(IActivateAudioInterfaceAsyncOperation* op) override {
        ComPtr<IUnknown> obj;
        HRESULT activation = E_FAIL;
        result = op->GetActivateResult(&activation, &obj);
        if (SUCCEEDED(result)) result = activation;
        if (SUCCEEDED(result)) result = obj.As(&client);
        SetEvent(done.handle);
        return S_OK;
    }
};

struct WorkerState {
    Event stop{true};
    Event ready{true};
    Event exited{true};
    std::atomic<HRESULT> status{E_PENDING};
    std::atomic<unsigned int> exit_code{0};
    std::atomic<bool> stop_requested{false};
    std::atomic<bool> stopping{false};
    std::mutex gains_mutex;
    std::array<double, 11> gains{};
    std::atomic<bool> changed{true};
    std::mutex thread_mutex;
    std::thread worker;

    void update(const double* values) {
        if (!values) return;
        std::lock_guard<std::mutex> lock(gains_mutex);
        std::copy_n(values, 11, gains.begin());
        changed.store(true, std::memory_order_release);
    }

    void request_stop() noexcept {
        stop_requested.store(true, std::memory_order_release);
        SetEvent(stop.handle);
    }

    void finish_thread(unsigned int wait_ms) noexcept {
        std::lock_guard<std::mutex> lock(thread_mutex);
        if (!worker.joinable()) return;
        if (worker.get_id() == std::this_thread::get_id()) {
            worker.detach();
            return;
        }
        if (WaitForSingleObject(exited.handle, wait_ms) == WAIT_OBJECT_0 ||
            WaitForSingleObject(exited.handle, 0) == WAIT_OBJECT_0) {
            worker.join();
        } else {
            worker.detach();
        }
    }

    ~WorkerState() {
        request_stop();
        finish_thread(0);
    }
};

static void run_stream(WorkerState& state, DWORD pid, const std::wstring& dest, unsigned int sample_rate, bool& started) {
    MmcssGuard mmc;
    AUDIOCLIENT_ACTIVATION_PARAMS params{};
    params.ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK;
    params.ProcessLoopbackParams.TargetProcessId = pid;
    params.ProcessLoopbackParams.ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE;

    PROPVARIANT prop{};
    prop.vt = VT_BLOB;
    prop.blob.cbSize = sizeof(params);
    prop.blob.pBlobData = reinterpret_cast<BYTE*>(&params);

    auto cb = Make<Activate>();
    ComPtr<IActivateAudioInterfaceAsyncOperation> op;
    check(ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, __uuidof(IAudioClient), &prop, cb.Get(), &op));

    HANDLE initWait[] = { state.stop.handle, cb->done.handle };
    DWORD initReason = WaitForMultipleObjects(2, initWait, FALSE, 5000);
    if (initReason == WAIT_OBJECT_0) return;
    if (initReason != WAIT_OBJECT_0 + 1) throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    check(cb->result);

    ComPtr<IMMDeviceEnumerator> devices;
    check(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&devices)));
    if (state.stop_requested.load(std::memory_order_acquire)) return;
    ComPtr<IMMDevice> dev;
    check(devices->GetDevice(dest.c_str(), &dev));
    ComPtr<IAudioClient> render;
    check(dev->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, reinterpret_cast<void**>(render.GetAddressOf())));

    WAVEFORMATEX fmt{};
    fmt.wFormatTag = WAVE_FORMAT_IEEE_FLOAT;
    fmt.nChannels = 2;
    fmt.nSamplesPerSec = sample_rate;
    fmt.nAvgBytesPerSec = sample_rate * 8u;
    fmt.nBlockAlign = 8;
    fmt.wBitsPerSample = 32;

    const DWORD streamFlags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM;
    check(cb->client->Initialize(AUDCLNT_SHAREMODE_SHARED, streamFlags | AUDCLNT_STREAMFLAGS_LOOPBACK, 0, 0, &fmt, nullptr));
    check(render->Initialize(AUDCLNT_SHAREMODE_SHARED, streamFlags, 300000, 0, &fmt, nullptr));

    Event capEvent(false), outEvent(false);
    check(cb->client->SetEventHandle(capEvent.handle));
    check(render->SetEventHandle(outEvent.handle));

    ComPtr<IAudioCaptureClient> cap;
    ComPtr<IAudioRenderClient> out;
    check(cb->client->GetService(IID_PPV_ARGS(&cap)));
    check(render->GetService(IID_PPV_ARGS(&out)));

    UINT32 maxFrames = 0;
    check(render->GetBufferSize(&maxFrames));
    UINT32 minTarget = std::min<UINT32>(maxFrames, std::max<UINT32>(256u, sample_rate / 100u));
    UINT32 maxTarget = std::min<UINT32>(maxFrames, std::max(minTarget, static_cast<UINT32>(720u * sample_rate / 48000u)));
    UINT32 renderTarget = std::clamp<UINT32>(maxFrames / 2, minTarget, maxTarget);

    BYTE* lead = nullptr;
    check(out->GetBuffer(renderTarget, &lead));
    RenderBufferGuard leadGuard{out.Get(), renderTarget};
    std::memset(lead, 0, static_cast<size_t>(renderTarget) * 8);
    check(leadGuard.release(AUDCLNT_BUFFERFLAGS_SILENT));

    check(cb->client->Start());
    ClientStopGuard captureStop{cb->client.Get()};
    check(render->Start());
    ClientStopGuard renderStop{render.Get()};

    started = true;
    state.status.store(S_OK, std::memory_order_release);
    SetEvent(state.ready.handle);

    airtoss::Equalizer eq;
    eq.set_sample_rate(static_cast<double>(sample_rate));
    airtoss::DriftBuffer drift;
    HANDLE waits[] = { state.stop.handle, capEvent.handle, outEvent.handle };

    for (;;) {
        DWORD reason = WaitForMultipleObjects(3, waits, FALSE, 2000);
        if (reason == WAIT_OBJECT_0) break;
        if (reason == WAIT_FAILED) throw HRESULT_FROM_WIN32(GetLastError());

        if (state.changed.exchange(false)) {
            std::array<double, 11> snapshot;
            {
                std::lock_guard<std::mutex> lock(state.gains_mutex);
                snapshot = state.gains;
            }
            eq.set(snapshot);
        }

        UINT32 frames = 0;
        check(cap->GetNextPacketSize(&frames));
        while (frames) {
            BYTE* data = nullptr;
            DWORD packetFlags = 0;
            check(cap->GetBuffer(&data, &frames, &packetFlags, nullptr, nullptr));
            CaptureBufferGuard capBuffer{cap.Get(), frames};
            bool silent = !data || (packetFlags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
            const float* input = reinterpret_cast<const float*>(data);
            for (unsigned i = 0; i < frames; ++i) {
                double l = silent ? 0.0 : static_cast<double>(input[2 * i]);
                double r = silent ? 0.0 : static_cast<double>(input[2 * i + 1]);
                drift.push(eq.process(l, r));
            }
            check(capBuffer.release());
            check(cap->GetNextPacketSize(&frames));
        }

        UINT32 padding = 0;
        check(render->GetCurrentPadding(&padding));
        if (padding < renderTarget) {
            UINT32 need = std::min<UINT32>(maxFrames - padding, renderTarget - padding);
            if (need > 0) {
                BYTE* buf = nullptr;
                check(out->GetBuffer(need, &buf));
                RenderBufferGuard outBuffer{out.Get(), need};
                std::memset(buf, 0, static_cast<size_t>(need) * 8);
                if (drift.primed()) {
                    drift.pull(reinterpret_cast<float*>(buf), need);
                    check(outBuffer.release(0));
                } else {
                    check(outBuffer.release(AUDCLNT_BUFFERFLAGS_SILENT));
                }
            }
        }
    }
}

static std::mutex g_table_mutex;
static std::unordered_map<unsigned long long, std::shared_ptr<WorkerState>> g_sessions;
static std::unordered_map<unsigned long long, unsigned int> g_exit_codes;
static std::deque<unsigned long long> g_exit_order;
static std::atomic<unsigned long long> g_next_token{1};
static std::atomic<unsigned int> g_start_delay_ms{0};
static std::atomic<unsigned int> g_start_timeout_ms{7000};

static constexpr size_t kExitHistoryLimit = 128;

static void record_exit_locked(unsigned long long token, unsigned int code) {
    if (code == 0) return;
    auto existing = g_exit_codes.find(token);
    if (existing != g_exit_codes.end()) {
        existing->second = code;
        return;
    }
    if (g_exit_codes.size() >= kExitHistoryLimit) {
        unsigned long long oldest = g_exit_order.front();
        g_exit_order.pop_front();
        g_exit_codes.erase(oldest);
    }
    g_exit_order.push_back(token);
    g_exit_codes[token] = code;
}

static void worker_main(std::shared_ptr<WorkerState> state, unsigned long long token, DWORD pid,
                        std::wstring dest, unsigned int sample_rate) {
    struct ExitScope {
        std::shared_ptr<WorkerState> state;
        unsigned long long token;
        ~ExitScope() {
            unsigned int code = state->exit_code.load(std::memory_order_acquire);
            if (code != 0) {
                std::lock_guard<std::mutex> lock(g_table_mutex);
                record_exit_locked(token, code);
            }
            SetEvent(state->ready.handle);
            SetEvent(state->exited.handle);
        }
    } exitScope{state, token};

    bool started = false;
    try {
        ComInit com(COINIT_MULTITHREADED);

        unsigned int delay = g_start_delay_ms.load(std::memory_order_acquire);
        if (delay > 0) {
            ULONGLONG deadline = GetTickCount64() + delay;
            bool cancelled = false;
            while (GetTickCount64() < deadline) {
                if (state->stop_requested.load(std::memory_order_acquire)) {
                    cancelled = true;
                    break;
                }
                ULONGLONG remaining = deadline - GetTickCount64();
                DWORD slice = remaining < 20 ? static_cast<DWORD>(remaining) : 20;
                if (WaitForSingleObject(state->stop.handle, slice) == WAIT_OBJECT_0) {
                    cancelled = true;
                    break;
                }
            }
            if (cancelled || state->stop_requested.load(std::memory_order_acquire)) {
                state->status.store(S_FALSE, std::memory_order_release);
                unsigned int expected = 0;
                state->exit_code.compare_exchange_strong(expected, 3u);
                return;
            }
        }

        run_stream(*state, pid, dest, sample_rate, started);
        state->status.store(S_FALSE, std::memory_order_release);
        unsigned int expected = 0;
        state->exit_code.compare_exchange_strong(expected, started ? 1u : 3u);
    } catch (HRESULT hr) {
        state->status.store(hr, std::memory_order_release);
        unsigned int code = 4;
        if (hr == AUDCLNT_E_DEVICE_INVALIDATED || hr == AUDCLNT_E_SERVICE_NOT_RUNNING) code = 2;
        else if (!started && (state->stop_requested.load(std::memory_order_acquire) ||
                              hr == HRESULT_FROM_WIN32(ERROR_TIMEOUT) ||
                              hr == HRESULT_FROM_WIN32(ERROR_OPERATION_ABORTED))) code = 3;
        unsigned int expected = 0;
        state->exit_code.compare_exchange_strong(expected, code);
    } catch (...) {
        state->status.store(E_FAIL, std::memory_order_release);
        unsigned int expected = 0;
        state->exit_code.compare_exchange_strong(expected, 4u);
    }
    SetEvent(state->ready.handle);
}

extern "C" __declspec(dllexport) HRESULT wp_eq_start_ex(DWORD pid, const wchar_t* dest, const double* gains,
                                                       unsigned int sample_rate, unsigned long long* token_out) {
    if (!pid || !dest || !gains || !token_out) return E_INVALIDARG;
    *token_out = 0;
    if (sample_rate < 32000u || sample_rate > 96000u) sample_rate = 48000u;

    try {
        unsigned long long token = g_next_token.fetch_add(1, std::memory_order_relaxed);
        if (token == 0) token = g_next_token.fetch_add(1, std::memory_order_relaxed);
        auto state = std::make_shared<WorkerState>();
        state->update(gains);

        {
            std::lock_guard<std::mutex> lock(g_table_mutex);
            g_sessions[token] = state;
        }
        *token_out = token;

        try {
            std::lock_guard<std::mutex> lock(state->thread_mutex);
            state->worker = std::thread(worker_main, state, token, pid, std::wstring(dest), sample_rate);
        } catch (...) {
            {
                std::lock_guard<std::mutex> lock(g_table_mutex);
                g_sessions.erase(token);
            }
            state->request_stop();
            return E_FAIL;
        }

        unsigned int timeout_ms = g_start_timeout_ms.load(std::memory_order_acquire);
        DWORD waitResult = WaitForSingleObject(state->ready.handle, timeout_ms);
        if (waitResult != WAIT_OBJECT_0) {
            bool expectedStopping = false;
            state->stopping.compare_exchange_strong(expectedStopping, true);
            state->request_stop();
            unsigned int expectedCode = 0;
            state->exit_code.compare_exchange_strong(expectedCode, 3u);
            {
                std::lock_guard<std::mutex> lock(g_table_mutex);
                g_sessions.erase(token);
                unsigned int code = state->exit_code.load(std::memory_order_acquire);
                record_exit_locked(token, code ? code : 3u);
            }
            state->finish_thread(0);
            *token_out = token;
            return HRESULT_FROM_WIN32(ERROR_TIMEOUT);
        }

        HRESULT hr = state->status.load(std::memory_order_acquire);
        if (SUCCEEDED(hr) && hr != S_FALSE && state->exit_code.load(std::memory_order_acquire) == 0 &&
            !state->stop_requested.load(std::memory_order_acquire)) {
            *token_out = token;
            return hr;
        }

        {
            std::lock_guard<std::mutex> lock(g_table_mutex);
            g_sessions.erase(token);
            unsigned int code = state->exit_code.load(std::memory_order_acquire);
            record_exit_locked(token, code ? code : (hr == S_FALSE ? 1u : 4u));
        }
        state->finish_thread(1000);
        *token_out = token;
        if (hr == S_FALSE) return HRESULT_FROM_WIN32(ERROR_CANCELLED);
        return FAILED(hr) ? hr : E_FAIL;
    } catch (...) {
        return E_FAIL;
    }
}

extern "C" __declspec(dllexport) HRESULT wp_eq_start(DWORD pid, const wchar_t* dest, const double* gains,
                                                    unsigned long long* token_out) {
    return wp_eq_start_ex(pid, dest, gains, 48000u, token_out);
}

extern "C" __declspec(dllexport) void wp_eq_set(unsigned long long token, const double* gains) {
    if (!token || !gains) return;
    std::shared_ptr<WorkerState> state;
    {
        std::lock_guard<std::mutex> lock(g_table_mutex);
        auto it = g_sessions.find(token);
        if (it == g_sessions.end()) return;
        state = it->second;
    }
    state->update(gains);
}

extern "C" __declspec(dllexport) HRESULT wp_eq_status(unsigned long long token) {
    std::lock_guard<std::mutex> lock(g_table_mutex);
    auto it = g_sessions.find(token);
    if (it == g_sessions.end()) return HRESULT_FROM_WIN32(ERROR_INVALID_HANDLE);
    return it->second->status.load(std::memory_order_acquire);
}

extern "C" __declspec(dllexport) HRESULT wp_eq_stop(unsigned long long token) {
    if (!token) return S_OK;
    std::shared_ptr<WorkerState> state;
    {
        std::lock_guard<std::mutex> lock(g_table_mutex);
        auto it = g_sessions.find(token);
        if (it == g_sessions.end()) return S_OK;
        state = it->second;
        g_sessions.erase(it);
    }

    bool expected = false;
    if (!state->stopping.compare_exchange_strong(expected, true)) return S_OK;

    state->request_stop();
    state->finish_thread(3000);
    unsigned int code = state->exit_code.load(std::memory_order_acquire);
    if (code == 0) code = 1;
    {
        std::lock_guard<std::mutex> lock(g_table_mutex);
        record_exit_locked(token, code);
    }
    return S_OK;
}

extern "C" __declspec(dllexport) unsigned int wp_eq_exit_code(unsigned long long token) {
    if (!token) return 0;
    std::lock_guard<std::mutex> lock(g_table_mutex);
    auto exited = g_exit_codes.find(token);
    if (exited != g_exit_codes.end()) return exited->second;
    auto active = g_sessions.find(token);
    if (active != g_sessions.end()) return active->second->exit_code.load(std::memory_order_acquire);
    return 0;
}

extern "C" __declspec(dllexport) void wp_eq_test_set_start_delay_ms(unsigned int ms) {
    g_start_delay_ms.store(ms, std::memory_order_release);
}

extern "C" __declspec(dllexport) void wp_eq_test_set_start_timeout_ms(unsigned int ms) {
    g_start_timeout_ms.store(ms, std::memory_order_release);
}
