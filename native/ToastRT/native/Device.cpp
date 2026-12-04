// Device.cpp - our D3D12 device next to Unity's D3D11 device: creation (Agility 616 device factory, inbox fallback),
// feature checks, the direct queue, the shared fences and the fence helpers, shared/private resource helpers, memory
// tracking, VRAM query, the one-shot command list, D3D11 timestamp timers and the device-removed (DRED) report.
//
// Fences: values must stay monotonic, or the two devices deadlock. There is one shared fence (created by D3D12 with
// D3D12_FENCE_FLAG_SHARED, opened in D3D11 with OpenSharedFence) and one counter G().fenceValue for both APIs. D3D12 lets
// Signal set a lower value, so a signal from one API must never be able to land on the GPU after a higher value signalled
// by the other API: e.g. list B's Signal(S2) landing after D3D11's Signal11 at E3 (or at the next E1 when E3 was skipped)
// rewinds the fence and the queued Wait12 / Wait11 for the higher value never completes. So, in these helpers:
//   Signal11: D3D11 first GPU-waits for the newest value D3D12 has signalled (g_last12), then signals ++v.
//   Signal12: the D3D12 queue first GPU-waits for the newest value D3D11 has signalled (g_last11), then signals ++v.
// Each side waits only for a value the other side has already enqueued, so the waits cannot form a cycle. A wait already
// issued for that value or a higher one (g_waited11 / g_waited12) is not repeated. Frame.cpp applies the same rule to any
// signal it issues itself; extra waits for an already-reached value are free.
#include <initguid.h>               // CLSID_D3D12SDKConfiguration / CLSID_D3D12DeviceRemovedExtendedData (selectany)
#include "RtInternal.h"
#include "Interop.h"
#include "Timeline.h"                 // fence hooks of the GPU timeline recorder
#include "rt_d3d12_extra.h"
#include <d3d12sdklayers.h>          // ID3D12Debug / ID3D12Debug1 / ID3D12InfoQueue1 (opt-in debug layer)
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <mutex>

extern "C" int SehGuardCall(void (*fn)(int), int arg);   // compat seh_guard_x64.S: 0 = returned, 1 = an SEH exception was caught

namespace rt {
namespace n1 {
bool DevicePresent();
bool DeviceCreate(void* d11Resource, uint32_t initFlags, const char* agilityDirA);
void DeviceDestroy();
void LogMemorySummary(const char* when);
void FillD11Stats(RtStats& s);
void SetDebugLayer(int mode);
}

namespace {
Gpu g_gpu;
std::atomic<bool> g_present{false};
std::atomic<bool> g_removed{false};
HANDLE g_event = nullptr;

uint64_t g_last11 = 0, g_last12 = 0;      // newest value signalled by D3D11 / by D3D12 (render thread)
uint64_t g_waited11 = 0, g_waited12 = 0;  // highest value D3D11 / the D3D12 queue already GPU-waits for

ComPtr<ID3D12CommandAllocator> g_osAlloc;
ComPtr<ID3D12GraphicsCommandList4> g_osList;
bool g_osOpen = false;

std::mutex g_adapterMx;             // adapter is read by RtQueryStats on the main thread

// memory groups
struct MemGroup { char name[16]; int64_t bytes; };
MemGroup g_mem[8] = {};
std::timed_mutex g_memMx;    // timed: main-thread readers never block for ever

// Opt-in D3D12 debug layer (debug-layer.txt next to ToastRT.dll, read by RtInit): our Agility device factory only.
int  g_debugMode = 0;                       // 0 off, 1 debug layer, 2 + GPU-based validation
bool g_debugActive = false;                 // the device in use was created with the layer
ComPtr<ID3D12InfoQueue1> g_infoQ;
DWORD g_infoCookie = 0;
std::mutex g_msgMx;
struct MsgCount { int id; uint32_t n; };
MsgCount g_msgCounts[512];
int g_msgUsed = 0;
uint32_t g_msgOther = 0;                    // ids beyond the table share one counter

// D3D11 timers
struct D11Tm {
    ComPtr<ID3D11Query> dj, t0, t1;
    int state = 0;                  // 0 idle, 1 open, 2 pending, 3 resolved
    float ms = -1.f;
};
D11Tm g_tm[RT_RING][RT_STAGE_COUNT];
constexpr int kAvg = 60;
struct StageHist { float last = -1.f; float hist[kAvg] = {}; int n = 0, i = 0; };
StageHist g_hist[RT_STAGE_COUNT];
std::timed_mutex g_histMx;   // timed: main-thread readers never block for ever

void Utf8(const wchar_t* w, char* out, int cap)
{
    out[0] = 0;
    if (!w) return;
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, out, cap, nullptr, nullptr);
    if (n <= 0) out[0] = 0;
    out[cap - 1] = 0;
}

void Name(ID3D12Object* o, const char* name)
{
    if (!o || !name) return;
    wchar_t w[128];
    if (MultiByteToWideChar(CP_UTF8, 0, name, -1, w, 128) > 0) { w[127] = 0; o->SetName(w); }
}

bool IsDeviceRemovedHr(HRESULT hr)
{
    return hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET || hr == DXGI_ERROR_DEVICE_HUNG;
}

const char* RemovedReasonName(HRESULT hr)
{
    switch (hr) {
    case DXGI_ERROR_DEVICE_HUNG: return "DEVICE_HUNG";
    case DXGI_ERROR_DEVICE_REMOVED: return "DEVICE_REMOVED";
    case DXGI_ERROR_DEVICE_RESET: return "DEVICE_RESET";
    case DXGI_ERROR_DRIVER_INTERNAL_ERROR: return "DRIVER_INTERNAL_ERROR";
    case DXGI_ERROR_INVALID_CALL: return "INVALID_CALL";
    case E_OUTOFMEMORY: return "E_OUTOFMEMORY";
    default: return "other";
    }
}

const char* FormatName(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R32G32B32A32_TYPELESS: return "R32G32B32A32_TYPELESS";
    case DXGI_FORMAT_R32G32B32A32_FLOAT: return "R32G32B32A32_FLOAT";
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return "R16G16B16A16_TYPELESS";
    case DXGI_FORMAT_R16G16B16A16_FLOAT: return "R16G16B16A16_FLOAT";
    case DXGI_FORMAT_R32G32_TYPELESS: return "R32G32_TYPELESS";
    case DXGI_FORMAT_R32G32_FLOAT: return "R32G32_FLOAT";
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: return "R10G10B10A2_TYPELESS";
    case DXGI_FORMAT_R10G10B10A2_UNORM: return "R10G10B10A2_UNORM";
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: return "R8G8B8A8_TYPELESS";
    case DXGI_FORMAT_R8G8B8A8_UNORM: return "R8G8B8A8_UNORM";
    case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return "R8G8B8A8_UNORM_SRGB";
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: return "B8G8R8A8_TYPELESS";
    case DXGI_FORMAT_B8G8R8A8_UNORM: return "B8G8R8A8_UNORM";
    case DXGI_FORMAT_R16G16_TYPELESS: return "R16G16_TYPELESS";
    case DXGI_FORMAT_R16G16_FLOAT: return "R16G16_FLOAT";
    case DXGI_FORMAT_R32_TYPELESS: return "R32_TYPELESS";
    case DXGI_FORMAT_R32_FLOAT: return "R32_FLOAT";
    case DXGI_FORMAT_R16_TYPELESS: return "R16_TYPELESS";
    case DXGI_FORMAT_R16_FLOAT: return "R16_FLOAT";
    case DXGI_FORMAT_R8_TYPELESS: return "R8_TYPELESS";
    case DXGI_FORMAT_R8_UNORM: return "R8_UNORM";
    default: return "fmt";
    }
}

D3D12_RESOURCE_DESC TexDesc(uint32_t w, uint32_t h, DXGI_FORMAT fmt, D3D12_RESOURCE_FLAGS flags)
{
    D3D12_RESOURCE_DESC d = {};
    d.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    d.Width = w; d.Height = h; d.DepthOrArraySize = 1; d.MipLevels = 1;
    d.Format = fmt; d.SampleDesc.Count = 1;
    d.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
    d.Flags = flags;
    return d;
}

