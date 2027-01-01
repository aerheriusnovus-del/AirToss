#include <windows.h>
#include <cstdio>
#include <atomic>
#include <thread>
#include <vector>

#define CHECK(cond) do { if (!(cond)) { std::fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #cond); return 1; } } while (0)

using StartFn = HRESULT(__cdecl*)(DWORD, const wchar_t*, const double*, unsigned long long*);
using StartExFn = HRESULT(__cdecl*)(DWORD, const wchar_t*, const double*, unsigned int, unsigned long long*);
using SetFn = void(__cdecl*)(unsigned long long, const double*);
using StatusFn = HRESULT(__cdecl*)(unsigned long long);
using StopFn = HRESULT(__cdecl*)(unsigned long long);
using ExitCodeFn = unsigned int(__cdecl*)(unsigned long long);
using UIntHookFn = void(__cdecl*)(unsigned int);
using DefaultFn = HRESULT(__cdecl*)(const wchar_t*, int);

static HMODULE open_dll() {
    HMODULE dll = LoadLibraryW(L"AirToss.Audio.dll");
    if (!dll) dll = LoadLibraryW(L"..\\AirToss.Audio.dll");
    return dll;
}

static unsigned long long read_token(unsigned long long* p) {
    return static_cast<unsigned long long>(InterlockedCompareExchange64(reinterpret_cast<volatile LONG64*>(p), 0, 0));
}

