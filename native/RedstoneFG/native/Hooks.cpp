// Hooks.cpp - DXGI factory vtable hooks: IDXGIFactory::CreateSwapChain (slot 10) and IDXGIFactory2::CreateSwapChainForHwnd
// (slot 15). All factory objects of dxgi.dll's factory class share one vtable in dxgi.dll's read-only data, so patching
// the vtable of one factory we create catches every factory the game creates later (CreateDXGIFactory/1/2, or the parent
// of the D3D11 device's adapter). Swap chains we create ourselves (AMD's FG swap chain creates its real D3D12 swap chain
// through the same factory) pass through via the thread-local t_inside counter. Every swap chain whose device is not a
// D3D11 device (D3D12 queues: ours, FSR's, anyone's) passes through too.
#include "RfgInternal.h"

namespace rfg {

thread_local int t_inside = 0;

namespace {
typedef HRESULT(STDMETHODCALLTYPE* PFN_CreateSwapChain)(IDXGIFactory*, IUnknown*, DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**);
typedef HRESULT(STDMETHODCALLTYPE* PFN_CreateSwapChainForHwnd)(IDXGIFactory2*, IUnknown*, HWND, const DXGI_SWAP_CHAIN_DESC1*,
                                                               const DXGI_SWAP_CHAIN_FULLSCREEN_DESC*, IDXGIOutput*, IDXGISwapChain1**);
PFN_CreateSwapChain s_origCreate = nullptr;
PFN_CreateSwapChainForHwnd s_origForHwnd = nullptr;
std::mutex s_hookMx;

bool IsD3D11Device(IUnknown* dev, ComPtr<ID3D11Device>& out)
{
    if (!dev) return false;
    return SUCCEEDED(dev->QueryInterface(IID_PPV_ARGS(&out))) && out;
}

// ---- supported graphics cards ------------------------------------------------------------------------------------
// Frame generation 4 (ML) needs RDNA 4. Same rule as the plugin's gate (src/Host/Gpu.cs): AMD (PCI vendor 0x1002) with PCI
// device 0x7550 (Navi 48: RX 9070 / 9070 XT / 9070 GRE), 0x7551 (Navi 48: Radeon AI PRO R9700) or 0x7590 (Navi 44: RX 9060 XT),
// or a name "Radeon RX 9nnn" / "Radeon AI PRO R9nnn" for a later RDNA 4 device id; and at least 15,000 MB of dedicated video
// memory (16 GB cards report about 16,300 MB; 0 = not reported = not refused). The plugin's two test overrides arrive as
// RFG_INSTALL_ALLOW_OTHER_GPU / RFG_INSTALL_ALLOW_LOW_VRAM from the preloader.
const UINT kAmdVendor = 0x1002;
const UINT kRdna4Ids[] = { 0x7550, 0x7551, 0x7590 };
const unsigned long long kMinVramMB = 15000;

bool FourDigits9(const std::wstring& n, const wchar_t* prefix)
{
    size_t i = n.find(prefix);
    if (i == std::wstring::npos) return false;
    size_t p = i + wcslen(prefix);
    if (p + 4 > n.size() || n[p] != L'9') return false;
    for (size_t k = 1; k < 4; ++k) if (n[p + k] < L'0' || n[p + k] > L'9') return false;
    return p + 4 == n.size() || n[p + 4] < L'0' || n[p + 4] > L'9';
}

bool NameIsRdna4(const wchar_t* name)
{
    std::wstring n = L" ";
    for (const wchar_t* c = name; c && *c; ++c) n += (*c >= L'a' && *c <= L'z') ? (wchar_t)(*c - 32) : *c;
    n += L" ";
    for (const wchar_t* tag : { L"(TM)", L"(R)" })
        for (size_t at; (at = n.find(tag)) != std::wstring::npos;) n.replace(at, wcslen(tag), L" ");
    return FourDigits9(n, L" RX ") || FourDigits9(n, L" AI PRO R");
}

// Empty = supported, else the reason in plain words.
std::string AdapterRefusal(const DXGI_ADAPTER_DESC& d)
{
    const bool other = (g.installFlags & RFG_INSTALL_ALLOW_OTHER_GPU) != 0, lowVram = (g.installFlags & RFG_INSTALL_ALLOW_LOW_VRAM) != 0;
    const unsigned long long mb = (unsigned long long)d.DedicatedVideoMemory / (1024ull * 1024ull);
    bool rdna4 = false;
    if (d.VendorId == kAmdVendor) {
        for (UINT id : kRdna4Ids) rdna4 = rdna4 || d.DeviceId == id;
        rdna4 = rdna4 || NameIsRdna4(d.Description);
    }
    if (!rdna4 && !other) return d.VendorId == kAmdVendor ? "not a Radeon RX 9000 card" : "not an AMD card";
    if (mb > 0 && mb < kMinVramMB && !lowVram) return "under 16 GB of video memory";
    return std::string();
}

std::string Describe(const DXGI_ADAPTER_DESC& d)
{
    char b[200];
    snprintf(b, sizeof(b), "'%s' vendor 0x%04X device 0x%04X, %llu MB", U8(d.Description).c_str(), d.VendorId, d.DeviceId,
             (unsigned long long)d.DedicatedVideoMemory / (1024ull * 1024ull));
    return b;
}

void Refuse(const std::string& msg)
{
    Log("%s", msg.c_str());
    std::lock_guard<std::mutex> lk(g.statsMx);
    snprintf(g.stats.lastError, sizeof(g.stats.lastError), "%s", msg.c_str());
    g.stats.status = RFG_STATUS_FAILED;
}
} // namespace

bool AnyAdapterSupported()
{
    HMODULE dxgi = LoadLibraryW(L"dxgi.dll");
    typedef HRESULT(WINAPI * PFN_CF1)(REFIID, void**);
    PFN_CF1 cf1 = dxgi ? (PFN_CF1)(void*)GetProcAddress(dxgi, "CreateDXGIFactory1") : nullptr;
    ComPtr<IDXGIFactory1> f;
    if (!cf1 || FAILED(cf1(IID_PPV_ARGS(&f)))) {
        Refuse("graphics card check: DXGI not available: frame generation not installed, the game's swap chain is untouched");
        return false;
    }
    std::string seen;
    ComPtr<IDXGIAdapter1> a;
    for (UINT i = 0; f->EnumAdapters1(i, &a) != DXGI_ERROR_NOT_FOUND; ++i, a.Reset()) {
        DXGI_ADAPTER_DESC1 d1 = {};
        if (!a || FAILED(a->GetDesc1(&d1)) || (d1.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)) continue;
        DXGI_ADAPTER_DESC d = {};
        memcpy(d.Description, d1.Description, sizeof(d.Description));
        d.VendorId = d1.VendorId; d.DeviceId = d1.DeviceId; d.DedicatedVideoMemory = d1.DedicatedVideoMemory;
        if (AdapterRefusal(d).empty()) return true;
        seen += (seen.empty() ? "" : "; ") + Describe(d);
    }
    Refuse("graphics card check: no supported card (needs an AMD Radeon RX 9070 XT, RX 9070 or RX 9060 XT 16 GB; found " +
           (seen.empty() ? std::string("none") : seen) + "): frame generation not installed, the game's swap chain is untouched");
    return false;
}

bool DeviceAdapterSupported(ID3D11Device* d11)
{
    static std::atomic<int> s_logged{0};
    ComPtr<IDXGIDevice> dd; ComPtr<IDXGIAdapter> a;
    DXGI_ADAPTER_DESC d = {};
    std::string why;
    if (!d11 || FAILED(d11->QueryInterface(IID_PPV_ARGS(&dd))) || FAILED(dd->GetAdapter(&a)) || FAILED(a->GetDesc(&d)))
        why = "the game's graphics card could not be identified";
    else if (!(why = AdapterRefusal(d)).empty())
        why = Describe(d) + " is " + why;
    if (why.empty()) return true;
    if (!s_logged.exchange(1))
        Refuse("graphics card check: " + why + ": frame generation off, the game keeps its own swap chain");
    return false;
}

namespace {

HRESULT TryProxy(IDXGIFactory* factory, ID3D11Device* d11, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1& d1,
                 const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* restrictOut, IDXGISwapChain1** out)
{
    ComPtr<IDXGIFactory2> f2;
    if (FAILED(factory->QueryInterface(IID_PPV_ARGS(&f2)))) { Log("hook: factory has no IDXGIFactory2: passthrough"); return E_NOINTERFACE; }
    struct Ctx { IDXGIFactory2* f; ID3D11Device* d; HWND h; const DXGI_SWAP_CHAIN_DESC1* d1; const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs;
                 IDXGIOutput* o; IDXGISwapChain1** out; HRESULT hr; } c{f2.Get(), d11, hwnd, &d1, fs, restrictOut, out, E_FAIL};
    ++t_inside;
    bool ok = Guarded([](void* p) { Ctx* c = (Ctx*)p; c->hr = CreateProxy(c->f, c->d, c->h, *c->d1, c->fs, c->o, c->out); }, &c);
    --t_inside;
    if (!ok) { Fail("proxy creation crashed (%s): the game keeps its own swap chain", LastExceptionText().c_str()); *out = nullptr; return E_FAIL; }
    return c.hr;
}

HRESULT STDMETHODCALLTYPE HookCreateSwapChain(IDXGIFactory* self, IUnknown* dev, DXGI_SWAP_CHAIN_DESC* desc, IDXGISwapChain** out)
{
    ComPtr<ID3D11Device> d11;
    if (t_inside > 0 || !desc || !out || !IsD3D11Device(dev, d11) || !g.proxyEnabled.load()) {
        if (!t_inside && d11) { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.passthrough++; }
        return s_origCreate(self, dev, desc, out);
    }
    if (!DeviceAdapterSupported(d11.Get())) { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.passthrough++; return s_origCreate(self, dev, desc, out); }
    DXGI_SWAP_CHAIN_DESC1 d1 = {};
    d1.Width = desc->BufferDesc.Width; d1.Height = desc->BufferDesc.Height; d1.Format = desc->BufferDesc.Format;
    d1.SampleDesc = desc->SampleDesc; d1.BufferUsage = desc->BufferUsage; d1.BufferCount = desc->BufferCount;
    d1.Scaling = DXGI_SCALING_STRETCH; d1.SwapEffect = desc->SwapEffect; d1.AlphaMode = DXGI_ALPHA_MODE_UNSPECIFIED; d1.Flags = desc->Flags;
    DXGI_SWAP_CHAIN_FULLSCREEN_DESC fs = {};
    fs.RefreshRate = desc->BufferDesc.RefreshRate; fs.ScanlineOrdering = desc->BufferDesc.ScanlineOrdering;
    fs.Scaling = desc->BufferDesc.Scaling; fs.Windowed = desc->Windowed;
    Log("hook: CreateSwapChain(D3D11, hwnd %p, %ux%u fmt %d, %u buffers, effect %d, flags 0x%x, windowed %d)", (void*)desc->OutputWindow,
        d1.Width, d1.Height, (int)d1.Format, d1.BufferCount, (int)d1.SwapEffect, d1.Flags, (int)desc->Windowed);
    IDXGISwapChain1* sc1 = nullptr;
    HRESULT hr = TryProxy(self, d11.Get(), desc->OutputWindow, d1, &fs, nullptr, &sc1);
    if (SUCCEEDED(hr) && sc1) { *out = sc1; return S_OK; }
    Log("hook: proxy not created (0x%08lx): creating the game's own swap chain", (unsigned long)hr);
    { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.passthrough++; }
    return s_origCreate(self, dev, desc, out);
}

HRESULT STDMETHODCALLTYPE HookCreateSwapChainForHwnd(IDXGIFactory2* self, IUnknown* dev, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1* desc,
                                                     const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* restrictOut, IDXGISwapChain1** out)
{
    ComPtr<ID3D11Device> d11;
    if (t_inside > 0 || !desc || !out || !IsD3D11Device(dev, d11) || !g.proxyEnabled.load()) {
        if (!t_inside && d11) { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.passthrough++; }
        return s_origForHwnd(self, dev, hwnd, desc, fs, restrictOut, out);
    }
    if (!DeviceAdapterSupported(d11.Get())) {
        std::lock_guard<std::mutex> lk(g.statsMx); g.stats.passthrough++;
        return s_origForHwnd(self, dev, hwnd, desc, fs, restrictOut, out);
    }
    Log("hook: CreateSwapChainForHwnd(D3D11, hwnd %p, %ux%u fmt %d, %u buffers, effect %d, flags 0x%x, fullscreen desc %s windowed %d)",
        (void*)hwnd, desc->Width, desc->Height, (int)desc->Format, desc->BufferCount, (int)desc->SwapEffect, desc->Flags,
        fs ? "yes" : "no", fs ? (int)fs->Windowed : 1);
    HRESULT hr = TryProxy(self, d11.Get(), hwnd, *desc, fs, restrictOut, out);
    if (SUCCEEDED(hr) && *out) return S_OK;
    Log("hook: proxy not created (0x%08lx): creating the game's own swap chain", (unsigned long)hr);
    { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.passthrough++; }
    return s_origForHwnd(self, dev, hwnd, desc, fs, restrictOut, out);
}

bool PatchSlot(void** vtbl, int slot, void* fn, void** orig)
{
    if (vtbl[slot] == fn) return true;   // already ours (second install)
    DWORD old = 0;
    if (!VirtualProtect(&vtbl[slot], sizeof(void*), PAGE_READWRITE, &old)) return false;
    *orig = vtbl[slot];
    vtbl[slot] = fn;
    VirtualProtect(&vtbl[slot], sizeof(void*), old, &old);
    FlushInstructionCache(GetCurrentProcess(), &vtbl[slot], sizeof(void*));
    return true;
}
} // namespace

HRESULT CallOrigCreateSwapChain(IDXGIFactory* f, IUnknown* dev, DXGI_SWAP_CHAIN_DESC* d, IDXGISwapChain** out)
{ return s_origCreate ? s_origCreate(f, dev, d, out) : f->CreateSwapChain(dev, d, out); }
HRESULT CallOrigCreateSwapChainForHwnd(IDXGIFactory2* f, IUnknown* dev, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1* d,
                                       const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* o, IDXGISwapChain1** sc)
{ return s_origForHwnd ? s_origForHwnd(f, dev, hwnd, d, fs, o, sc) : f->CreateSwapChainForHwnd(dev, hwnd, d, fs, o, sc); }

bool InstallHooks()
{
    std::lock_guard<std::mutex> lk(s_hookMx);
    if (s_origCreate && s_origForHwnd) return true;
    HMODULE dxgi = LoadLibraryW(L"dxgi.dll");
    typedef HRESULT(WINAPI * PFN_CF1)(REFIID, void**);
    PFN_CF1 cf1 = dxgi ? (PFN_CF1)(void*)GetProcAddress(dxgi, "CreateDXGIFactory1") : nullptr;
    if (!cf1) { Fail("hooks: dxgi.dll / CreateDXGIFactory1 not found"); return false; }
    ComPtr<IDXGIFactory2> f;
    HRESULT hr = cf1(IID_PPV_ARGS(&f));
    if (FAILED(hr)) { Fail("hooks: CreateDXGIFactory1(IDXGIFactory2) failed 0x%08lx", (unsigned long)hr); return false; }
    void** vtbl = *(void***)f.Get();
    void* o1 = nullptr; void* o2 = nullptr;
    if (!PatchSlot(vtbl, 10, (void*)&HookCreateSwapChain, &o1) || !PatchSlot(vtbl, 15, (void*)&HookCreateSwapChainForHwnd, &o2)) {
        Fail("hooks: VirtualProtect on the DXGI factory vtable failed (error %lu)", GetLastError());
        return false;
    }
    if (o1) s_origCreate = (PFN_CreateSwapChain)o1;
    if (o2) s_origForHwnd = (PFN_CreateSwapChainForHwnd)o2;
    // Also patch the vtables of factories made through CreateDXGIFactory2 (same class on current Windows; checked, not assumed).
    typedef HRESULT(WINAPI * PFN_CF2)(UINT, REFIID, void**);
    PFN_CF2 cf2 = (PFN_CF2)(void*)GetProcAddress(dxgi, "CreateDXGIFactory2");
    ComPtr<IDXGIFactory2> f2;
    if (cf2 && SUCCEEDED(cf2(0, IID_PPV_ARGS(&f2)))) {
        void** v2 = *(void***)f2.Get();
        if (v2 != vtbl) {
            void* a = nullptr; void* b = nullptr;
            bool ok = PatchSlot(v2, 10, (void*)&HookCreateSwapChain, &a) && PatchSlot(v2, 15, (void*)&HookCreateSwapChainForHwnd, &b);
            Log("hooks: CreateDXGIFactory2 factory has its own vtable: %s (originals %s)", ok ? "patched" : "not patched",
                (a == o1 && b == o2) ? "same" : "different");
        }
    }
    Log("hooks: DXGI factory vtable %p patched (CreateSwapChain slot 10, CreateSwapChainForHwnd slot 15)", (void*)vtbl);
    return true;
}

} // namespace rfg