double AllocMB(const D3D12_RESOURCE_DESC& d)
{
    if (!g_gpu.d12) return 0;
    D3D12_RESOURCE_ALLOCATION_INFO ai = g_gpu.d12->GetResourceAllocationInfo(0, 1, &d);
    return ai.SizeInBytes == UINT64_MAX ? 0.0 : ai.SizeInBytes / (1024.0 * 1024.0);
}

// --- device creation helpers --------------------------------------------------------------------------------------
// 0 = ok, else the RT_STATUS_* the device misses. Logs the values.
int32_t CheckFeatures(ID3D12Device5* dev, int& smOut, int& rtTierOut)
{
    D3D12_FEATURE_DATA_D3D12_OPTIONS5 o5 = {};
    rtTierOut = SUCCEEDED(dev->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &o5, sizeof(o5))) ? (int)o5.RaytracingTier : 0;
    // Ask for 6.6; an older runtime that does not know 6.6 returns E_INVALIDARG: step down to find what it has.
    const D3D_SHADER_MODEL ask[] = {D3D_SHADER_MODEL_6_6, D3D_SHADER_MODEL_6_5, D3D_SHADER_MODEL_6_4, D3D_SHADER_MODEL_6_0};
    smOut = 0;
    for (D3D_SHADER_MODEL a : ask) {
        D3D12_FEATURE_DATA_SHADER_MODEL sm = {a};
        if (SUCCEEDED(dev->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &sm, sizeof(sm)))) { smOut = (int)sm.HighestShaderModel; break; }
    }
    if (rtTierOut < (int)D3D12_RAYTRACING_TIER_1_1) return RT_STATUS_NO_DXR11;
    if (smOut < (int)D3D_SHADER_MODEL_6_6) return RT_STATUS_NO_SM66;
    return 0;
}

// Auto-breadcrumbs and page-fault data on; breadcrumb context strings as well when the settings object offers
// ID3D12DeviceRemovedExtendedDataSettings1 (the report prints the context strings that lie next to the stopping operation).
void EnableDred(ID3D12DeviceRemovedExtendedDataSettings* s, const char* where)
{
    if (!s) return;
    s->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
    s->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
    ComPtr<ID3D12DeviceRemovedExtendedDataSettings1> s1;
    const bool contexts = SUCCEEDED(s->QueryInterface(IID_PPV_ARGS(&s1))) && s1;
    if (contexts) s1->SetBreadcrumbContextEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
    Log("DRED breadcrumbs + page faults enabled, breadcrumb contexts %s (%s)", contexts ? "on" : "not offered by this runtime", where);
}

// ---- opt-in debug layer ------------------------------------------------------------------------------------------
const char* SeverityName(D3D12_MESSAGE_SEVERITY s)
{
    switch (s) {
    case D3D12_MESSAGE_SEVERITY_CORRUPTION: return "CORRUPTION";
    case D3D12_MESSAGE_SEVERITY_ERROR: return "ERROR";
    case D3D12_MESSAGE_SEVERITY_WARNING: return "WARNING";
    case D3D12_MESSAGE_SEVERITY_INFO: return "INFO";
    default: return "MESSAGE";
    }
}
// ID3D12InfoQueue1 callback (any thread). Per message id: the first 5, then every 100th (with the count).
void __stdcall OnD3D12Message(D3D12_MESSAGE_CATEGORY, D3D12_MESSAGE_SEVERITY sev, D3D12_MESSAGE_ID id, const char* desc, void*)
{
    uint32_t n;
    {
        std::lock_guard<std::mutex> l(g_msgMx);
        MsgCount* m = nullptr;
        for (int i = 0; i < g_msgUsed; ++i) if (g_msgCounts[i].id == (int)id) { m = &g_msgCounts[i]; break; }
        if (!m && g_msgUsed < (int)(sizeof(g_msgCounts) / sizeof(g_msgCounts[0]))) { m = &g_msgCounts[g_msgUsed++]; m->id = (int)id; m->n = 0; }
        n = m ? ++m->n : ++g_msgOther;
    }
    if (n > 5 && (n % 100) != 0) return;
    char text[880];
    snprintf(text, sizeof(text), "%s", desc ? desc : "");
    if (n > 5) Log("D3D12 %s: [id %d, %u times] %s", SeverityName(sev), (int)id, n, text);
    else Log("D3D12 %s: [id %d] %s", SeverityName(sev), (int)id, text);
}
// On the device factory, before CreateDevice. false = not enabled (logged).
bool EnableDebugLayer(ID3D12DeviceFactory* fac, const char* dir)
{
    char path[MAX_PATH * 2];
    snprintf(path, sizeof(path), "%sD3D12SDKLayers.dll", dir);   // dir ends with a backslash (ResolveAgility)
    DWORD a = GetFileAttributesA(path);
    if (a == INVALID_FILE_ATTRIBUTES || (a & FILE_ATTRIBUTE_DIRECTORY)) {
        Log("D3D12 debug layer requested, but %s is missing (it must be the 1.616.0 one, next to D3D12Core.dll): continuing without it", path);
        return false;
    }
    ComPtr<ID3D12Debug> dbg;
    HRESULT hr = fac->GetConfigurationInterface(CLSID_D3D12Debug, IID_PPV_ARGS(&dbg));
    if (FAILED(hr) || !dbg) {
        Log("D3D12 debug layer: the device factory has no debug interface (0x%08lx): continuing without it", (unsigned long)hr);
        return false;
    }
    dbg->EnableDebugLayer();
    bool gbv = false;
    if (g_debugMode >= 2) {
        ComPtr<ID3D12Debug1> d1;
        if (SUCCEEDED(dbg.As(&d1)) && d1) { d1->SetEnableGPUBasedValidation(TRUE); gbv = true; }
        else Log("D3D12 debug layer: no ID3D12Debug1: GPU-based validation not available");
    }
    Log("D3D12 debug layer enabled on this device factory only%s", gbv ? ", GPU-based validation on" : "");
    return true;
}

ComPtr<ID3D12Device5> CreateAgilityDevice(IUnknown* adapter, const char* dir, bool dred, bool& debugOn)
{
    ComPtr<ID3D12Device5> dev;
    debugOn = false;
    if (!dir || !dir[0]) {
        Log("Agility: no SDK folder, using the OS D3D12 runtime");
        if (g_debugMode) Log("D3D12 debug layer: only on the Agility device factory (the OS-runtime switch is process-wide): not enabled");
        return dev;
    }
    typedef HRESULT(WINAPI * PFN_GetInterface)(REFCLSID, REFIID, void**);
    HMODULE d3d12 = GetModuleHandleW(L"d3d12.dll");
    if (!d3d12) d3d12 = LoadLibraryW(L"d3d12.dll");
    auto getInterface = d3d12 ? (PFN_GetInterface)(void*)GetProcAddress(d3d12, "D3D12GetInterface") : nullptr;
    if (!getInterface) { Log("Agility: D3D12GetInterface not exported (OS too old), using the OS runtime"); return dev; }
    ComPtr<ID3D12SDKConfiguration1> cfg;
    HRESULT hr = getInterface(CLSID_D3D12SDKConfiguration, IID_PPV_ARGS(&cfg));
    if (FAILED(hr)) { Log("Agility: no ID3D12SDKConfiguration1 (0x%08lx), using the OS runtime", (unsigned long)hr); return dev; }
    // Attempt 0 with the debug layer when requested; if that device cannot be created (layer DLL refused), attempt 1 without.
    for (int attempt = 0; attempt < 2; ++attempt) {
        ComPtr<ID3D12DeviceFactory> fac;
        hr = cfg->CreateDeviceFactory(616, dir, IID_PPV_ARGS(&fac));
        if (FAILED(hr)) { Log("Agility: CreateDeviceFactory(616, \"%s\") failed 0x%08lx", dir, (unsigned long)hr); return dev; }
        // Default factory flags (NONE): the new device is independent of every existing device (FSR 4's included).
        if (dred) {
            ComPtr<ID3D12DeviceRemovedExtendedDataSettings> ds;
            if (SUCCEEDED(fac->GetConfigurationInterface(CLSID_D3D12DeviceRemovedExtendedData, IID_PPV_ARGS(&ds))))
                EnableDred(ds.Get(), "this device factory only");
            else
                Log("DRED: the device factory has no DRED settings interface");
        }
        const bool layer = attempt == 0 && g_debugMode > 0 && EnableDebugLayer(fac.Get(), dir);
        hr = fac->CreateDevice(adapter, D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&dev));
        if (SUCCEEDED(hr)) { debugOn = layer; return dev; }
        dev.Reset();
        if (!layer) { Log("Agility: CreateDevice failed 0x%08lx", (unsigned long)hr); return dev; }
        Log("D3D12 debug layer: CreateDevice with the layer failed 0x%08lx: continuing without it", (unsigned long)hr);
    }
    return dev;
}