int main() {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    HMODULE dll = open_dll();
    if (!dll) {
        std::fprintf(stderr, "AirToss.Audio.dll not found\n");
        return 1;
    }
    auto start_ex = reinterpret_cast<StartExFn>(GetProcAddress(dll, "wp_eq_start_ex"));
    auto start48 = reinterpret_cast<StartFn>(GetProcAddress(dll, "wp_eq_start"));
    auto set_gains = reinterpret_cast<SetFn>(GetProcAddress(dll, "wp_eq_set"));
    auto status = reinterpret_cast<StatusFn>(GetProcAddress(dll, "wp_eq_status"));
    auto stop = reinterpret_cast<StopFn>(GetProcAddress(dll, "wp_eq_stop"));
    auto exit_code = reinterpret_cast<ExitCodeFn>(GetProcAddress(dll, "wp_eq_exit_code"));
    auto set_delay = reinterpret_cast<UIntHookFn>(GetProcAddress(dll, "wp_eq_test_set_start_delay_ms"));
    auto set_timeout = reinterpret_cast<UIntHookFn>(GetProcAddress(dll, "wp_eq_test_set_start_timeout_ms"));
    auto wp_default_fn = reinterpret_cast<DefaultFn>(GetProcAddress(dll, "wp_default"));
    CHECK(start_ex && start48 && set_gains && status && stop && exit_code && set_delay && set_timeout && wp_default_fn);

    double gains[11] = {0};
    unsigned long long tok = 0;

    // 1. Invalid tokens and arguments
    set_gains(999999, gains);
    set_gains(0, gains);
    CHECK(status(999999) < 0);
    CHECK(status(0) < 0);
    CHECK(stop(999999) == S_OK);
    CHECK(stop(999999) == S_OK);
    CHECK(stop(0) == S_OK);
    CHECK(exit_code(999999) == 0);
    CHECK(start_ex(0, L"dest", gains, 44100, &tok) == E_INVALIDARG);
    CHECK(start_ex(GetCurrentProcessId(), nullptr, gains, 44100, &tok) == E_INVALIDARG);
    CHECK(start_ex(GetCurrentProcessId(), L"dest", nullptr, 44100, &tok) == E_INVALIDARG);
    CHECK(start_ex(GetCurrentProcessId(), L"dest", gains, 44100, nullptr) == E_INVALIDARG);
    CHECK(wp_default_fn(nullptr, 0) == E_INVALIDARG);
    CHECK(wp_default_fn(L"", 0) == E_INVALIDARG);
    CHECK(wp_default_fn(L"{0.0.0}", 99) == E_INVALIDARG);
    std::printf("PASS: invalid tokens and arguments\n");
    // 2. Deterministic startup timeout
    set_timeout(800);
    set_delay(10000);
    unsigned long long slow_tok = 0;
    ULONGLONG t0 = GetTickCount64();
    HRESULT hr = start_ex(GetCurrentProcessId(), L"nonexistent-dummy-dest", gains, 44100, &slow_tok);
    ULONGLONG elapsed = GetTickCount64() - t0;
    unsigned int slow_code = exit_code(slow_tok);
    std::printf("timeout hr=0x%08lX elapsed=%llu ms token=%llu exit_code=%u\n",
        static_cast<unsigned long>(hr), static_cast<unsigned long long>(elapsed), slow_tok, slow_code);
    CHECK(hr == HRESULT_FROM_WIN32(ERROR_TIMEOUT));
    CHECK(elapsed < 2000);
    CHECK(slow_tok != 0);
    CHECK(slow_code == 3);
    set_delay(0);
    set_timeout(7000);
    Sleep(1200);
    set_gains(slow_tok, gains);
    CHECK(exit_code(slow_tok) == 3);
    std::printf("PASS: deterministic startup timeout\n");

    // 3. Hammer loop: 4 threads on random/stale tokens while main creates timed-out tokens
    std::atomic<bool> halt{false};
    std::atomic<unsigned long long> recent{slow_tok};
    std::vector<std::thread> hammer_threads;
    for (int i = 0; i < 4; ++i) {
        hammer_threads.emplace_back([&, i] {
            unsigned int s = 12345u + i * 99991u;
            while (!halt.load()) {
                s = s * 1664525u + 1013904223u;
                unsigned long long base = recent.load();
                unsigned long long t = (s % 3 == 0) ? (base + (s % 4)) : static_cast<unsigned long long>(s);
                set_gains(t, gains);
                (void)status(t);
                (void)exit_code(t);
                if (s % 11 == 0) (void)stop(t);
            }
        });
    }
    int iters = 0;
    unsigned int rates[3] = {44100u, 48000u, 12345u};
    ULONGLONG h0 = GetTickCount64();
    while (GetTickCount64() - h0 < 2000) {
        set_timeout(60);
        set_delay(250);
        unsigned long long t = 0;
        ULONGLONG s0 = GetTickCount64();
        hr = start_ex(GetCurrentProcessId(), L"nonexistent-dummy-dest", gains, rates[iters % 3], &t);
        if (hr != HRESULT_FROM_WIN32(ERROR_TIMEOUT) && hr != HRESULT_FROM_WIN32(ERROR_CANCELLED)) {
            std::printf("unexpected hr=0x%08lX\n", static_cast<unsigned long>(hr));
            CHECK(false);
        }
        if (GetTickCount64() - s0 > 1000) CHECK(false);
        recent.store(t);
        ++iters;
    }
    halt.store(true);
    for (auto& th : hammer_threads) th.join();
    set_delay(0);
    set_timeout(7000);
    Sleep(400);
    std::printf("PASS: hammer loop iterations=%d\n", iters);

    // 4. 8-thread concurrent stop on the same in-flight token
    for (int round = 0; round < 10; ++round) {
        set_timeout(2000);
        set_delay(4000);
        unsigned long long shared_tok = 0;
        HRESULT start_hr = S_OK;
        std::thread starter([&] {
            start_hr = start_ex(GetCurrentProcessId(), L"nonexistent-dummy-dest", gains, 44100, &shared_tok);
        });
        for (int i = 0; i < 500 && read_token(&shared_tok) == 0; ++i) Sleep(1);
        unsigned long long target = read_token(&shared_tok);
        CHECK(target != 0);
        std::vector<HRESULT> stop_results(8, E_FAIL);
        std::vector<std::thread> stoppers;
        for (int i = 0; i < 8; ++i) {
            stoppers.emplace_back([&, i] { stop_results[i] = stop(target); });
        }
        for (auto& th : stoppers) th.join();
        starter.join();
        for (int i = 0; i < 8; ++i) CHECK(stop_results[i] == S_OK);
        CHECK(start_hr < 0);
        CHECK(exit_code(target) != 0);
        CHECK(stop(target) == S_OK);
    }
    set_delay(0);
    set_timeout(7000);
    Sleep(200);
    std::printf("PASS: 8-thread concurrent stop (10 rounds)\n");

    FreeLibrary(dll);
    std::printf("ALL NATIVE LIFECYCLE TESTS PASSED\n");
    return 0;
}
