#include <windows.h>
#include <mmdeviceapi.h>
#include <roapi.h>
#include <wrl/client.h>
#include <winstring.h>
#include <cwchar>
#include <cstring>
#include <string>

using Microsoft::WRL::ComPtr;

using SetApp = HRESULT(STDMETHODCALLTYPE*)(IInspectable*, UINT32, EDataFlow, ERole, HSTRING);
using GetApp = HRESULT(STDMETHODCALLTYPE*)(IInspectable*, UINT32, EDataFlow, ERole, HSTRING*);
using SetDefault = HRESULT(STDMETHODCALLTYPE*)(IUnknown*, LPCWSTR, ERole);

template <class T, class U>
static T method(U* p, int index) {
    if (!p) return nullptr;
    auto vtable = *reinterpret_cast<void***>(p);
    if (!vtable || !vtable[index]) return nullptr;
    return reinterpret_cast<T>(vtable[index]);
}

struct ComInit {
    HRESULT hr = S_OK;
    bool uninit = false;
    explicit ComInit(DWORD model = COINIT_MULTITHREADED) {
        HRESULT raw = CoInitializeEx(nullptr, model);
        if (raw == S_OK || raw == S_FALSE) {
            uninit = true;
            hr = S_OK;
        } else if (raw == RPC_E_CHANGED_MODE) {
            hr = S_OK;
        } else {
            hr = raw;
        }
    }
    ~ComInit() { if (uninit) CoUninitialize(); }
};

struct HString {
    HSTRING value = nullptr;
    ~HString() { if (value) WindowsDeleteString(value); }
    HSTRING* out() { return &value; }
};

static HRESULT factory(ComPtr<IInspectable>& p) {
    constexpr wchar_t name[] = L"Windows.Media.Internal.AudioPolicyConfig";
    HSTRING_HEADER header;
    HSTRING cls = nullptr;
    HRESULT hr = WindowsCreateStringReference(name, ARRAYSIZE(name) - 1, &header, &cls);
    if (FAILED(hr)) return hr;
    for (auto version : { L"{ab3d4648-e242-459f-b02f-541c70306324}", L"{2a59116d-6c4f-45e0-a74f-707e3fef9258}" }) {
        IID iid{};
        hr = IIDFromString(version, &iid);
        if (FAILED(hr)) continue;
        hr = RoGetActivationFactory(cls, iid, reinterpret_cast<void**>(p.ReleaseAndGetAddressOf()));
        if (SUCCEEDED(hr)) break;
    }
    return hr;
}

static HRESULT read_route_id(IInspectable* p, UINT32 pid, ERole role, std::wstring& out) {
    out.clear();
    GetApp get = method<GetApp>(p, 26);
    if (!get) return E_NOINTERFACE;
    HString path;
    HRESULT hr = get(p, pid, eRender, role, path.out());
    if (FAILED(hr)) return hr;
    if (path.value) {
        UINT32 count = 0;
        const wchar_t* raw = WindowsGetStringRawBuffer(path.value, &count);
        std::wstring full(raw, count);
        size_t begin = full.find(L"{0.0.");
        size_t end = full.rfind(L"#{");
        if (begin != std::wstring::npos && end != std::wstring::npos && end > begin) {
            out = full.substr(begin, end - begin);
        }
    }
    return hr;
}

extern "C" __declspec(dllexport) HRESULT wp_default(const wchar_t* id, int role) {
    if (!id || !*id || role < eConsole || role > eCommunications) return E_INVALIDARG;
    ComInit com;
    if (FAILED(com.hr)) return com.hr;

    CLSID cls{};
    IID iid{};
    HRESULT hr = CLSIDFromString(L"{870af99c-171d-4f9e-af0d-e63df40c2bc9}", &cls);
    if (FAILED(hr)) return hr;
    hr = IIDFromString(L"{f8679f50-850a-41cf-9c72-430f290290c8}", &iid);
    if (FAILED(hr)) return hr;

    ComPtr<IUnknown> p;
    hr = CoCreateInstance(cls, nullptr, CLSCTX_ALL, iid, reinterpret_cast<void**>(p.GetAddressOf()));
    if (FAILED(hr)) return hr;
    SetDefault fn = method<SetDefault>(p.Get(), 13);
    if (!fn) return E_NOINTERFACE;
    return fn(p.Get(), id, static_cast<ERole>(role));
}

extern "C" __declspec(dllexport) HRESULT wp_route(UINT32 pid, const wchar_t* id) {
    ComInit com;
    if (FAILED(com.hr)) return com.hr;

    ComPtr<IInspectable> p;
    HRESULT hr = factory(p);
    if (FAILED(hr)) return hr;
    SetApp set = method<SetApp>(p.Get(), 25);
    GetApp get = method<GetApp>(p.Get(), 26);
    if (!set || !get) return E_NOINTERFACE;

    HString next, previous, previousMulti;
    std::wstring expected = (id && *id) ? id : L"";
    if (id && *id) {
        std::wstring path = std::wstring(L"\\\\?\\SWD#MMDEVAPI#") + id + L"#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        hr = WindowsCreateString(path.c_str(), static_cast<UINT32>(path.size()), next.out());
        if (FAILED(hr)) return hr;
    }

    hr = get(p.Get(), pid, eRender, eConsole, previous.out());
    if (FAILED(hr)) return hr;
    bool havePrevMulti = SUCCEEDED(get(p.Get(), pid, eRender, eMultimedia, previousMulti.out()));

    hr = set(p.Get(), pid, eRender, eConsole, next.value);
    if (FAILED(hr)) return hr;
    hr = set(p.Get(), pid, eRender, eMultimedia, next.value);
    if (FAILED(hr)) {
        set(p.Get(), pid, eRender, eConsole, previous.value);
        return hr;
    }

    for (int attempt = 0; ; ++attempt) {
        std::wstring readback;
        HRESULT hrRead = read_route_id(p.Get(), pid, eConsole, readback);
        bool mismatch = false;
        if (SUCCEEDED(hrRead)) {
            mismatch = expected.empty() ? !readback.empty() : (_wcsicmp(readback.c_str(), expected.c_str()) != 0);
        }
        if (!mismatch) break;
        if (attempt >= 3) {
            set(p.Get(), pid, eRender, eConsole, previous.value);
            if (havePrevMulti) set(p.Get(), pid, eRender, eMultimedia, previousMulti.value);
            // ERROR_RETRY (Win32 1237) -> HRESULT 0x800704D5: readback mismatch after rollback.
            return HRESULT_FROM_WIN32(1237);
        }
        Sleep(attempt == 0 ? 20 : 40);
    }
    return hr;
}

extern "C" __declspec(dllexport) HRESULT wp_readroute(UINT32 pid, wchar_t* out, UINT32 length) {
    if (!out || !length) return E_INVALIDARG;
    *out = 0;

    ComInit com;
    if (FAILED(com.hr)) return com.hr;

    ComPtr<IInspectable> p;
    HRESULT hr = factory(p);
    if (FAILED(hr)) return hr;

    std::wstring value;
    hr = read_route_id(p.Get(), pid, eConsole, value);
    if (SUCCEEDED(hr) && !value.empty()) {
        if (value.size() >= length) {
            hr = HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
        } else {
            memcpy(out, value.data(), value.size() * sizeof(wchar_t));
            out[value.size()] = 0;
        }
    }
    return hr;
}