ComPtr<ID3D12Device5> CreateInboxDevice(IUnknown* adapter, bool dred)
{
    ComPtr<ID3D12Device5> dev;
    if (dred) {
        ComPtr<ID3D12DeviceRemovedExtendedDataSettings> ds;
        if (SUCCEEDED(D3D12GetDebugInterface(IID_PPV_ARGS(&ds)))) EnableDred(ds.Get(), "process-wide: OS runtime path");
    }
    HRESULT hr = D3D12CreateDevice(adapter, D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&dev));
    if (FAILED(hr)) { Log("D3D12CreateDevice (OS runtime) failed 0x%08lx", (unsigned long)hr); dev.Reset(); }
    return dev;
}

bool ShareFence(ID3D12Fence* f12, ComPtr<ID3D11Fence>& f11, const char* what)
{
    HANDLE h = nullptr;
    HRESULT hr = g_gpu.d12->CreateSharedHandle(f12, nullptr, GENERIC_ALL, nullptr, &h);
    if (FAILED(hr) || !h) { Log("interop: CreateSharedHandle(%s fence) failed 0x%08lx", what, (unsigned long)hr); return false; }
    hr = g_gpu.d11->OpenSharedFence(h, IID_PPV_ARGS(&f11));
    CloseHandle(h);
    if (FAILED(hr)) { Log("interop: D3D11 OpenSharedFence(%s) failed 0x%08lx", what, (unsigned long)hr); return false; }
    return true;
}

// D3D11 timer resolve (render thread). true when this slot/stage now holds a resolved value.
bool D11Resolve(int slot, int stage)
{
    D11Tm& t = g_tm[slot][stage];
    if (t.state != 2 || !g_gpu.ctx11) return t.state == 3;
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj = {};
    UINT64 a = 0, b = 0;
    ID3D11DeviceContext4* c = g_gpu.ctx11.Get();
    if (c->GetData(t.dj.Get(), &dj, sizeof(dj), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;
    if (c->GetData(t.t0.Get(), &a, sizeof(a), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;
    if (c->GetData(t.t1.Get(), &b, sizeof(b), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;
    t.ms = (dj.Disjoint || !dj.Frequency || b < a) ? -1.f : (float)((double)(b - a) * 1000.0 / (double)dj.Frequency);
    t.state = 3;
    if (t.ms >= 0.f) {
        std::lock_guard<std::timed_mutex> l(g_histMx);
        StageHist& h = g_hist[stage];
        h.last = t.ms;
        h.hist[h.i] = t.ms; h.i = (h.i + 1) % kAvg; if (h.n < kAvg) ++h.n;
    }
    return true;
}
} // namespace

Gpu& G() { return g_gpu; }

bool n1::DevicePresent() { return g_present.load() && !g_removed.load(); }
bool DeviceHealthy() { return n1::DevicePresent(); }

// ---------------------------------------------------------------------------------------------------------------------
bool n1::DeviceCreate(void* d11Resource, uint32_t initFlags, const char* agilityDirA)
{
    Gpu& g = g_gpu;
    if (g_present.load()) return true;
    if (!d11Resource) { Fail(RT_STATUS_NO_INTEROP, "INIT event without a D3D11 resource (data = null)"); return false; }

    // 1. Unity's D3D11 device from the resource, its 11.4/11.5 interfaces and the immediate context.
    ComPtr<ID3D11Device> dev11;
    reinterpret_cast<ID3D11Resource*>(d11Resource)->GetDevice(&dev11);
    if (!dev11) { Fail(RT_STATUS_NO_INTEROP, "ID3D11Resource::GetDevice returned null"); return false; }
    HRESULT hr = dev11.As(&g.d11);
    if (FAILED(hr)) { Fail(RT_STATUS_NO_INTEROP, "Unity's device has no ID3D11Device5 (0x%08lx): Windows 10 1703+ needed", (unsigned long)hr); return false; }
    ComPtr<ID3D11DeviceContext> c11;
    g.d11->GetImmediateContext(&c11);
    hr = c11 ? c11.As(&g.ctx11) : E_NOINTERFACE;
    if (FAILED(hr)) { Fail(RT_STATUS_NO_INTEROP, "no ID3D11DeviceContext4 (0x%08lx)", (unsigned long)hr); g.d11.Reset(); return false; }

    // 2. The adapter of the D3D11 device: our device must be on the same GPU.
    ComPtr<IDXGIDevice> dxgiDev;
    ComPtr<IDXGIAdapter> ad;
    ComPtr<IDXGIAdapter3> ad3;
    if (FAILED(g.d11.As(&dxgiDev)) || FAILED(dxgiDev->GetAdapter(&ad)) || FAILED(ad.As(&ad3))) {
        Fail(RT_STATUS_NO_INTEROP, "no IDXGIAdapter3 behind Unity's D3D11 device"); return false;
    }
    DXGI_ADAPTER_DESC1 ad1 = {};
    ad3->GetDesc1(&ad1);
    Utf8(ad1.Description, g.adapterName, sizeof(g.adapterName));
    // Multi-GPU PCs (e.g. an integrated or second GPU next to the gaming one): never the default adapter. Re-resolve Unity's
    // adapter LUID through a fresh DXGI 1.4 factory (EnumAdapterByLuid) and create the D3D12 device on exactly that adapter;
    // the adapter object of Unity's own (possibly DXGI 1.0/1.1) factory is the fallback. The LUID check below stays.
    ComPtr<IDXGIAdapter1> adByLuid;
    {
        ComPtr<IDXGIFactory4> f4;
        HRESULT fh = CreateDXGIFactory2(0, IID_PPV_ARGS(&f4));
        if (SUCCEEDED(fh)) fh = f4->EnumAdapterByLuid(ad1.AdapterLuid, IID_PPV_ARGS(&adByLuid));
        if (FAILED(fh)) { adByLuid.Reset(); Log("INIT: EnumAdapterByLuid failed 0x%08lx, using the D3D11 device's adapter object", (unsigned long)fh); }
    }
    IUnknown* target = adByLuid ? static_cast<IUnknown*>(adByLuid.Get()) : static_cast<IUnknown*>(ad3.Get());

    // 3. Our D3D12 device: Agility SDK 616 factory first, OS runtime as fallback; first one with DXR 1.1 + SM 6.6 wins.
    const bool dred = (initFlags & RT_INIT_DRED) != 0;
    int32_t why = RT_STATUS_NO_DEVICE;
    for (int pass = 0; pass < 2 && !g.d12; ++pass) {
        bool debugOn = false;
        ComPtr<ID3D12Device5> d = pass == 0 ? CreateAgilityDevice(target, agilityDirA, dred, debugOn) : CreateInboxDevice(target, dred);
        if (!d) continue;
        int sm = 0, tier = 0;
        int32_t miss = CheckFeatures(d.Get(), sm, tier);
        Log("%s device: shader model %d.%d, ray tracing tier %d.%d%s", pass == 0 ? "Agility 616" : "OS runtime",
            sm >> 4, sm & 15, tier / 10, tier % 10, miss ? " - not enough" : "");
        if (miss) { why = miss; continue; }
        g.d12 = d;
        g.agility = pass == 0;
        g_debugActive = debugOn;
    }
    if (!g.d12) {
        Fail(why, why == RT_STATUS_NO_DXR11 ? "the GPU/driver has no DXR 1.1 (ray tracing tier 1.1) for %s"
                  : why == RT_STATUS_NO_SM66 ? "the D3D12 runtime/driver reports shader model < 6.6 for %s"
                                             : "D3D12 device creation failed (Agility and OS runtime) for %s", g.adapterName);
        g.ctx11.Reset(); g.d11.Reset();
        return false;
    }
    LUID l12 = g.d12->GetAdapterLuid();
    if (l12.LowPart != ad1.AdapterLuid.LowPart || l12.HighPart != ad1.AdapterLuid.HighPart) {
        Fail(RT_STATUS_NO_INTEROP, "D3D12 device is on another adapter than Unity's D3D11 device");
        g.d12.Reset(); g.ctx11.Reset(); g.d11.Reset();
        return false;
    }
    Name(g.d12.Get(), "ToastRT device");
    if (g_debugActive) {   // every debug-layer message into our log (rate-limited per id in OnD3D12Message)
        ComPtr<ID3D12InfoQueue1> iq;
        HRESULT ih = g.d12.As(&iq);
        if (SUCCEEDED(ih) && iq) ih = iq->RegisterMessageCallback(OnD3D12Message, D3D12_MESSAGE_CALLBACK_FLAG_NONE, nullptr, &g_infoCookie);
        if (SUCCEEDED(ih) && iq) {
            g_infoQ = iq;
            Log("D3D12 debug layer: messages go to this log as \"D3D12 <severity>: [id] text\" (per id: first 5, then every 100th)");
        } else {
            Log("D3D12 debug layer: no ID3D12InfoQueue1 callback (0x%08lx): messages only in the debugger output", (unsigned long)ih);
        }
    } else if (g_debugMode && !g.agility) {
        Log("D3D12 debug layer: not enabled (the device came from the OS runtime, where the switch would be process-wide)");
    }
    {
        std::lock_guard<std::mutex> lk(g_adapterMx);
        g.adapter = ad3;
    }

    // 4. One direct queue.
    D3D12_COMMAND_QUEUE_DESC qd = {};
    qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    qd.Priority = D3D12_COMMAND_QUEUE_PRIORITY_NORMAL;
    hr = g.d12->CreateCommandQueue(&qd, IID_PPV_ARGS(&g.queue));
    if (FAILED(hr)) { Fail(RT_STATUS_NO_DEVICE, "CreateCommandQueue failed 0x%08lx", (unsigned long)hr); n1::DeviceDestroy(); return false; }
    Name(g.queue.Get(), "ToastRT direct queue");
    if (FAILED(g.queue->GetTimestampFrequency(&g.timestampFreq))) g.timestampFreq = 0;

    // 5. The shared fence (see the fence notes at the top) + the CPU wait event.
    hr = g.d12->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&g.fence12));
    if (FAILED(hr)) { Fail(RT_STATUS_NO_INTEROP, "CreateFence(SHARED) failed 0x%08lx", (unsigned long)hr); n1::DeviceDestroy(); return false; }
    Name(g.fence12.Get(), "ToastRT shared fence");
    if (!ShareFence(g.fence12.Get(), g.fence11, "shared")) {
        Fail(RT_STATUS_NO_INTEROP, "the shared fence could not be opened in D3D11"); n1::DeviceDestroy(); return false;
    }
    g.fenceValue = 0;
    g_last11 = g_last12 = g_waited11 = g_waited12 = 0;
    if (!g_event) g_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!g_event) { Fail(RT_STATUS_NO_DEVICE, "CreateEvent failed %lu", (unsigned long)GetLastError()); n1::DeviceDestroy(); return false; }

    // 6. One-shot allocator + list (closed until OneShotBegin).
    hr = g.d12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&g_osAlloc));
    if (SUCCEEDED(hr)) hr = g.d12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, g_osAlloc.Get(), nullptr, IID_PPV_ARGS(&g_osList));
    if (SUCCEEDED(hr)) hr = g_osList->Close();
    if (FAILED(hr)) { Fail(RT_STATUS_NO_DEVICE, "one-shot command list creation failed 0x%08lx", (unsigned long)hr); n1::DeviceDestroy(); return false; }
    Name(g_osList.Get(), "ToastRT one-shot");
    g_osOpen = false;

    g_removed.store(false);
    g_present.store(true);

    // 7. Interop probe: a small shared texture with UAV must open in D3D11 now (in the menu), not first in a raid.
    {
        InteropTexture probe;
        if (!CreateInteropTexture(probe, 16, 16, DXGI_FORMAT_R8G8B8A8_TYPELESS, true, "interop probe")) {
            Fail(RT_STATUS_NO_INTEROP, "a D3D12 shared texture could not be opened in D3D11 on \"%s\" (see the lines above)", g.adapterName);
            n1::DeviceDestroy();
            return false;
        }
    }

    double used = 0, budget = 0;
    VramQuery(used, budget);
    char luid[32];
    snprintf(luid, sizeof(luid), "%08lx:%08lx", (unsigned long)ad1.AdapterLuid.HighPart, (unsigned long)ad1.AdapterLuid.LowPart);
    Log("INIT device: \"%s\" (vendor 0x%04x, LUID %s, %llu MB dedicated), D3D11 FL 0x%x, Agility SDK 616: %s, "
        "timestamps %llu Hz, DRED %s, VRAM used %.0f / budget %.0f MB",
        g.adapterName, (unsigned)ad1.VendorId, luid, (unsigned long long)(ad1.DedicatedVideoMemory >> 20),
        (unsigned)g.d11->GetFeatureLevel(), g.agility ? "yes" : "no (OS runtime)", (unsigned long long)g.timestampFreq,
        dred ? "on" : "off", used, budget);
    return true;
}

void n1::DeviceDestroy()
{
    Gpu& g = g_gpu;
    g_present.store(false);
    if (g_infoQ) { g_infoQ->UnregisterMessageCallback(g_infoCookie); g_infoQ.Reset(); g_infoCookie = 0; }
    g_debugActive = false;
    for (auto& row : g_tm) for (auto& t : row) { t.dj.Reset(); t.t0.Reset(); t.t1.Reset(); t.state = 0; t.ms = -1.f; }
    g_osList.Reset(); g_osAlloc.Reset(); g_osOpen = false;
    g.fence11.Reset(); g.fence12.Reset();
    g.queue.Reset();
    g.d12.Reset();
    g.ctx11.Reset(); g.d11.Reset();
    {
        std::lock_guard<std::mutex> lk(g_adapterMx);
        g.adapter.Reset();
    }
    g.fenceValue = 0; g.timestampFreq = 0; g.agility = false; g.adapterName[0] = 0;
    g_last11 = g_last12 = g_waited11 = g_waited12 = 0;
    if (g_event) { CloseHandle(g_event); g_event = nullptr; }
}

bool CheckDeviceLost()
{
    if (g_removed.load()) return true;
    if (!g_gpu.d12) return false;
    HRESULT hr = g_gpu.d12->GetDeviceRemovedReason();
    if (hr == S_OK) return false;
    g_removed.store(true);
    Log("D3D12 device removed: reason 0x%08lx (%s)", (unsigned long)hr, RemovedReasonName(hr));
    DeviceLossReport(g_gpu.d12.Get(), "ToastRT device");
    Fail(RT_STATUS_DEVICE_LOST, "our D3D12 device was removed: 0x%08lx (%s); FSR 4 runs on its own device or fails over to one",
         (unsigned long)hr, RemovedReasonName(hr));
    return true;
}

void n1::SetDebugLayer(int mode) { g_debugMode = mode < 0 ? 0 : mode > 2 ? 2 : mode; }

// --- fences (monotonic values: see the notes at the top) ---------------------------------------------------------------
uint64_t Signal11()
{
    Gpu& g = g_gpu;
    if (!g.ctx11 || !g.fence11) return 0;
    if (g_last12 > g_waited11) {
        TlD11Fence(TLK_WAIT11_B, g_last12);                                       // timeline
        g.ctx11->Wait(g.fence11.Get(), g_last12); g_waited11 = g_last12;
        TlD11Fence(TLK_WAIT11_E, g_last12);                                       // timeline
    }
    uint64_t v = ++g.fenceValue;
    TlD11Fence(TLK_SIG11, v);                                                     // timeline
    g.ctx11->Signal(g.fence11.Get(), v);
    g.ctx11->Flush();
    g_last11 = v;
    return v;
}

void Wait12(uint64_t v)
{
    Gpu& g = g_gpu;
    if (!v || !g.queue || !g.fence12) return;
    if (v > g.fenceValue) { Log("Wait12(%llu): value never signalled: not queued", (unsigned long long)v); return; }
    if (v <= g_waited12) return;
    g.queue->Wait(g.fence12.Get(), v);
    TlD12Fence(TLK_WAIT12, v);                                                    // timeline
    g_waited12 = v;
}

uint64_t Signal12()
{
    Gpu& g = g_gpu;
    if (!g.queue || !g.fence12) return 0;
    if (g_last11 > g_waited12) { g.queue->Wait(g.fence12.Get(), g_last11); g_waited12 = g_last11; TlD12Fence(TLK_WAIT12, g_last11); }   // timeline
    uint64_t v = ++g.fenceValue;
    g.queue->Signal(g.fence12.Get(), v);
    TlD12Fence(TLK_SIG12, v);                                                     // timeline
    g_last12 = v;
    return v;
}

void Wait11(uint64_t v, bool deviceOnly)
{
    Gpu& g = g_gpu;
    if (!v || !g.ctx11 || !g.fence11) return;
    if (v > g.fenceValue) { Log("Wait11(%llu): value never signalled: not queued", (unsigned long long)v); return; }
    // never wait on a value that may not come. deviceOnly (FSR on the shared device): an RT-only fatal status does not stop it.
    if (deviceOnly ? !DeviceHealthy() : !Healthy()) { LogV("Wait11(%llu) skipped: unhealthy", (unsigned long long)v); return; }
    if (v <= g_waited11) return;
    TlD11Fence(TLK_WAIT11_B, v);                                                  // timeline
    g.ctx11->Wait(g.fence11.Get(), v);
    TlD11Fence(TLK_WAIT11_E, v);                                                  // timeline
    g_waited11 = v;
}

// A second D3D12 queue of our device (Frame.cpp's async lists A/B on a COMPUTE queue) under the same rule. Before it
// signals, the queue GPU-waits for the newest value either API has signalled; after it, the direct queue GPU-waits for that
// value, so a later Signal12 (direct) can never land below it and g_last12 stays "the newest D3D12 value" for Signal11.
uint64_t Signal12Q(ID3D12CommandQueue* q, uint64_t& waitedQ)
{
    Gpu& g = g_gpu;
    if (!q || !g.fence12) return 0;
    const uint64_t need = g_last11 > g_last12 ? g_last11 : g_last12;
    if (need > waitedQ) { q->Wait(g.fence12.Get(), need); waitedQ = need; }
    uint64_t v = ++g.fenceValue;
    q->Signal(g.fence12.Get(), v);
    TlD12Fence(TLK_SIG12, v);                                                     // timeline
    g_last12 = v;
    if (g.queue && v > g_waited12) { g.queue->Wait(g.fence12.Get(), v); g_waited12 = v; TlD12Fence(TLK_WAIT12, v); }
    return v;
}

void Wait12Q(ID3D12CommandQueue* q, uint64_t& waitedQ, uint64_t v)
{
    Gpu& g = g_gpu;
    if (!v || !q || !g.fence12) return;
    if (v > g.fenceValue) { Log("Wait12Q(%llu): value never signalled: not queued", (unsigned long long)v); return; }
    if (v <= waitedQ) return;
    q->Wait(g.fence12.Get(), v);
    waitedQ = v;
}

bool WaitCpu(uint64_t v, DWORD timeoutMs)
{
    Gpu& g = g_gpu;
    if (!v) return true;
    if (v > g.fenceValue) { Log("WaitCpu(%llu): value was never signalled", (unsigned long long)v); return false; }
    ID3D12Fence* f = g.fence12.Get();
    if (!f) return false;
    auto t0 = std::chrono::steady_clock::now();
    for (;;) {
        uint64_t done = f->GetCompletedValue();
        if (done == UINT64_MAX) return !CheckDeviceLost();   // a removed device's fence reads UINT64_MAX
        if (done >= v) return true;
        DWORD spent = (DWORD)std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
        if (spent >= timeoutMs) break;
        if (FAILED(f->SetEventOnCompletion(v, g_event))) break;
        // Auto-reset event: a late signal from an earlier timed-out wait only causes one extra loop.
        WaitForSingleObject(g_event, timeoutMs - spent);
    }
    if (!CheckDeviceLost())
        Fail(RT_STATUS_DEVICE_LOST, "GPU wait timed out after %lu ms (fence value %llu, completed %llu)",
             (unsigned long)timeoutMs, (unsigned long long)v, (unsigned long long)f->GetCompletedValue());
    return false;
}

// 1.4: non-blocking: the GPU has passed D3D12 fence value v (a removed device counts as passed: the
// callers' next device check reports it). For the staged size change (Frame.cpp), which must not CPU-wait for the GPU.
bool FenceDone12(uint64_t v)
{
    if (!v) return true;
    ID3D12Fence* f = g_gpu.fence12.Get();
    if (!f) return true;
    const uint64_t done = f->GetCompletedValue();
    return done == UINT64_MAX || done >= v;
}

bool QuiesceGpu(DWORD timeoutMs)
{
    if (!g_gpu.queue) return true;
    if (g_removed.load()) return false;
    uint64_t v = Signal12();
    return WaitCpu(v, timeoutMs);
}

// --- D3D11 timers --------------------------------------------------------------------------------------------------------
void D11TimerBegin(int slot, int stage)
{
    Gpu& g = g_gpu;
    if (!g.d11 || !g.ctx11 || stage < 0 || stage >= RT_STAGE_COUNT) return;
    slot &= RT_RING - 1;
    D11Tm& t = g_tm[slot][stage];
    if (t.state == 2 && !D11Resolve(slot, stage)) LogV("D3D11 timer slot %d stage %d not ready after %d frames: dropped", slot, stage, RT_RING);
    if (!t.dj) {
        D3D11_QUERY_DESC dj = {D3D11_QUERY_TIMESTAMP_DISJOINT, 0}, ts = {D3D11_QUERY_TIMESTAMP, 0};
        if (FAILED(g.d11->CreateQuery(&dj, &t.dj)) || FAILED(g.d11->CreateQuery(&ts, &t.t0)) || FAILED(g.d11->CreateQuery(&ts, &t.t1))) {
            t.dj.Reset(); t.t0.Reset(); t.t1.Reset(); t.state = 0; return;
        }
    }
    g.ctx11->Begin(t.dj.Get());
    g.ctx11->End(t.t0.Get());
    t.state = 1;
    t.ms = -1.f;
}

void D11TimerEnd(int slot, int stage)
{
    Gpu& g = g_gpu;
    if (!g.ctx11 || stage < 0 || stage >= RT_STAGE_COUNT) return;
    D11Tm& t = g_tm[slot & (RT_RING - 1)][stage];
    if (t.state != 1) return;
    g.ctx11->End(t.t1.Get());
    g.ctx11->End(t.dj.Get());
    t.state = 2;
}

// A resolved value is handed out once (state back to idle). Otherwise a stage that is no longer timed (e.g. E2 when the
// sun wait stops firing) would return its old value at every read and keep feeding stale values into the history.
float D11TimerResultMs(int slot, int stage)
{
    if (stage < 0 || stage >= RT_STAGE_COUNT) return -1.f;
    slot &= RT_RING - 1;
    if (!D11Resolve(slot, stage)) return -1.f;
    D11Tm& t = g_tm[slot][stage];
    const float ms = t.ms;
    t.state = 0; t.ms = -1.f;
    return ms;
}

void n1::FillD11Stats(RtStats& s)
{
    // Main thread: only the history written by D11Resolve (render thread, at the slot's next Begin or a ResultMs poll).
    std::unique_lock<std::timed_mutex> l(g_histMx, std::defer_lock);
    if (!l.try_lock_for(std::chrono::milliseconds(20))) return;   // skip one stats poll rather than freeze
    for (int st = 0; st < RT_STAGE_COUNT; ++st) {
        const StageHist& h = g_hist[st];
        if (!h.n) continue;
        float sum = 0; for (int i = 0; i < h.n; ++i) sum += h.hist[i];
        s.gpuMs[st] = h.last;
        s.gpuMsAvg[st] = sum / (float)h.n;
    }
}

// --- resources -------------------------------------------------------------------------------------------------------------
// The ray-tracing device's interop texture: debug name "ToastRT <name>"; out.fmt is the requested format, so a
// TYPELESS request stays TYPELESS (Frame.cpp views its GBuffer copies through it). A removed device goes to the loss path.
bool CreateInteropTexture(InteropTexture& out, uint32_t w, uint32_t h, DXGI_FORMAT fmt, bool uav, const char* name)
{
    out = InteropTexture();
    char full[96];
    snprintf(full, sizeof(full), "ToastRT %s", name ? name : "?");
    InteropRequest rq;
    rq.d12 = g_gpu.d12.Get(); rq.d11 = g_gpu.d11.Get();
    rq.w = w; rq.h = h; rq.fmt = fmt; rq.uav = uav; rq.name = full;
    InteropPair p;
    if (!InteropPairCreate(rq, p)) {
        if (g_gpu.d12) CheckDeviceLost();   // reports and fails only when the device is really removed
        return false;
    }
    out.r12 = p.r12; out.t11 = p.t11; out.w = p.w; out.h = p.h; out.fmt = p.fmt;
    return true;
}

ComPtr<ID3D12Resource> CreateTex(uint32_t w, uint32_t h, DXGI_FORMAT fmt, bool uav, D3D12_RESOURCE_STATES init, const char* name)
{
    ComPtr<ID3D12Resource> r;
    Gpu& g = g_gpu;
    if (!g.d12 || !w || !h) return r;
    D3D12_RESOURCE_DESC d = TexDesc(w, h, fmt, uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE);
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    HRESULT hr = g.d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, init, nullptr, IID_PPV_ARGS(&r));
    if (FAILED(hr)) {
        Log("texture %s %ux%u %s: create failed 0x%08lx", name ? name : "?", w, h, FormatName(fmt), (unsigned long)hr);
        if (IsDeviceRemovedHr(hr)) CheckDeviceLost();
        r.Reset();
        return r;
    }
    Name(r.Get(), name);
    LogV("texture %s %ux%u %s: %.1f MB", name ? name : "?", w, h, FormatName(fmt), AllocMB(d));
    return r;
}

ComPtr<ID3D12Resource> CreateBuffer(uint64_t bytes, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES init,
                                    D3D12_RESOURCE_FLAGS flags, const char* name)
{
    ComPtr<ID3D12Resource> r;
    Gpu& g = g_gpu;
    if (!g.d12 || !bytes) return r;
    D3D12_RESOURCE_DESC d = {};
    d.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    d.Width = bytes; d.Height = 1; d.DepthOrArraySize = 1; d.MipLevels = 1;
    d.Format = DXGI_FORMAT_UNKNOWN; d.SampleDesc.Count = 1;
    d.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    d.Flags = flags;
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = heap;
    HRESULT hr = g.d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, init, nullptr, IID_PPV_ARGS(&r));
    if (FAILED(hr)) {
        Log("buffer %s %.1f MB (heap %d): create failed 0x%08lx", name ? name : "?", bytes / (1024.0 * 1024.0), (int)heap, (unsigned long)hr);
        if (IsDeviceRemovedHr(hr)) CheckDeviceLost();
        r.Reset();
        return r;
    }
    Name(r.Get(), name);
    LogV("buffer %s: %.2f MB (heap %d)", name ? name : "?", bytes / (1024.0 * 1024.0), (int)heap);
    return r;
}

void TrackMemory(const char* group, int64_t bytes)
{
    if (!group || !bytes) return;
    int64_t now = 0;
    {
        std::lock_guard<std::timed_mutex> l(g_memMx);
        MemGroup* m = nullptr;
        for (auto& e : g_mem) if (e.name[0] && !strncmp(e.name, group, sizeof(e.name) - 1)) { m = &e; break; }
        if (!m) for (auto& e : g_mem) if (!e.name[0]) { snprintf(e.name, sizeof(e.name), "%s", group); m = &e; break; }
        if (!m) return;
        m->bytes += bytes;
        if (m->bytes < 0) m->bytes = 0;
        now = m->bytes;
    }
    double mb = bytes / (1024.0 * 1024.0);
    if (mb >= 1.0 || mb <= -1.0) Log("memory %s %+.1f MB -> %.1f MB", group, mb, now / (1024.0 * 1024.0));
    else LogV("memory %s %+.3f MB -> %.1f MB", group, mb, now / (1024.0 * 1024.0));
}

float TrackedMB(const char* group)
{
    if (!group) return 0.f;
    std::unique_lock<std::timed_mutex> l(g_memMx, std::defer_lock);
    if (!l.try_lock_for(std::chrono::milliseconds(20))) return 0.f;   // skip rather than block the main thread
    for (auto& e : g_mem) if (e.name[0] && !strncmp(e.name, group, sizeof(e.name) - 1)) return (float)(e.bytes / (1024.0 * 1024.0));
    return 0.f;
}

bool VramQuery(double& usedMB, double& budgetMB)
{
    usedMB = budgetMB = 0;
    std::lock_guard<std::mutex> l(g_adapterMx);
    if (!g_gpu.adapter) return false;
    DXGI_QUERY_VIDEO_MEMORY_INFO mi = {};
    if (FAILED(g_gpu.adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mi))) return false;
    usedMB = mi.CurrentUsage / (1024.0 * 1024.0);
    budgetMB = mi.Budget / (1024.0 * 1024.0);
    return true;
}

void n1::LogMemorySummary(const char* when)
{
    char line[400];
    int n = snprintf(line, sizeof(line), "memory after %s:", when ? when : "?");
    {
        std::lock_guard<std::timed_mutex> l(g_memMx);
        bool any = false;
        for (auto& e : g_mem) {
            if (!e.name[0] || n >= (int)sizeof(line) - 40) continue;
            n += snprintf(line + n, sizeof(line) - n, " %s %.1f MB", e.name, e.bytes / (1024.0 * 1024.0));
            any = true;
        }
        if (!any && n < (int)sizeof(line) - 40) n += snprintf(line + n, sizeof(line) - n, " nothing tracked");
    }
    // 1.4: a staged size change repeats the PREWARM event every frame; its summary is logged when it changed
    static char s_lastPrewarm[400] = {};
    if (when && strcmp(when, "prewarm") == 0) {
        if (strcmp(s_lastPrewarm, line) == 0) return;
        snprintf(s_lastPrewarm, sizeof(s_lastPrewarm), "%s", line);
    }
    double used = 0, budget = 0;
    if (VramQuery(used, budget) && n < (int)sizeof(line) - 60)
        snprintf(line + n, sizeof(line) - n, "; VRAM used %.0f / budget %.0f MB", used, budget);
    Log("%s", line);
}

// --- one-shot list ---------------------------------------------------------------------------------------------------------
ID3D12GraphicsCommandList4* OneShotBegin()
{
    if (!Healthy() || !g_osAlloc || !g_osList) return nullptr;
    if (g_osOpen) { Log("OneShotBegin: the previous one-shot list was never submitted: discarding it"); g_osList->Close(); g_osOpen = false; }
    HRESULT hr = g_osAlloc->Reset();
    if (SUCCEEDED(hr)) hr = g_osList->Reset(g_osAlloc.Get(), nullptr);
    if (FAILED(hr)) {
        if (!CheckDeviceLost()) Fail(RT_STATUS_DISPATCH_FAILED, "one-shot list Reset failed 0x%08lx", (unsigned long)hr);
        return nullptr;
    }
    g_osOpen = true;
    return g_osList.Get();
}

bool OneShotSubmitAndWait(DWORD timeoutMs)
{
    if (!g_osOpen || !g_osList || !g_gpu.queue) return false;
    g_osOpen = false;
    HRESULT hr = g_osList->Close();
    if (FAILED(hr)) {
        if (!CheckDeviceLost()) Fail(RT_STATUS_DISPATCH_FAILED, "one-shot list Close failed 0x%08lx (invalid command recorded)", (unsigned long)hr);
        return false;
    }
    ID3D12CommandList* lists[] = {g_osList.Get()};
    g_gpu.queue->ExecuteCommandLists(1, lists);
    uint64_t v = Signal12();
    if (CheckDeviceLost()) return false;
    return WaitCpu(v, timeoutMs);
}

// --- second device (Fsr.cpp: FSR's own device) ----------------------------------------------------------------------------
// Same steps as DeviceCreate (adapter of Unity's D3D11 device re-resolved by LUID, Agility 616 factory with flags NONE = an
// independent device, OS runtime as fallback, LUID check), but only shader model 6.6 is required (no DXR) and nothing of
// G() is touched. The opt-in debug layer and DRED apply to it as to ours; debug-layer messages go to the same log.
int32_t CreateSecondDevice(ID3D11Device* d11, const char* agilityDirA, bool dred, const char* who, SecondDevice& out)
{
    out = SecondDevice();
    if (!d11) return RT_STATUS_NO_INTEROP;
    ComPtr<IDXGIDevice> dxgiDev;
    ComPtr<IDXGIAdapter> ad;
    ComPtr<IDXGIAdapter3> ad3;
    if (FAILED(d11->QueryInterface(IID_PPV_ARGS(&dxgiDev))) || FAILED(dxgiDev->GetAdapter(&ad)) || FAILED(ad.As(&ad3))) {
        Log("%s: no IDXGIAdapter3 behind Unity's D3D11 device", who);
        return RT_STATUS_NO_INTEROP;
    }
    DXGI_ADAPTER_DESC1 ad1 = {};
    ad3->GetDesc1(&ad1);
    ComPtr<IDXGIAdapter1> adByLuid;
    {
        ComPtr<IDXGIFactory4> f4;
        HRESULT fh = CreateDXGIFactory2(0, IID_PPV_ARGS(&f4));
        if (SUCCEEDED(fh)) fh = f4->EnumAdapterByLuid(ad1.AdapterLuid, IID_PPV_ARGS(&adByLuid));
        if (FAILED(fh)) adByLuid.Reset();
    }
    IUnknown* target = adByLuid ? static_cast<IUnknown*>(adByLuid.Get()) : static_cast<IUnknown*>(ad3.Get());
    int32_t why = RT_STATUS_NO_DEVICE;
    for (int pass = 0; pass < 2 && !out.d12; ++pass) {
        bool debugOn = false;
        ComPtr<ID3D12Device5> d = pass == 0 ? CreateAgilityDevice(target, agilityDirA, dred, debugOn) : CreateInboxDevice(target, dred);
        if (!d) continue;
        int sm = 0, tier = 0;
        CheckFeatures(d.Get(), sm, tier);
        const bool ok = sm >= (int)D3D_SHADER_MODEL_6_6;
        Log("%s: %s device: shader model %d.%d%s", who, pass == 0 ? "Agility 616" : "OS runtime", sm >> 4, sm & 15, ok ? "" : " - not enough");
        if (!ok) { why = RT_STATUS_NO_SM66; continue; }
        out.d12 = d;
        out.agility = pass == 0;
        out.debugOn = debugOn;
    }
    if (!out.d12) return why;
    LUID l12 = out.d12->GetAdapterLuid();
    if (l12.LowPart != ad1.AdapterLuid.LowPart || l12.HighPart != ad1.AdapterLuid.HighPart) {
        Log("%s: the D3D12 device is on another adapter than Unity's D3D11 device", who);
        out = SecondDevice();
        return RT_STATUS_NO_INTEROP;
    }
    out.adapter = ad3;
    if (out.debugOn) {
        ComPtr<ID3D12InfoQueue1> iq;
        HRESULT ih = out.d12.As(&iq);
        if (SUCCEEDED(ih) && iq) ih = iq->RegisterMessageCallback(OnD3D12Message, D3D12_MESSAGE_CALLBACK_FLAG_NONE, nullptr, &out.infoCookie);
        if (SUCCEEDED(ih) && iq) { out.infoQueue = iq; Log("%s: D3D12 debug layer messages go to this log", who); }
    }
    return RT_STATUS_OK;
}

void ReleaseSecondDevice(SecondDevice& d)
{
    if (d.infoQueue) {
        ComPtr<ID3D12InfoQueue1> iq;
        if (SUCCEEDED(d.infoQueue.As(&iq)) && iq) iq->UnregisterMessageCallback(d.infoCookie);
    }
    d = SecondDevice();
}

// --- interop textures and the device-loss report ------------------------------------------------------------------------
// One documented path: a committed texture in a DEFAULT heap with D3D12_HEAP_FLAG_SHARED, flags
// ALLOW_RENDER_TARGET | ALLOW_SIMULTANEOUS_ACCESS (+ UAV), state COMMON, an NT handle from CreateSharedHandle, opened by
// ID3D11Device1::OpenSharedResource1, the handle closed right away. Nothing is retried with other flags or formats.
bool InteropPairCreate(const InteropRequest& req, InteropPair& out)
{
    out = InteropPair();
    const char* name = req.name ? req.name : "?";
    const char* step = "format";
    HRESULT hr = S_OK;
    ComPtr<ID3D12Resource> r12;
    ComPtr<ID3D11Texture2D> t11;
    D3D12_RESOURCE_DESC desc = TexDesc(req.w, req.h, req.fmt,
        D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS |
        (req.uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE));
    do {
        if (!req.d12 || !req.d11 || !req.w || !req.h) { step = "create"; hr = E_INVALIDARG; break; }
        // 1. format: the group's numeric member must be a render target (+ typed UAV when asked); a TYPELESS format may carry
        //    ALLOW_RENDER_TARGET when a member of its group supports render targets (D3D12_RESOURCE_FLAGS).
        D3D12_FEATURE_DATA_FORMAT_SUPPORT fs = {};
        fs.Format = ConcreteFormat(req.fmt);
        hr = req.d12->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &fs, sizeof(fs));
        if (FAILED(hr)) break;
        const D3D12_FORMAT_SUPPORT1 need = (D3D12_FORMAT_SUPPORT1)(D3D12_FORMAT_SUPPORT1_RENDER_TARGET |
            (req.uav ? D3D12_FORMAT_SUPPORT1_TYPED_UNORDERED_ACCESS_VIEW : D3D12_FORMAT_SUPPORT1_NONE));
        if ((fs.Support1 & need) != need) { hr = DXGI_ERROR_UNSUPPORTED; break; }
        // 2. create
        step = "create";
        D3D12_HEAP_PROPERTIES hp = {};
        hp.Type = D3D12_HEAP_TYPE_DEFAULT;
        hr = req.d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_SHARED, &desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r12));
        if (FAILED(hr)) break;
        Name(r12.Get(), name);
        // 3. NT handle
        step = "handle";
        HANDLE h = nullptr;
        hr = req.d12->CreateSharedHandle(r12.Get(), nullptr, GENERIC_ALL, nullptr, &h);
        if (SUCCEEDED(hr) && !h) hr = E_HANDLE;
        if (FAILED(hr)) break;
        // 4. open in D3D11 (the opened texture holds its own reference: the handle is closed whatever happened)
        step = "open";
        ComPtr<ID3D11Device1> d11;
        hr = req.d11->QueryInterface(IID_PPV_ARGS(&d11));
        if (SUCCEEDED(hr)) hr = d11->OpenSharedResource1(h, IID_PPV_ARGS(&t11));
        CloseHandle(h);
        if (SUCCEEDED(hr) && !t11) hr = E_NOINTERFACE;
    } while (false);
    if (FAILED(hr)) {
        Log("interop texture %s %ux%u %s%s: %s failed 0x%08lx", name, req.w, req.h, FormatName(req.fmt), req.uav ? " +UAV" : "",
            step, (unsigned long)hr);
        return false;
    }
    const D3D12_RESOURCE_ALLOCATION_INFO ai = req.d12->GetResourceAllocationInfo(0, 1, &desc);
    out.r12 = r12; out.t11 = t11;
    out.w = req.w; out.h = req.h; out.fmt = req.fmt;
    out.bytes = ai.SizeInBytes == UINT64_MAX ? 0 : ai.SizeInBytes;
    LogV("interop texture %s %ux%u %s%s: %.1f MB", name, req.w, req.h, FormatName(req.fmt), req.uav ? " +UAV" : "",
         out.bytes / (1024.0 * 1024.0));
    return true;
}

// FLOAT for the 16- and 32-bit float-capable groups, UNORM for the 8-bit groups and R10G10B10A2 (DXGI format list).
DXGI_FORMAT ConcreteFormat(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
    case DXGI_FORMAT_R32G32B32_TYPELESS: return DXGI_FORMAT_R32G32B32_FLOAT;
    case DXGI_FORMAT_R32G32_TYPELESS: return DXGI_FORMAT_R32G32_FLOAT;
    case DXGI_FORMAT_R32_TYPELESS: return DXGI_FORMAT_R32_FLOAT;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
    case DXGI_FORMAT_R16G16_TYPELESS: return DXGI_FORMAT_R16G16_FLOAT;
    case DXGI_FORMAT_R16_TYPELESS: return DXGI_FORMAT_R16_FLOAT;
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: return DXGI_FORMAT_R10G10B10A2_UNORM;
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM;
    case DXGI_FORMAT_B8G8R8X8_TYPELESS: return DXGI_FORMAT_B8G8R8X8_UNORM;
    case DXGI_FORMAT_R8G8_TYPELESS: return DXGI_FORMAT_R8G8_UNORM;
    case DXGI_FORMAT_R8_TYPELESS: return DXGI_FORMAT_R8_UNORM;
    default: return f;
    }
}

// ---- device-loss report: collect (this file) + digest / format (Interop.h, namespace loss) -------------------------------
namespace {
// The GPU VA range of a live allocation node's object, read under a nested SEH frame of its own: the report already runs
// inside the event's guard, and a fault here (an object the runtime already tore down) only drops this one range. Guarded()
// is not used for it because it would set RT's status CRASHED, also when the report is FSR's own device's.
struct RangeCall { ID3D12Device* dev; const IUnknown* obj; uint64_t base, size; bool ok; };
thread_local RangeCall* t_range = nullptr;
void RangeBody(int)
{
    RangeCall* c = t_range;
    if (!c || !c->obj) return;
    ID3D12Resource* r = nullptr;
    if (FAILED(const_cast<IUnknown*>(c->obj)->QueryInterface(IID_PPV_ARGS(&r))) || !r) return;
    const D3D12_GPU_VIRTUAL_ADDRESS va = r->GetGPUVirtualAddress();   // 0 for textures: no range
    if (va) {
        const D3D12_RESOURCE_DESC d = r->GetDesc();
        const D3D12_RESOURCE_ALLOCATION_INFO ai = c->dev->GetResourceAllocationInfo(0, 1, &d);
        c->base = va;
        c->size = ai.SizeInBytes == UINT64_MAX ? d.Width : ai.SizeInBytes;
        c->ok = true;
    }
    r->Release();
}
bool RangeOf(const IUnknown* obj, uint64_t& base, uint64_t& size, void* user)
{
    RangeCall c{static_cast<ID3D12Device*>(user), obj, 0, 0, false};
    RangeCall* prev = t_range;
    t_range = &c;
    const int caught = SehGuardCall(RangeBody, 0);
    t_range = prev;
    if (caught || !c.ok) return false;
    base = c.base; size = c.size;
    return true;
}
void EmitLossLine(const char* line, void*) { Log("%s", line); }
} // namespace

// Newest DRED interface first (2, 1, 0); every output is read only when its call succeeds. One summary line always.
void DeviceLossReport(ID3D12Device* dev, const char* who)
{
    if (!who) who = "?";
    if (!dev) { Log("device loss (%s): no device (null): nothing to read", who); return; }
    loss::Digest d;
    d.reason = dev->GetDeviceRemovedReason();
    ComPtr<ID3D12DeviceRemovedExtendedData2> x2;
    ComPtr<ID3D12DeviceRemovedExtendedData1> x1;
    ComPtr<ID3D12DeviceRemovedExtendedData> x0;
    if (FAILED(dev->QueryInterface(IID_PPV_ARGS(&x2)))) x2.Reset();
    if (FAILED(dev->QueryInterface(IID_PPV_ARGS(&x1)))) x1.Reset();
    if (FAILED(dev->QueryInterface(IID_PPV_ARGS(&x0)))) x0.Reset();
    d.level = x2 ? 2 : x1 ? 1 : x0 ? 0 : -1;
    if (x2) d.state = (int)x2->GetDeviceState();
    if (x1) {
        D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT1 b = {};
        d.crumbsHr = x1->GetAutoBreadcrumbsOutput1(&b);
        if (SUCCEEDED(d.crumbsHr)) loss::WalkCrumbs(b.pHeadAutoBreadcrumbNode, d);
    } else if (x0) {
        D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT b = {};
        d.crumbsHr = x0->GetAutoBreadcrumbsOutput(&b);
        if (SUCCEEDED(d.crumbsHr)) loss::WalkCrumbs(b.pHeadAutoBreadcrumbNode, d);
    }
    if (x2) {
        D3D12_DRED_PAGE_FAULT_OUTPUT2 f = {};
        d.faultHr = x2->GetPageFaultAllocationOutput2(&f);
        if (SUCCEEDED(d.faultHr)) {
            d.faultVa = f.PageFaultVA; d.haveFaultFlags = true; d.faultFlags = (uint32_t)f.PageFaultFlags;
            if (d.faultVa) {
                loss::WalkAllocs(f.pHeadExistingAllocationNode, d.live, d.liveShown, d.liveTotal, d.liveCut, RangeOf, dev);
                loss::WalkAllocs(f.pHeadRecentFreedAllocationNode, d.freed, d.freedShown, d.freedTotal, d.freedCut, nullptr, nullptr);
            }
        }
    } else if (x1) {
        D3D12_DRED_PAGE_FAULT_OUTPUT1 f = {};
        d.faultHr = x1->GetPageFaultAllocationOutput1(&f);
        if (SUCCEEDED(d.faultHr) && (d.faultVa = f.PageFaultVA) != 0) {
            loss::WalkAllocs(f.pHeadExistingAllocationNode, d.live, d.liveShown, d.liveTotal, d.liveCut, RangeOf, dev);
            loss::WalkAllocs(f.pHeadRecentFreedAllocationNode, d.freed, d.freedShown, d.freedTotal, d.freedCut, nullptr, nullptr);
        }
    } else if (x0) {
        D3D12_DRED_PAGE_FAULT_OUTPUT f = {};
        d.faultHr = x0->GetPageFaultAllocationOutput(&f);
        if (SUCCEEDED(d.faultHr) && (d.faultVa = f.PageFaultVA) != 0) {
            loss::WalkAllocs(f.pHeadExistingAllocationNode, d.live, d.liveShown, d.liveTotal, d.liveCut, nullptr, nullptr);
            loss::WalkAllocs(f.pHeadRecentFreedAllocationNode, d.freed, d.freedShown, d.freedTotal, d.freedCut, nullptr, nullptr);
        }
    }
    loss::Format(d, who, EmitLossLine, nullptr);
}

} // namespace rt
