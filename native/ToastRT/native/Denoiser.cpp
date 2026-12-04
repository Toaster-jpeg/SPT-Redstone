// Denoiser.cpp - the denoiser: AMD FSR Ray Regeneration 1.2.1 driven through ffx-api. Implements the Denoiser* functions
// declared in RtInternal.h and the exports RtConfigureDenoiser and RtGetProviderName.
//
//  - The ffx loader is loaded by full path from the plugin folder (rt\): a bare-name load returns any copy of
//    amd_fidelityfx_loader_dx12.dll the process already loaded, and that copy takes providers from its own folder, which may hold
//    no denoiser (Windows LoadLibrary rules). Entry points via GetProcAddress only.
//  - Two contexts: A = INDIRECT_DIFFUSE | AMBIENT_OCCLUSION (both checkerboarded with RT_FF_CHECKERBOARD,
//    unless A runs at a reduced resolution: then DnScale fills a complete low-res input and A is not checkerboarded),
//    B = DOMINANT_LIGHT_VISIBILITY (full res). A context is created when its RT_FF_GI / RT_FF_SUN bit is first set and
//    then kept when the bit drops (no dispatch, no cost but its memory); switching back on re-uses it with a history
//    reset. It is destroyed only on a size / checkerboard / RR debug / RR validation change, RELEASE_SCENE and SHUTDOWN
//    (a context created on a full card can have its memory placed in shared system memory, which makes it many times
//    slower).
//  - Slow-state self-check (DenoiserObserve, unless RT_FF_NO_SELFCHECK): a context whose denoise time stays above its
//    threshold for 3 s is re-created once, then at most every 20 s, at most 5 times per raid; then it gives up (logged).
//  - One ::ffxDispatch per context with a hand-built pNext chain (the C++ ffx::Dispatch helper resets pNext).
//  - Every ffx return code is checked. Create/configure/destroy != OK -> Fail(RT_STATUS_CONTEXT_FAILED), dispatch != OK ->
//    Fail(RT_STATUS_DISPATCH_FAILED) (RT_STATUS_DEVICE_LOST when the device is gone), probe -> RT_STATUS_NO_RR. Pure
//    diagnostics (memory queries, provider-version query, log routing) only log.
//  - Threads: DenoiserLoad runs on the main thread inside RtInit (before INIT); RtConfigureDenoiser / RtGetProviderName /
//    DenoiserFillStats on the main thread (mutex / atomics only); everything else on Unity's render thread.
#include "RtInternal.h"
#include "Capture.h"
#include "DnScale.h"  // context A at a reduced resolution

#include "ffx_api.h"
#include "ffx_api_types.h"
#include "dx12/ffx_api_dx12.h"
#include "ffx_denoiser.h"

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <algorithm>
#include <vector>

static_assert(sizeof(FfxApiMatrix4x4) == sizeof(RtMatrix4), "RR matrices are memcpy'd from Unity Matrix4x4 memory");

namespace {
using namespace rt;

constexpr wchar_t kLoaderDll[]   = L"amd_fidelityfx_loader_dx12.dll";
constexpr wchar_t kDenoiserDll[] = L"amd_fidelityfx_denoiser_dx12.dll";
constexpr uint32_t kDebugViewRr  = 11u;      // RT_DEBUG_RR_VIEW (shaders/Bindings.hlsli): RR's own debug view is shown
constexpr float    kFp16Max      = 65504.0f;
constexpr int      kKeyFirst = FFX_API_CONFIGURE_DENOISER_KEY_CROSS_BILATERAL_NORMAL_STRENGTH;   // 1
constexpr int      kKeyLast  = FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS;     // 7

// ---- loader ----------------------------------------------------------------------------------------------------
struct FfxFns {
    PfnFfxCreateContext  create    = nullptr;
    PfnFfxDestroyContext destroy   = nullptr;
    PfnFfxConfigure      configure = nullptr;
    PfnFfxQuery          query     = nullptr;
    PfnFfxDispatch       dispatch  = nullptr;
};
FfxFns            g_ffx;
HMODULE           g_loader = nullptr;
std::atomic<bool> g_loaded{false};
bool              g_available = false;       // probe passed (render thread)
double            g_initMs = 0;              // ClockMs() at the INIT probe, for "t+ s after INIT" on context lines
uint32_t          g_debugLevel = 0xFFFFFFFFu; // ffx global debug level currently configured

std::mutex g_nameMu;
char       g_provider[128] = "none";

// ---- key-values (RtConfigureDenoiser: main thread -> render thread) --------------------------------------------
std::mutex g_kvMu;
float      g_kv[kKeyLast + 1] = {-1, -1, -1, -1, -1, -1, -1, -1};   // < 0 = AMD default
uint32_t   g_kvDirty = 0;                                           // bit k = key k changed since last apply

// ---- contexts --------------------------------------------------------------------------------------------------
struct Owned { ID3D12Pageable* p; double mb; bool heap, aliasable; };   // not a reference of ours (ffx owns it)
struct Ctx {
    const char* tag;
    ffxContext  handle = nullptr;
    uint32_t    signals = 0, cbSignals = 0, createFlags = 0, w = 0, h = 0;
    int64_t     bytes = 0;            // TrackMemory("rr") share
    uint32_t    lastFrame = 0;
    bool        haveLast = false;     // lastFrame valid (history exists)
    uint32_t    dispatches = 0;       // since creation
    uint32_t    jumps = 0;            // implicit history resets (frame index not +1)
    bool        warnedMissing = false, warnedSize = false, warnedMatrix = false;
    std::vector<Owned> owned;         // what ffx allocated through our callbacks for this context (MAXIMUM priority)
    bool        lost = false;         // the self-check could not re-create / re-place it: its signals stay undenoised
    uint32_t    lostSig = 0, lostCb = 0, lostFlags = 0, lostW = 0, lostH = 0;   // what to retry
    bool        on = false;           // its feature bit is set (contexts kept while off exist with on = false)
    bool        scope = false;        // a context of the scope view: memory group "rr-scope", creation failures are not fatal
    // Slow-state self-check (render thread). Thresholds: slow = above max(factor x best, floor) where best is the
    // best 5 s mean since creation at this size that was itself below the floor (a context created slow never sets it).
    const float floorMs, factor;
    struct Watch {
        double   winStart = 0, winSum = 0, lastSeen = 0, slowSince = 0, slowSum = 0, lastRecreate = 0, afterStart = 0, afterSum = 0;
        uint32_t winN = 0, slowN = 0, afterN = 0;
        float    best = -1.0f, before = 0.0f;
        uint32_t recreations = 0;     // per raid (reset at RELEASE_SCENE)
        bool     gaveUp = false, after = false;
    } watch;
    Ctx(const char* t, float floorMs_ = 12.0f, float factor_ = 4.0f) : tag(t), floorMs(floorMs_), factor(factor_) {}
};
Ctx g_ctxA{"A (indirect diffuse + AO)", 12.0f, 4.0f};   // typically 2-3 ms at 2293x960; the slow state is over 40 ms
Ctx g_ctxB{"B (sun visibility)", 4.0f, 4.0f};          // typically 0.1-0.6 ms
Ctx g_ctxC{"C (indirect specular)", 12.0f, 4.0f};      // reflections: only in mode "C" (rt\debug-refl-ctx.txt); no self-check
// Scope view (view 1): SA = indirect diffuse + AO at the scope's GI size, SB = sun at the scope size; SC is never created
// (no reflections in the scope) and only keeps DenoiserEnsure's bookkeeping uniform.
Ctx g_ctxSA{"SA (scope indirect diffuse + AO)", 6.0f, 4.0f};
Ctx g_ctxSB{"SB (scope sun visibility)", 3.0f, 4.0f};
Ctx g_ctxSC{"SC (scope, unused)", 12.0f, 4.0f};
struct ScopeInit { ScopeInit() { g_ctxSA.scope = g_ctxSB.scope = g_ctxSC.scope = true; } } g_scopeInit;
// The contexts of one view: a = indirect diffuse + AO (+ specular in mode A), b = sun, c = indirect specular (mode C).
// Every view has its own contexts, so its history never mixes with another camera's. View 0 = the main camera.
struct ViewCtx { Ctx* a; Ctx* b; Ctx* c; };
ViewCtx Ctxs(int view)
{
    if (view == RT_VIEW_MAIN) return ViewCtx{ &g_ctxA, &g_ctxB, &g_ctxC };
    if (view == RT_VIEW_SCOPE) return ViewCtx{ &g_ctxSA, &g_ctxSB, &g_ctxSC };
    return ViewCtx{ nullptr, nullptr, nullptr };   // no contexts for this view
}
bool IsSunCtx(const Ctx& c) { return &c == &g_ctxB || &c == &g_ctxSB; }
bool IsDiffuseCtx(const Ctx& c) { return &c == &g_ctxA; }
constexpr uint32_t kSigSpec = FFX_DENOISER_SIGNAL_INDIRECT_SPECULAR;   // reflections (context C)
constexpr uint32_t kMaxRecreations = 5;
constexpr double   kSlowForMs = 3000.0, kRetryMs = 20000.0, kWindowMs = 5000.0, kGapMs = 500.0, kAfterMs = 2000.0;
std::atomic<int64_t> g_rrBytes{0};
std::atomic<int64_t> g_rrScopeBytes{0};   // the scope view's contexts (not in RtQueryStats.rrMB)
const char* MemGroupOf(const Ctx& c) { return c.scope ? "rr-scope" : "rr"; }
std::atomic<int64_t>& BytesOf(const Ctx& c) { return c.scope ? g_rrScopeBytes : g_rrBytes; }

// Debug view overrides from DenoiserDispatchDebugView (render thread).
uint32_t               g_dbgMode = FFX_API_DENOISER_DEBUG_VIEW_MODE_OVERVIEW, g_dbgViewport = 0;
ComPtr<ID3D12Resource> g_dbgOut;
bool                   g_dbgArmed = false;

// One-shot warnings (render thread).
enum : uint32_t { W_JITTER = 1, W_DELTA = 2, W_BOUNDS = 4, W_SUNDIR = 8, W_EMISSION = 16, W_RADIUS = 32, W_DBGSIZE = 64 };
uint32_t g_warned = 0;
bool WarnOnce(uint32_t bit) { if (g_warned & bit) return false; g_warned |= bit; return true; }

// ---- residency: the denoiser's GPU memory is allocated by us (ffx allocation callbacks) ---------------------------
// Contexts created in the menu can become many times slower once the game fills the card during loading: Windows demotes
// the idle denoiser memory to shared system memory, and a heap moves as a unit. The fix uses the supported API, as AMD's
// RR sample does: ffxCreateBackendDX12AllocationCallbacksDesc hands us every committed resource and heap request.
// DEFAULT-heap memory is created not resident, set to MAXIMUM residency priority and only then made resident, so the
// priority is in effect at its first placement; the pageables are kept for the stats and for the self-check's repair
// (Evict + MakeResident re-places them). Each context gets its own aliasable heap (sharing A's heap with B's would save
// B's small heap but needs aliasing barriers between lists).
// The backend stores the callbacks in module statics with no user pointer: g_cbCtx names the context being created /
// destroyed (render thread only; null = untracked, still served). With debug-no-residency.txt = 1 no callbacks are
// passed and ffx allocates itself at NORMAL priority (for comparison).
Ctx* g_cbCtx = nullptr;
uint32_t g_cbUntracked = 0;
void CtxAdd(Ctx* c, ID3D12Pageable* p, double mb, bool heap, bool aliasable)
{
    if (!c) { if (g_cbUntracked++ < 5) Log("RR memory: allocation outside a create/destroy (%.1f MB): served, not tracked", mb); return; }
    try { c->owned.push_back(Owned{p, mb, heap, aliasable}); } catch (...) {}   // never unwind into ffx frames
}
void CtxRemove(Ctx* c, ID3D12Pageable* p)
{
    if (!c) return;
    for (size_t i = 0; i < c->owned.size(); ++i)
        if (c->owned[i].p == p) { c->owned[i] = c->owned.back(); c->owned.pop_back(); return; }
}

// Not resident -> MAXIMUM priority -> resident. Falls back to "created resident, then MAXIMUM" when the flag is refused.
template <class Create>
HRESULT CreatePrioritisedBody(bool defaultHeap, D3D12_HEAP_FLAGS flags, Create create, ID3D12Pageable** out);
// 1.4: the time ffx spends in our allocation callbacks (create + residency), summed per context creation
// (Create logs it next to the creation time: the rest is ffx's own work).
double g_cbMs = 0.0;
template <class Create>
HRESULT CreatePrioritised(bool defaultHeap, D3D12_HEAP_FLAGS flags, Create create, ID3D12Pageable** out)
{
    LARGE_INTEGER f, a, b;
    QueryPerformanceFrequency(&f); QueryPerformanceCounter(&a);
    const HRESULT hr = CreatePrioritisedBody(defaultHeap, flags, create, out);
    QueryPerformanceCounter(&b);
    g_cbMs += (double)(b.QuadPart - a.QuadPart) * 1000.0 / (double)f.QuadPart;
    return hr;
}
template <class Create>
HRESULT CreatePrioritisedBody(bool defaultHeap, D3D12_HEAP_FLAGS flags, Create create, ID3D12Pageable** out)
{
    ID3D12Device5* d = G().d12.Get();
    bool notResident = defaultHeap;
    HRESULT hr = create(flags | (notResident ? D3D12_HEAP_FLAG_CREATE_NOT_RESIDENT : D3D12_HEAP_FLAG_NONE));
    if (FAILED(hr) && notResident) { notResident = false; hr = create(flags); }
    if (FAILED(hr) || !*out) return FAILED(hr) ? hr : E_FAIL;
    D3D12_RESIDENCY_PRIORITY pr = D3D12_RESIDENCY_PRIORITY_MAXIMUM;
    HRESULT hp = d->SetResidencyPriority(1, out, &pr);
    if (notResident) {
        HRESULT hm = d->MakeResident(1, out);
        if (FAILED(hm)) { Log("RR memory: MakeResident failed 0x%08lx", (unsigned long)hm); (*out)->Release(); *out = nullptr; return hm; }
    }
    if (FAILED(hp)) Log("RR memory: SetResidencyPriority failed 0x%08lx", (unsigned long)hp);
    return S_OK;
}

// ffxCreateContext under its own SEH guard: whatever happens inside ffx, g_cbCtx is reset afterwards.
struct CreateCall { ffxCreateContextDescHeader* desc; ffxContext* handle; ffxReturnCode_t r; };
void CreateBody(void* p)
{
    CreateCall& c = *static_cast<CreateCall*>(p);
    c.r = g_ffx.create(c.handle, c.desc, nullptr);
}

ffxReturnCode_t CbAllocResource(uint32_t, D3D12_RESOURCE_STATES state, const D3D12_HEAP_PROPERTIES* hp, const D3D12_RESOURCE_DESC* rd,
                                const FfxApiResourceDescription*, const D3D12_CLEAR_VALUE* cv, ID3D12Resource** out)
{
    if (!out || !hp || !rd || !G().d12) return FFX_API_RETURN_ERROR;
    *out = nullptr;
    ID3D12Pageable* pg = nullptr;
    HRESULT hr = CreatePrioritised(hp->Type == D3D12_HEAP_TYPE_DEFAULT, D3D12_HEAP_FLAG_NONE, [&](D3D12_HEAP_FLAGS f) {
        ID3D12Resource* r = nullptr;
        HRESULT h = G().d12->CreateCommittedResource(hp, f, rd, state, cv, IID_PPV_ARGS(&r));
        pg = r;
        return h;
    }, &pg);
    if (FAILED(hr)) { Log("RR memory: resource %llux%u (heap %d) failed 0x%08lx", (unsigned long long)rd->Width, rd->Height, (int)hp->Type, (unsigned long)hr); return FFX_API_RETURN_ERROR; }
    *out = static_cast<ID3D12Resource*>(pg);
    D3D12_RESOURCE_ALLOCATION_INFO ai = G().d12->GetResourceAllocationInfo(0, 1, rd);
    CtxAdd(g_cbCtx, pg, ai.SizeInBytes == UINT64_MAX ? 0.0 : ai.SizeInBytes / 1048576.0, false, false);
    return FFX_API_RETURN_OK;
}
ffxReturnCode_t CbFreeResource(uint32_t, ID3D12Resource* r)
{
    if (r) { CtxRemove(g_cbCtx, r); r->Release(); }
    return FFX_API_RETURN_OK;
}
// Heap pool: heaps ffx frees come back here instead of being released, and later requests of the same kind (heap type,
// flags, aliasable) are served from it best-fit. A context re-created mid-raid (size / FSR change, scope mods that change
// the render size, self-check) then gets memory that is already resident at MAXIMUM priority: no new large placement on a
// full card. Grow-only: a request bigger than every pooled heap of its kind frees those (they are idle)
// and creates a new one. Released at SHUTDOWN (after the GPU is idle). Render thread only.
struct PoolHeap { ID3D12Heap* h; uint64_t size; D3D12_HEAP_TYPE type; D3D12_HEAP_FLAGS flags; bool aliasable; };
std::vector<PoolHeap> g_pool;      // idle heaps (one reference each, ours)
std::vector<PoolHeap> g_lent;      // heaps ffx holds now (the reference travels with them)
uint32_t g_poolHits = 0, g_poolMisses = 0;
double PoolMB(const std::vector<PoolHeap>& v) { double m = 0; for (const PoolHeap& e : v) m += e.size / 1048576.0; return m; }
void PoolLog(const char* why)
{
    Log("RR memory pool: %s: %zu idle heap(s) %.1f MB, %zu in use %.1f MB; requests served from the pool %u, newly created %u",
        why, g_pool.size(), PoolMB(g_pool), g_lent.size(), PoolMB(g_lent), g_poolHits, g_poolMisses);
}
void PoolRelease()
{
    for (PoolHeap& e : g_pool) if (e.h) e.h->Release();
    if (!g_pool.empty()) PoolLog("released at shutdown");
    g_pool.clear();
}

ffxReturnCode_t CbAllocHeap(uint32_t, const D3D12_HEAP_DESC* hd, bool aliasable, ID3D12Heap** out, uint64_t* start)
{
    if (!out || !hd || !G().d12) return FFX_API_RETURN_ERROR;
    *out = nullptr;
    if (start) *start = 0;
    // Best fit from the pool.
    int best = -1;
    for (int i = 0; i < (int)g_pool.size(); ++i) {
        const PoolHeap& e = g_pool[i];
        if (e.type == hd->Properties.Type && e.flags == hd->Flags && e.aliasable == aliasable && e.size >= hd->SizeInBytes &&
            (best < 0 || e.size < g_pool[best].size))
            best = i;
    }
    if (best >= 0) {
        PoolHeap e = g_pool[best];
        g_pool.erase(g_pool.begin() + best);
        try { g_lent.push_back(e); } catch (...) {}
        ++g_poolHits;
        *out = e.h;
        CtxAdd(g_cbCtx, e.h, e.size / 1048576.0, true, aliasable);
        LogV("RR memory pool: %s heap %.1f MB served from a pooled %.1f MB", aliasable ? "aliasable" : "persistent",
             hd->SizeInBytes / 1048576.0, e.size / 1048576.0);
        return FFX_API_RETURN_OK;
    }
    // Grow: the idle heaps of this kind are all too small, so release them first.
    for (size_t i = 0; i < g_pool.size();) {
        PoolHeap& e = g_pool[i];
        if (e.type == hd->Properties.Type && e.flags == hd->Flags && e.aliasable == aliasable) { e.h->Release(); g_pool.erase(g_pool.begin() + i); }
        else ++i;
    }
    ++g_poolMisses;
    ID3D12Pageable* pg = nullptr;
    HRESULT hr = CreatePrioritised(hd->Properties.Type == D3D12_HEAP_TYPE_DEFAULT, hd->Flags, [&](D3D12_HEAP_FLAGS f) {
        D3D12_HEAP_DESC d = *hd; d.Flags = f;
        ID3D12Heap* h = nullptr;
        HRESULT e = G().d12->CreateHeap(&d, IID_PPV_ARGS(&h));
        pg = h;
        return e;
    }, &pg);
    if (FAILED(hr)) { Log("RR memory: %s heap %.1f MB failed 0x%08lx", aliasable ? "aliasable" : "persistent", hd->SizeInBytes / 1048576.0, (unsigned long)hr); return FFX_API_RETURN_ERROR; }
    *out = static_cast<ID3D12Heap*>(pg);
    try { g_lent.push_back(PoolHeap{*out, hd->SizeInBytes, hd->Properties.Type, hd->Flags, aliasable}); } catch (...) {}
    CtxAdd(g_cbCtx, pg, hd->SizeInBytes / 1048576.0, true, aliasable);
    return FFX_API_RETURN_OK;
}
ffxReturnCode_t CbFreeHeap(uint32_t, ID3D12Heap* h, uint64_t, uint64_t)
{
    if (!h) return FFX_API_RETURN_OK;
    CtxRemove(g_cbCtx, h);
    for (size_t i = 0; i < g_lent.size(); ++i)
        if (g_lent[i].h == h) {
            PoolHeap e = g_lent[i];
            g_lent.erase(g_lent.begin() + i);
            try { g_pool.push_back(e); return FFX_API_RETURN_OK; } catch (...) { break; }
        }
    h->Release();   // not one of ours (or the pool could not grow): plain release
    return FFX_API_RETURN_OK;
}

// ---- helpers -------------------------------------------------------------------------------------------------
const char* CodeName(ffxReturnCode_t c)
{
    switch (c) {
    case FFX_API_RETURN_OK:                              return "OK";
    case FFX_API_RETURN_ERROR:                           return "ERROR";
    case FFX_API_RETURN_ERROR_UNKNOWN_DESCTYPE:          return "ERROR_UNKNOWN_DESCTYPE";
    case FFX_API_RETURN_ERROR_RUNTIME_ERROR:             return "ERROR_RUNTIME_ERROR";
    case FFX_API_RETURN_NO_PROVIDER:                     return "NO_PROVIDER";
    case FFX_API_RETURN_ERROR_MEMORY:                    return "ERROR_MEMORY";
    case FFX_API_RETURN_ERROR_PARAMETER:                 return "ERROR_PARAMETER";
    case FFX_API_RETURN_PROVIDER_NO_SUPPORT_NEW_DESCTYPE:return "PROVIDER_NO_SUPPORT_NEW_DESCTYPE";
    default:                                             return "unknown";
    }
}

std::string U8(const wchar_t* w)
{
    if (!w || !*w) return std::string();
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    if (n <= 1) return std::string();
    std::string s((size_t)n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w, -1, &s[0], n, nullptr, nullptr);
    s.resize((size_t)n - 1);
    return s;
}

void SetProvider(const char* name)
{
    std::lock_guard<std::mutex> lk(g_nameMu);
    snprintf(g_provider, sizeof(g_provider), "%s", (name && *name) ? name : "unknown");
}

std::string SignalNames(uint32_t s)
{
    static const struct { uint32_t bit; const char* name; } k[] = {
        {FFX_DENOISER_SIGNAL_AMBIENT_OCCLUSION, "AO"},              {FFX_DENOISER_SIGNAL_DIRECT_DIFFUSE, "direct diffuse"},
        {FFX_DENOISER_SIGNAL_DIRECT_SPECULAR, "direct specular"},   {FFX_DENOISER_SIGNAL_DOMINANT_LIGHT_VISIBILITY, "sun visibility"},
        {FFX_DENOISER_SIGNAL_INDIRECT_DIFFUSE, "indirect diffuse"}, {FFX_DENOISER_SIGNAL_INDIRECT_SPECULAR, "indirect specular"},
        {FFX_DENOISER_SIGNAL_SPECULAR_OCCLUSION, "specular occlusion"}};
    std::string out;
    for (const auto& e : k)
        if (s & e.bit) { if (!out.empty()) out += " + "; out += e.name; }
    return out.empty() ? std::string("none") : out;
}

double ClockMs()
{
    LARGE_INTEGER f, c;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&c);
    return (double)c.QuadPart * 1000.0 / (double)f.QuadPart;
}

constexpr double kMiB = 1048576.0;

// ffx-api messages (errors/warnings of the denoiser effect) -> our log. Bounded so a per-frame warning cannot flood it.
std::atomic<uint32_t> g_msgCount{0};
void FfxMessage(uint32_t type, const wchar_t* message)
{
    uint32_t n = g_msgCount.fetch_add(1);
    if (n >= 200 && (n % 1000) != 0) return;
    char buf[640];
    int len = message ? WideCharToMultiByte(CP_UTF8, 0, message, -1, buf, (int)sizeof(buf) - 1, nullptr, nullptr) : 0;
    if (len <= 0) { buf[0] = '\0'; } else { buf[sizeof(buf) - 1] = '\0'; }
    size_t l = strlen(buf);
    while (l && (buf[l - 1] == '\n' || buf[l - 1] == '\r')) buf[--l] = '\0';
    Log("RR %s: %s%s", type == FFX_API_MESSAGE_TYPE_ERROR ? "error" : "warning", buf,
        n == 199 ? "  (RR messages from here on: 1 in 1000)" : "");
}

void ConfigureLogging(bool verbose)
{
    uint32_t level = verbose ? FFX_API_CONFIGURE_GLOBALDEBUG_LEVEL_VERBOSE : FFX_API_CONFIGURE_GLOBALDEBUG_LEVEL_WARNINGS;
    if (level == g_debugLevel || !g_ffx.configure) return;
    ffxConfigureDescGlobalDebug d = {};
    d.header.type = FFX_API_CONFIGURE_DESC_TYPE_GLOBALDEBUG;
    d.effectId    = FFX_API_EFFECT_ID_DENOISER;
    d.fpMessage   = &FfxMessage;
    d.debugLevel  = level;
    ffxReturnCode_t r = g_ffx.configure(nullptr, &d.header);
    if (r != FFX_API_RETURN_OK)   // diagnostics only: RR then writes its messages to OutputDebugString
        Log("RR: message routing not accepted (code %u %s); RR messages go to OutputDebugString", (unsigned)r, CodeName(r));
    else
        LogV("RR: messages routed to the log at level %s", verbose ? "verbose" : "warnings");
    g_debugLevel = level;
}

// Provider actually serving a context (diagnostics: log only).
void QueryProviderOf(ffxContext& h, const char* tag)
{
    ffxQueryGetProviderVersion q = {};
    q.header.type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
    ffxReturnCode_t r = g_ffx.query(&h, &q.header);
    if (r == FFX_API_RETURN_OK && q.versionName) {
        SetProvider(q.versionName);
        LogV("RR context %s: provider \"%s\" id 0x%08x%08x", tag, q.versionName,
             (unsigned)(q.versionId >> 32), (unsigned)(q.versionId & 0xFFFFFFFFu));
    } else {
        Log("RR context %s: provider-version query returned code %u %s", tag, (unsigned)r, CodeName(r));
    }
}

// ---- key-values ------------------------------------------------------------------------------------------------
const char* KeyName(int key)
{
    switch (key) {
    case FFX_API_CONFIGURE_DENOISER_KEY_CROSS_BILATERAL_NORMAL_STRENGTH: return "cross-bilateral normal strength";
    case FFX_API_CONFIGURE_DENOISER_KEY_STABILITY_BIAS:                  return "stability bias";
    case FFX_API_CONFIGURE_DENOISER_KEY_MAX_RADIANCE:                    return "max radiance";
    case FFX_API_CONFIGURE_DENOISER_KEY_RADIANCE_CLIP_STD_K:             return "radiance clip std K";
    case FFX_API_CONFIGURE_DENOISER_KEY_GAUSSIAN_KERNEL_RELAXATION:      return "gaussian kernel relaxation";
    case FFX_API_CONFIGURE_DENOISER_KEY_DISOCCLUSION_THRESHOLD:          return "disocclusion threshold";
    case FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS:  return "debug-view depth bounds (max)";
    default:                                                             return "?";
    }
}

// Key 7 is a FfxApiFloatBounds {min, max}: our single float is the max (min 0). All others are one float.
bool QueryDefault(Ctx& c, int key, FfxApiFloatBounds& out)
{
    ffxQueryDescDenoiserGetDefaultKeyValue q = {};
    q.header.type = FFX_API_QUERY_DESC_TYPE_DENOISER_GET_DEFAULT_KEYVALUE;
    q.key   = (uint64_t)key;
    q.count = 1;
    float f = 0.0f;
    out = FfxApiFloatBounds{0.0f, 0.0f};
    q.data = (key == FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS) ? (void*)&out : (void*)&f;
    ffxReturnCode_t r = g_ffx.query(&c.handle, &q.header);
    if (r != FFX_API_RETURN_OK) {
        Fail(RT_STATUS_CONTEXT_FAILED, "RR context %s: default query of key %d (%s) failed: code %u %s",
             c.tag, key, KeyName(key), (unsigned)r, CodeName(r));
        return false;
    }
    if (key != FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS) out.max = f;
    return true;
}

bool ApplyKey(Ctx& c, int key, float value)
{
    if (!c.handle) return true;
    FfxApiFloatBounds b = {0.0f, value};
    if (value < 0.0f && !QueryDefault(c, key, b)) return false;   // < 0 = back to AMD's default
    float f = b.max;
    ffxConfigureDescDenoiserKeyValue d = {};
    d.header.type = FFX_API_CONFIGURE_DESC_TYPE_DENOISER_KEYVALUE;
    d.key   = (uint64_t)key;
    d.count = 1;
    d.data  = (key == FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS) ? (const void*)&b : (const void*)&f;
    ffxReturnCode_t r = g_ffx.configure(&c.handle, &d.header);
    if (r != FFX_API_RETURN_OK) {
        Fail(RT_STATUS_CONTEXT_FAILED, "RR context %s: configure key %d (%s) = %g failed: code %u %s",
             c.tag, key, KeyName(key), (double)f, (unsigned)r, CodeName(r));
        return false;
    }
    LogV("RR context %s: %s = %g%s", c.tag, KeyName(key), (double)f, value < 0.0f ? " (AMD default)" : "");
    return true;
}

// New context: every key that is not at AMD's default.
bool ApplyAllKeys(Ctx& c)
{
    float v[kKeyLast + 1];
    { std::lock_guard<std::mutex> lk(g_kvMu); memcpy(v, g_kv, sizeof(v)); }
    for (int k = kKeyFirst; k <= kKeyLast; ++k)
        if (v[k] >= 0.0f && !ApplyKey(c, k, v[k])) return false;
    return true;
}

// Before each dispatch: keys changed by RtConfigureDenoiser since the last apply, to both contexts.
bool ApplyPendingKeys()
{
    float v[kKeyLast + 1];
    uint32_t dirty;
    {
        std::lock_guard<std::mutex> lk(g_kvMu);
        dirty = g_kvDirty;
        if (!dirty) return true;
        g_kvDirty = 0;
        memcpy(v, g_kv, sizeof(v));
    }
    for (int k = kKeyFirst; k <= kKeyLast; ++k) {
        if (!(dirty & (1u << k))) continue;
        if (!ApplyKey(g_ctxA, k, v[k]) || !ApplyKey(g_ctxB, k, v[k]) ||
            !ApplyKey(g_ctxSA, k, v[k]) || !ApplyKey(g_ctxSB, k, v[k])) return false;   // the scope contexts follow the same keys
    }
    return true;
}

void LogDefaults(Ctx& c)
{
    char line[512];
    int n = snprintf(line, sizeof(line), "RR defaults:");
    for (int k = kKeyFirst; k <= kKeyLast && n > 0 && n < (int)sizeof(line); ++k) {
        FfxApiFloatBounds b;
        ffxQueryDescDenoiserGetDefaultKeyValue q = {};
        q.header.type = FFX_API_QUERY_DESC_TYPE_DENOISER_GET_DEFAULT_KEYVALUE;
        q.key = (uint64_t)k; q.count = 1;
        float f = 0.0f; b = FfxApiFloatBounds{0.0f, 0.0f};
        q.data = (k == FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS) ? (void*)&b : (void*)&f;
        ffxReturnCode_t r = g_ffx.query(&c.handle, &q.header);   // informational: a failure here is only logged
        if (r != FFX_API_RETURN_OK)
            n += snprintf(line + n, sizeof(line) - n, " [%d] n/a (code %u);", k, (unsigned)r);
        else if (k == FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS)
            n += snprintf(line + n, sizeof(line) - n, " [%d] %s %g..%g;", k, KeyName(k), (double)b.min, (double)b.max);
        else
            n += snprintf(line + n, sizeof(line) - n, " [%d] %s %g;", k, KeyName(k), (double)f);
    }
    Log("%s", line);
}

// ---- context lifetime ----------------------------------------------------------------------------------------
// The GPU must be idle on a context's resources before ffxDestroyContext. A removed device runs nothing any more, so
// destroying is safe then too. Anything else (timeout on a live device): leak rather than free memory the GPU may use.
bool SafeToDestroy()
{
    if (QuiesceGpu()) return true;
    ID3D12Device5* d = G().d12.Get();
    if (!d || FAILED(d->GetDeviceRemovedReason())) return true;
    Log("RR: GPU did not go idle: RR contexts are leaked instead of destroyed (no use-after-free)");
    return false;
}

void Untrack(Ctx& c)
{
    if (c.bytes) { TrackMemory(MemGroupOf(c), -c.bytes); BytesOf(c) -= c.bytes; c.bytes = 0; }
}

bool Destroy(Ctx& c, bool safe)
{
    if (!c.handle) return true;
    bool ok = true;
    if (safe) {
        g_cbCtx = &c;
        ffxReturnCode_t r = g_ffx.destroy(&c.handle, nullptr);
        g_cbCtx = nullptr;
        if (r != FFX_API_RETURN_OK) {
            Fail(RT_STATUS_CONTEXT_FAILED, "RR context %s: destroy failed: code %u %s", c.tag, (unsigned)r, CodeName(r));
            ok = false;
        } else {
            LogV("RR context %s destroyed (%u dispatches)", c.tag, c.dispatches);
        }
    }
    c.handle = nullptr;
    if (safe && !c.owned.empty()) Log("RR memory: context %s: %zu allocation(s) not returned at destroy", c.tag, c.owned.size());
    c.owned.clear();
    Untrack(c);
    c.signals = c.cbSignals = c.createFlags = c.w = c.h = 0;
    c.haveLast = false;
    return ok;
}

// failStatus: RT_STATUS_CONTEXT_FAILED normally; RT_STATUS_NO_RR for the INIT probe (the first fatal status wins).
// soft (self-check re-creation): an ffx create failure is logged, not fatal (RT stays on for the other signal).
bool Create(Ctx& c, uint32_t signals, uint32_t cbSignals, uint32_t flags, uint32_t w, uint32_t h,
            int32_t failStatus = RT_STATUS_CONTEXT_FAILED, bool soft = false)
{
    ID3D12Device* dev = G().d12.Get();
    if (!dev) { Fail(RT_STATUS_NO_DEVICE, "RR context %s: no D3D12 device", c.tag); return false; }

    // Expected memory before creating (logged; DXGI used/budget next to it for the VRAM picture).
    FfxApiEffectMemoryUsage expect = {};
    {
        ffxQueryDescDenoiserGetGPUMemoryUsage q = {};
        q.header.type             = FFX_API_QUERY_DESC_TYPE_DENOISER_GPU_MEMORY_USAGE;
        q.device                  = dev;
        q.maxRenderSize           = FfxApiDimensions2D{w, h};
        q.signalFlags             = signals;
        q.checkerboardSignalFlags = cbSignals;
        q.flags                   = flags;
        q.gpuMemoryUsage          = &expect;
        ffxReturnCode_t r = g_ffx.query(nullptr, &q.header);
        double used = 0, budget = 0;
        bool vram = VramQuery(used, budget);
        if (r == FFX_API_RETURN_OK)
            Log("RR context %s: expected GPU memory %.1f MB (aliasable %.1f MB) at %ux%u; VRAM %s %.0f / %.0f MB",
                c.tag, expect.totalUsageInBytes / kMiB, expect.aliasableUsageInBytes / kMiB, w, h,
                vram ? "used/budget" : "n/a", used, budget);
        else
            Log("RR context %s: memory query returned code %u %s (creating anyway)", c.tag, (unsigned)r, CodeName(r));
    }

    ffxCreateBackendDX12Desc be = {};
    be.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
    be.device      = dev;
    ffxCreateContextDescDenoiser cd = {};
    cd.header.type             = FFX_API_CREATE_CONTEXT_DESC_TYPE_DENOISER;
    cd.header.pNext            = &be.header;
    ffxCreateBackendDX12AllocationCallbacksDesc cb = {};
    cb.header.type               = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12_ALLOCATION_CALLBACKS;
    cb.pfnFfxResourceAllocator   = &CbAllocResource;
    cb.pfnFfxResourceDeallocator = &CbFreeResource;
    cb.pfnFfxHeapAllocator       = &CbAllocHeap;
    cb.pfnFfxHeapDeallocator     = &CbFreeHeap;
    const bool owned = !ResidencyDisabled();
    if (owned) be.header.pNext = &cb.header;   // chained after the backend desc, as AMD's sample
    cd.version                 = FFX_DENOISER_VERSION;
    cd.maxRenderSize           = FfxApiDimensions2D{w, h};
    cd.signalFlags             = signals;
    cd.checkerboardSignalFlags = cbSignals;
    cd.flags                   = flags;

    double t0 = ClockMs();
    g_cbMs = 0.0;                                     // allocation callback time of this creation
    ffxContext handle = nullptr;
    c.owned.clear();
    g_cbCtx = &c;
    CreateCall call{&cd.header, &handle, FFX_API_RETURN_ERROR};
    const bool clean = Guarded(&CreateBody, &call);   // a fault: Fail(CRASHED) inside Guarded, RT off
    g_cbCtx = nullptr;
    if (!clean) { c.owned.clear(); return false; }
    ffxReturnCode_t r = call.r;
    double ms = ClockMs() - t0;
    if (r != FFX_API_RETURN_OK || !handle) {
        c.owned.clear();
        if (r == FFX_API_RETURN_ERROR_RUNTIME_ERROR && CheckDeviceLost()) return false;
        if (soft) {
            Log("RR context %s: ffxCreateContext failed: code %u %s (self-check re-creation; not fatal)", c.tag, (unsigned)r, CodeName(r));
            return false;
        }
        Fail(failStatus, "RR context %s: ffxCreateContext failed: code %u %s (%ux%u, %s, checkerboard 0x%x, flags 0x%x)",
             c.tag, (unsigned)r, CodeName(r), w, h, SignalNames(signals).c_str(), cbSignals, flags);
        return false;
    }
    c.handle = handle;
    c.signals = signals; c.cbSignals = cbSignals; c.createFlags = flags; c.w = w; c.h = h;
    c.haveLast = false; c.dispatches = 0; c.jumps = 0;
    c.warnedMissing = c.warnedSize = c.warnedMatrix = false;

    // Actual memory after creating -> TrackMemory("rr"). Fallback: the expectation.
    FfxApiEffectMemoryUsage actual = {};
    {
        ffxQueryDescDenoiserGetGPUMemoryUsage q = {};
        q.header.type             = FFX_API_QUERY_DESC_TYPE_DENOISER_GPU_MEMORY_USAGE;
        q.device                  = dev;
        q.maxRenderSize           = FfxApiDimensions2D{w, h};
        q.signalFlags             = signals;
        q.checkerboardSignalFlags = cbSignals;
        q.flags                   = flags;
        q.gpuMemoryUsage          = &actual;
        ffxReturnCode_t rq = g_ffx.query(&c.handle, &q.header);
        if (rq != FFX_API_RETURN_OK) {
            Log("RR context %s: actual-memory query returned code %u %s (tracking the expectation)", c.tag, (unsigned)rq, CodeName(rq));
            actual = expect;
        }
    }
    c.bytes = (int64_t)actual.totalUsageInBytes;
    if (c.bytes) { TrackMemory(MemGroupOf(c), c.bytes); BytesOf(c) += c.bytes; }
    Log("RR context %s created: %ux%u, %s%s%s%s, %.1f MB (aliasable %.1f MB), %.0f ms, t+%.1f s after INIT; of it our allocation callbacks %.1f ms",
        c.tag, w, h, SignalNames(signals).c_str(), cbSignals ? ", checkerboard" : "",
        (flags & FFX_DENOISER_ENABLE_DEBUGGING) ? ", debugging" : "", (flags & FFX_DENOISER_ENABLE_VALIDATION) ? ", validation" : "",
        actual.totalUsageInBytes / kMiB, actual.aliasableUsageInBytes / kMiB, ms, g_initMs > 0 ? (ClockMs() - g_initMs) / 1000.0 : 0.0, g_cbMs);   // + callbacks
    if (owned) {
        double mb = 0, al = 0; uint32_t nh = 0, nr = 0;
        for (const Owned& o : c.owned) { mb += o.mb; if (o.aliasable) al += o.mb; if (o.heap) ++nh; else ++nr; }
        Log("RR memory: context %s: %u heap(s) + %u resource(s) through our callbacks, %.1f MB (aliasable %.1f MB) at MAXIMUM "
            "priority before placement; ffx reports %.1f MB%s", c.tag, nh, nr, mb, al, actual.totalUsageInBytes / kMiB,
            std::fabs(mb - actual.totalUsageInBytes / kMiB) > 4.0 ? " (DIFFERENCE: ffx allocated some memory itself)" : "");
    }
    QueryProviderOf(c.handle, c.tag);
    return ApplyAllKeys(c);
}

// ---- dispatch ---------------------------------------------------------------------------------------------------
bool FiniteMatrix(const RtMatrix4& m)
{
    for (float v : m.m) if (!std::isfinite(v)) return false;
    return true;
}

// Checks one resource RR reads or writes: present, a 2D texture, at least needW x needH (RR's own rule, with a clearer
// error message).
bool CheckTex(const Ctx& c, const char* what, ID3D12Resource* r, uint32_t needW, uint32_t needH)
{
    if (!r) {
        Fail(RT_STATUS_DISPATCH_FAILED, "RR context %s: %s is missing (DenoiserIo)", c.tag, what);
        return false;
    }
    D3D12_RESOURCE_DESC d = r->GetDesc();
    if (d.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || d.DepthOrArraySize != 1 || d.Width < needW || d.Height < needH) {
        Fail(RT_STATUS_DISPATCH_FAILED, "RR context %s: %s is %ux%u (dim %d, array %u), needs a 2D texture >= %ux%u",
             c.tag, what, (unsigned)d.Width, (unsigned)d.Height, (int)d.Dimension, (unsigned)d.DepthOrArraySize, needW, needH);
        return false;
    }
    return true;
}

FfxApiResource In(ID3D12Resource* r)  { return ffxApiGetResourceDX12(r, FFX_API_RESOURCE_STATE_COMPUTE_READ); }      // NON_PIXEL_SHADER_RESOURCE
FfxApiResource Out(ID3D12Resource* r) { return ffxApiGetResourceDX12(r, FFX_API_RESOURCE_STATE_UNORDERED_ACCESS, FFX_API_RESOURCE_USAGE_UAV); }

enum class Prep { Go, Skip, Fail };

// RR gets the projection with row 1 negated (P11 > 0, the Cauldron / AMD-sample form) for both contexts by default.
// Unity's render-to-texture projection (P11 < 0) makes RR's history wobble while the camera moves and leak light into
// occluded areas. rt\debug-rr-proj-flip.txt with first line "0" selects the Unity form (for comparison). Read once; logged.
bool RrProjFlipTest()
{
    static int s = -1;
    if (s < 0) {
        s = 1;
        const wchar_t* dir = PluginDir(); wchar_t p[MAX_PATH];
        FILE* f = (dir && swprintf(p, MAX_PATH, L"%ls\\debug-rr-proj-flip.txt", dir) > 0) ? _wfopen(p, L"rb") : nullptr;
        char line[16] = {};
        if (f) { if (!fgets(line, sizeof(line), f)) line[0] = 0; fclose(f); s = line[0] == '0' ? 0 : 1; }
        Log("RR projection: %s%s", s ? "row 1 negated (P11 > 0, default)" : "Unity render-to-texture form (P11 < 0)",
            f ? " (debug-rr-proj-flip.txt)" : "");
    }
    return s == 1;
}

// Common checks + ffxDispatchDescDenoiser (the chain head) from the frame constants. needSpec: specular albedo required
// (DOMINANT_LIGHT_VISIBILITY is set in B; A only uses the diffuse albedo, see ffx_denoiser.h).
Prep PrepareHead(Ctx& c, ffxDispatchDescDenoiser& d, ID3D12GraphicsCommandList* cl, const DenoiserIo& io,
                 const RtFrameParams& p, bool needSpec, uint32_t rw = 0, uint32_t rh = 0)   // rw x rh = RR's size (0 = frame size)
{
    if (!Healthy()) return Prep::Fail;
    if (!cl) { Fail(RT_STATUS_DISPATCH_FAILED, "RR context %s: null command list", c.tag); return Prep::Fail; }
    if (p.flags & RT_FF_NO_DENOISER) return Prep::Skip;   // history goes stale; the frame-index jump resets it on return
    if (!c.handle) {
        if (!c.warnedMissing) { c.warnedMissing = true; Log("RR context %s: dispatch without a context (flags 0x%x): skipped", c.tag, p.flags); }
        return Prep::Skip;
    }
    const uint32_t W = rw ? rw : p.width, H = rh ? rh : p.height;   // context A may run at a reduced resolution
    if (W == 0 || H == 0 || W > c.w || H > c.h) {
        if (!c.warnedSize) { c.warnedSize = true; Log("RR context %s: render size %ux%u outside the context's %ux%u: skipped until DenoiserEnsure", c.tag, W, H, c.w, c.h); }
        return Prep::Skip;
    }
    const RtFrameConstants& g = p.gpu;
    if (!FiniteMatrix(g.worldToView) || !FiniteMatrix(g.viewToClip)) {
        // RR rejects non-finite rows with an error, which would turn RT off for the session: skip this frame instead.
        if (!c.warnedMatrix) { c.warnedMatrix = true; Log("RR context %s: non-finite view/projection matrix: frame skipped, history reset", c.tag); }
        c.haveLast = false;
        return Prep::Skip;
    }
    if (!ApplyPendingKeys()) return Prep::Fail;

    if (!CheckTex(c, "linearDepth", io.linearDepth, W, H) || !CheckTex(c, "motion", io.motion, W, H) ||
        !CheckTex(c, "normals", io.normals, W, H) || !CheckTex(c, "diffuseAlbedo", io.diffuseAlbedo, W, H) ||
        (needSpec && !CheckTex(c, "specularAlbedo", io.specularAlbedo, W, H)))
        return Prep::Fail;

    d = ffxDispatchDescDenoiser{};
    d.header.type    = FFX_API_DISPATCH_DESC_TYPE_DENOISER;
    d.header.pNext   = nullptr;
    d.commandList    = cl;
    d.linearDepth    = In(io.linearDepth);
    d.motionVectors  = In(io.motion);
    d.normals        = In(io.normals);
    d.diffuseAlbedo  = In(io.diffuseAlbedo);
    d.specularAlbedo = io.specularAlbedo ? In(io.specularAlbedo) : FfxApiResource{};   // zero is allowed for A
    d.motionVectorScale = FfxApiFloatCoords3D{1.0f, 1.0f, 1.0f};   // rg = prevUV - curUV, b = prevZ - curZ

    // Jitter: NDC, computed by the C# side into gpu.jitter.xy. RR accepts [-1, 1] only.
    float jx = g.jitter.x, jy = g.jitter.y;
    if (!std::isfinite(jx) || !std::isfinite(jy) || std::fabs(jx) > 1.0f || std::fabs(jy) > 1.0f) {
        if (WarnOnce(W_JITTER)) Log("RR: jitter (%g, %g) not finite NDC in [-1,1]: clamped (check the C# jitter units)", (double)jx, (double)jy);
        jx = std::isfinite(jx) ? std::fmax(-1.0f, std::fmin(1.0f, jx)) : 0.0f;
        jy = std::isfinite(jy) ? std::fmax(-1.0f, std::fmin(1.0f, jy)) : 0.0f;
    }
    d.jitterOffsets = FfxApiFloatCoords2D{jx, jy};

    bool reset = (p.flags & RT_FF_RESET) != 0;
    float dx = g.cameraDelta.x, dy = g.cameraDelta.y, dz = g.cameraDelta.z;
    if (!std::isfinite(dx) || !std::isfinite(dy) || !std::isfinite(dz)) {
        if (WarnOnce(W_DELTA)) Log("RR: non-finite camera delta: zero + history reset");
        dx = dy = dz = 0.0f;
        reset = true;
    }
    d.cameraPositionDelta = FfxApiFloatCoords3D{dx, dy, dz};
    memcpy(&d.view, &g.worldToView, sizeof(d.view));              // Unity column-major/column-vector = RR layout: memcpy
    memcpy(&d.projection, &g.viewToClip, sizeof(d.projection));   // unjittered GPU projection
    if (RrProjFlipTest()) for (int c4 = 0; c4 < 4; ++c4) d.projection.rows[c4].y = -d.projection.rows[c4].y;   // default: row 1 of the Unity matrix negated

    float maxZ = g.gi2.y;
    // Context B (sun) covers sun shadows beyond the GI distance: max(GI distance, sun ray length).
    if (IsSunCtx(c) && std::isfinite(g.trace.y) && g.trace.y > maxZ) maxZ = g.trace.y;
    if (!std::isfinite(maxZ) || maxZ <= 0.02f) {
        if (WarnOnce(W_BOUNDS)) Log("RR: GI max distance %g unusable as the depth bound: 10000 m used", (double)maxZ);
        maxZ = 10000.0f;
    }
    // RR tests absolute linear depth against these bounds (ffx_denoiser.h: "absolute linear depth bounds"; AMD's sample
    // writes signed, negative pView.z and passes {0, 1024}). So positive bounds are right for our signed, negative view z,
    // and for +|z| with RT_CF_DEPTH_SIGN. Sky (-1e7) and anything beyond giMax pass through.
    d.linearDepthBounds = FfxApiFloatBounds{0.01f, maxZ};
    d.renderSize        = FfxApiDimensions2D{W, H};
    d.frameIndex        = g.size.w;

    if (c.haveLast && d.frameIndex != c.lastFrame + 1u && !reset) {
        ++c.jumps;
        if (c.jumps <= 5 || (c.jumps % 1000) == 0)
            LogV("RR context %s: frame index %u after %u: history reset (%u so far)", c.tag, d.frameIndex, c.lastFrame, c.jumps);
        reset = true;
    }
    if (!c.haveLast) reset = true;
    d.flags = reset ? (uint32_t)FFX_DENOISER_DISPATCH_RESET : 0u;   // albedo is sqrt-encoded: no NON_ENCODED_ALBEDO
    return Prep::Go;
}

// The debug view rides in the chain of one context: A when it exists, else B (only with ENABLE_DEBUGGING, and only while
// RR's view is on screen (debug view 11) or DenoiserDispatchDebugView armed it).
bool AddDebugView(Ctx& c, ffxDispatchDescDenoiserDebugView& dv, ffxDispatchDescHeader*& tail, const DenoiserIo& io,
                  const RtFrameParams& p)
{
    // Host = context A only, and only while debug view 11 is on screen with RT_FF_RR_DEBUG: Frame.cpp moves the RrDebug
    // texture to UNORDERED_ACCESS around DenoiserDispatchGi (list B) only. A sticky g_dbgArmed or a sun-only host would let
    // RR write a texture that is in NON_PIXEL_SHADER_RESOURCE. RR's debug view therefore needs GI on.
    bool host = IsDiffuseCtx(c) && &c == &g_ctxA;   // the main view's context A only
    if (!host || !(c.createFlags & FFX_DENOISER_ENABLE_DEBUGGING)) return false;
    if (p.gpu.mode.y != kDebugViewRr || !(p.flags & RT_FF_RR_DEBUG) || !g_dbgArmed) return false;
    ID3D12Resource* out = io.debugOut ? io.debugOut : g_dbgOut.Get();
    if (!out) return false;
    D3D12_RESOURCE_DESC od = out->GetDesc();
    if (od.Dimension != D3D12_RESOURCE_DIMENSION_TEXTURE2D || od.Width == 0 || od.Height == 0) {
        if (WarnOnce(W_DBGSIZE)) Log("RR: debug-view target is not a 2D texture: debug view off");
        return false;
    }
    dv = ffxDispatchDescDenoiserDebugView{};
    dv.header.type   = FFX_API_DISPATCH_DESC_TYPE_DENOISER_DEBUG_VIEW;
    dv.output        = Out(out);
    dv.outputSize    = FfxApiDimensions2D{(uint32_t)od.Width, od.Height};
    dv.mode          = g_dbgMode;
    dv.viewportIndex = g_dbgViewport;
    tail->pNext = &dv.header;
    tail = &dv.header;
    return true;
}

bool Submit(Ctx& c, ffxDispatchDescDenoiser& head)
{
    ffxReturnCode_t r = g_ffx.dispatch(&c.handle, &head.header);   // ::ffxDispatch semantics: our pNext chain as built
    if (r != FFX_API_RETURN_OK) {
        if (r == FFX_API_RETURN_ERROR_RUNTIME_ERROR && CheckDeviceLost()) return false;
        Fail(RT_STATUS_DISPATCH_FAILED, "RR context %s: ffxDispatch failed: code %u %s (frame %u, %ux%u)",
             c.tag, (unsigned)r, CodeName(r), head.frameIndex, head.renderSize.width, head.renderSize.height);
        return false;
    }
    if (c.dispatches == 0)
        Log("RR context %s: first dispatch, render %ux%u, frame %u, jitter (%.4f, %.4f), depth bounds %.2f..%.0f, flags 0x%x",
            c.tag, head.renderSize.width, head.renderSize.height, head.frameIndex, (double)head.jitterOffsets.x,
            (double)head.jitterOffsets.y, (double)head.linearDepthBounds.min, (double)head.linearDepthBounds.max, head.flags);
    ++c.dispatches;
    c.lastFrame = head.frameIndex;
    c.haveLast  = true;
    return true;
}

// ---- frame capture: the dispatch exactly as given to ffxDispatch -> RrRecord (only while recording) ------------------
void CapFill(rt::RrRecord* r, const Ctx& c, const ffxDispatchDescDenoiser& h, const ffxDispatchDescDenoiserAmbientOcclusion* ao,
             const ffxDispatchDescDenoiserIndirectDiffuse* gi, const ffxDispatchDescDenoiserDominantLight* dl,
             const ffxDispatchDescDenoiserDebugView* dv)
{
    if (!r) return;
    memset(r, 0, sizeof(*r));
    r->valid = 1; r->version = FFX_DENOISER_VERSION; r->maxW = c.w; r->maxH = c.h;
    r->signals = c.signals; r->cbSignals = c.cbSignals; r->createFlags = c.createFlags;
    { std::lock_guard<std::mutex> lk(g_kvMu); for (int k = 0; k <= kKeyLast && k < 8; ++k) r->kv[k] = g_kv[k]; }
    r->motionVectorScale[0] = h.motionVectorScale.x; r->motionVectorScale[1] = h.motionVectorScale.y; r->motionVectorScale[2] = h.motionVectorScale.z;
    r->jitter[0] = h.jitterOffsets.x; r->jitter[1] = h.jitterOffsets.y;
    r->cameraDelta[0] = h.cameraPositionDelta.x; r->cameraDelta[1] = h.cameraPositionDelta.y; r->cameraDelta[2] = h.cameraPositionDelta.z;
    memcpy(r->view, &h.view, sizeof(r->view)); memcpy(r->projection, &h.projection, sizeof(r->projection));
    r->depthMin = h.linearDepthBounds.min; r->depthMax = h.linearDepthBounds.max;
    r->renderWidth = h.renderSize.width; r->renderHeight = h.renderSize.height; r->frameIndex = h.frameIndex; r->flags = h.flags;
    if (ao) r->cbOriginAo = ao->signal.checkerboardOrigin;
    if (gi) r->cbOriginGi = gi->signal.checkerboardOrigin;
    if (dl) {
        r->cbOriginSun = dl->signal.checkerboardOrigin;
        r->direction[0] = dl->direction.x; r->direction[1] = dl->direction.y; r->direction[2] = dl->direction.z;
        r->emission[0] = dl->emission.x; r->emission[1] = dl->emission.y; r->emission[2] = dl->emission.z;
        r->angularRadius = dl->angularRadius;
    }
    if (dv) { r->debugOn = 1; r->debugMode = dv->mode; r->debugViewport = dv->viewportIndex; r->debugW = dv->outputSize.width; r->debugH = dv->outputSize.height; }
}

// ---- replay contexts: created through the same Create() (create desc, allocation callbacks, residency) ---------------
Ctx g_ctxRA{"replay A (indirect diffuse + AO)", 1.0e9f, 1.0f};
Ctx g_ctxRB{"replay B (sun visibility)", 1.0e9f, 1.0f};

} // namespace

namespace rt {

RrRecord* g_capRr[2] = { nullptr, nullptr };

bool RrReplayCreate(int which, const RrRecord& r)
{
    Ctx& c = which ? g_ctxRB : g_ctxRA;
    if (c.handle) Destroy(c, true);
    if (!g_available) { Log("replay: no Ray Regeneration provider (INIT probe did not pass)"); return false; }
    if (!Create(c, r.signals, r.cbSignals, r.createFlags, r.maxW, r.maxH, RT_STATUS_CONTEXT_FAILED, true)) return false;
    // Exactly the captured key-values (Create applied the live ones; < 0 = AMD default).
    for (int k = kKeyFirst; k <= kKeyLast; ++k) {
        float v = r.kv[k] < 0.0f ? -1.0f : r.kv[k];
        if (v >= 0.0f) {   // the DLL's ranges (as RtConfigureDenoiser): out of range would fail ffxConfigure (fatal)
            if (k == FFX_API_CONFIGURE_DENOISER_KEY_MAX_RADIANCE || k == FFX_API_CONFIGURE_DENOISER_KEY_RADIANCE_CLIP_STD_K) v = std::fmin(v, kFp16Max);
            else if (k == FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS) v = std::fmax(v, 0.001f);
            else v = std::fmin(v, 1.0f);
        }
        if (!ApplyKey(c, k, v)) { Destroy(c, true); return false; }
    }
    c.on = true;
    return true;
}

bool RrReplayDispatch(int which, ID3D12GraphicsCommandList* cl, const RrRecord& r, const DenoiserIo& io, ID3D12Resource* debugOut)
{
    Ctx& c = which ? g_ctxRB : g_ctxRA;
    if (!c.handle || !cl) return false;
    ffxDispatchDescDenoiser d = {};
    d.header.type    = FFX_API_DISPATCH_DESC_TYPE_DENOISER;
    d.commandList    = cl;
    d.linearDepth    = In(io.linearDepth);
    d.motionVectors  = In(io.motion);
    d.normals        = In(io.normals);
    d.diffuseAlbedo  = In(io.diffuseAlbedo);
    d.specularAlbedo = io.specularAlbedo ? In(io.specularAlbedo) : FfxApiResource{};
    d.motionVectorScale   = FfxApiFloatCoords3D{r.motionVectorScale[0], r.motionVectorScale[1], r.motionVectorScale[2]};
    d.jitterOffsets       = FfxApiFloatCoords2D{r.jitter[0], r.jitter[1]};
    d.cameraPositionDelta = FfxApiFloatCoords3D{r.cameraDelta[0], r.cameraDelta[1], r.cameraDelta[2]};
    memcpy(&d.view, r.view, sizeof(d.view));
    memcpy(&d.projection, r.projection, sizeof(d.projection));
    d.linearDepthBounds = FfxApiFloatBounds{r.depthMin, r.depthMax};
    d.renderSize = FfxApiDimensions2D{r.renderWidth, r.renderHeight};
    d.frameIndex = r.frameIndex;
    d.flags      = r.flags;
    ffxDispatchDescDenoiserAmbientOcclusion ao = {};
    ffxDispatchDescDenoiserIndirectDiffuse gi = {};
    ffxDispatchDescDenoiserDominantLight dl = {};
    ffxDispatchDescDenoiserDebugView dv = {};
    ffxDispatchDescHeader* tail;
    if (which == 0) {
        ao.header.type = FFX_API_DISPATCH_DESC_TYPE_DENOISER_AMBIENT_OCCLUSION;
        ao.signal.input = In(io.aoIn); ao.signal.output = Out(io.aoOut); ao.signal.checkerboardOrigin = r.cbOriginAo;
        gi.header.type = FFX_API_DISPATCH_DESC_TYPE_DENOISER_INDIRECT_DIFFUSE;
        gi.signal.input = In(io.giIn); gi.signal.output = Out(io.giOut); gi.signal.checkerboardOrigin = r.cbOriginGi;
        d.header.pNext = &ao.header; ao.header.pNext = &gi.header; tail = &gi.header;
    } else {
        dl.header.type = FFX_API_DISPATCH_DESC_TYPE_DENOISER_DOMINANT_LIGHT;
        dl.signal.input = In(io.sunIn); dl.signal.output = Out(io.sunOut); dl.signal.checkerboardOrigin = r.cbOriginSun;
        dl.direction = FfxApiFloatCoords3D{r.direction[0], r.direction[1], r.direction[2]};
        dl.emission  = FfxApiFloatCoords3D{r.emission[0], r.emission[1], r.emission[2]};
        dl.angularRadius = r.angularRadius;
        d.header.pNext = &dl.header; tail = &dl.header;
    }
    if (debugOut && (c.createFlags & FFX_DENOISER_ENABLE_DEBUGGING)) {
        D3D12_RESOURCE_DESC od = debugOut->GetDesc();
        dv.header.type = FFX_API_DISPATCH_DESC_TYPE_DENOISER_DEBUG_VIEW;
        dv.output = Out(debugOut);
        dv.outputSize = FfxApiDimensions2D{(uint32_t)od.Width, od.Height};
        dv.mode = r.debugMode ? (uint32_t)FFX_API_DENOISER_DEBUG_VIEW_MODE_FULLSCREEN_VIEWPORT : (uint32_t)FFX_API_DENOISER_DEBUG_VIEW_MODE_OVERVIEW;
        dv.viewportIndex = r.debugViewport < FFX_API_DENOISER_DEBUG_VIEW_MAX_VIEWPORTS ? r.debugViewport : 0u;
        tail->pNext = &dv.header;
    }
    ffxReturnCode_t rc = g_ffx.dispatch(&c.handle, &d.header);
    if (rc != FFX_API_RETURN_OK) { Log("replay: ffxDispatch context %s failed: code %u %s (frame %u)", c.tag, (unsigned)rc, CodeName(rc), r.frameIndex); return false; }
    ++c.dispatches;
    return true;
}

void RrReplayDestroy()
{
    Destroy(g_ctxRA, true);
    Destroy(g_ctxRB, true);
    g_ctxRA.on = g_ctxRB.on = false;
}

// Residency helpers (also used by Frame.cpp). Render thread.
bool ResidencyDisabled()
{
    static int s = -1;
    if (s < 0) {
        const wchar_t* dir = PluginDir();
        wchar_t p[MAX_PATH];
        // Testing aid, like debug-layer.txt: first line "1" = off. Any other content (e.g. "0") = normal, so the marker can
        // be neutralised without deleting the file.
        s = 0;
        FILE* f = (dir && swprintf(p, MAX_PATH, L"%ls\\debug-no-residency.txt", dir) > 0) ? _wfopen(p, L"rb") : nullptr;
        if (f) {
            char line[16] = {};
            if (!fgets(line, sizeof(line), f)) line[0] = 0;
            fclose(f);
            s = line[0] == '1' ? 1 : 0;
            Log("debug-no-residency.txt found (\"%c\"): residency priorities and the video-memory reservation %s", line[0] ? line[0] : ' ',
                s ? "are off (debug)" : "stay on");
        }
    }
    return s == 1;
}
bool SetMaxResidency(ID3D12Pageable* const* objs, UINT n)
{
    if (!n || ResidencyDisabled()) return false;
    ID3D12Device5* d = G().d12.Get();
    if (!d) return false;
    std::vector<D3D12_RESIDENCY_PRIORITY> pr(n, D3D12_RESIDENCY_PRIORITY_MAXIMUM);
    HRESULT hr = d->SetResidencyPriority(n, objs, pr.data());
    if (FAILED(hr)) { Log("residency: SetResidencyPriority(%u objects) failed 0x%08lx", n, (unsigned long)hr); return false; }
    return true;
}
double PageableMB(ID3D12Pageable* pg)
{
    if (!pg) return 0;
    ComPtr<ID3D12Heap> h;
    if (SUCCEEDED(pg->QueryInterface(IID_PPV_ARGS(&h)))) return (double)h->GetDesc().SizeInBytes / kMiB;
    ComPtr<ID3D12Resource> r;
    if (SUCCEEDED(pg->QueryInterface(IID_PPV_ARGS(&r)))) {
        D3D12_RESOURCE_DESC rd = r->GetDesc();
        D3D12_RESOURCE_ALLOCATION_INFO ai = G().d12->GetResourceAllocationInfo(0, 1, &rd);
        return ai.SizeInBytes == UINT64_MAX ? 0 : (double)ai.SizeInBytes / kMiB;
    }
    return 0;
}
void DenoiserResidency(uint32_t& n, double& mb)
{
    n = 0; mb = 0;
    for (const Ctx* c : {&g_ctxA, &g_ctxB, &g_ctxC}) if (c->handle) for (const Owned& o : c->owned) { ++n; mb += o.mb; }
}

// RtInit, main thread, before INIT. Idempotent.
bool DenoiserLoad(const wchar_t* dir)
{
    if (g_loaded.load()) return true;
    if (!dir || !*dir) { Fail(RT_STATUS_FILES_MISSING, "RR: no plugin folder given to RtInit"); return false; }
    std::wstring base(dir);
    if (base.back() != L'\\' && base.back() != L'/') base += L'\\';
    const std::wstring loader = base + kLoaderDll, denoiser = base + kDenoiserDll;
    if (GetFileAttributesW(loader.c_str()) == INVALID_FILE_ATTRIBUTES) {
        Fail(RT_STATUS_FILES_MISSING, "RR: %s not found", U8(loader.c_str()).c_str());
        return false;
    }
    if (GetFileAttributesW(denoiser.c_str()) == INVALID_FILE_ATTRIBUTES) {   // the loader takes providers from its own folder
        Fail(RT_STATUS_FILES_MISSING, "RR: %s not found (the loader next to it would find no provider)", U8(denoiser.c_str()).c_str());
        return false;
    }
    // Full path: a bare-name load would return a loader already loaded from another folder (no denoiser there).
    HMODULE h = LoadLibraryExW(loader.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!h) {
        DWORD e = GetLastError();
        Fail(RT_STATUS_FILES_MISSING, "RR: LoadLibrary(%s) failed, error %lu%s", U8(loader.c_str()).c_str(), (unsigned long)e,
             e == ERROR_MOD_NOT_FOUND ? " (a dependency is missing: VC++ 2015-2022 x64 runtime?)" : "");
        return false;
    }
    FfxFns f;
    f.create    = (PfnFfxCreateContext)(void*)GetProcAddress(h, "ffxCreateContext");
    f.destroy   = (PfnFfxDestroyContext)(void*)GetProcAddress(h, "ffxDestroyContext");
    f.configure = (PfnFfxConfigure)(void*)GetProcAddress(h, "ffxConfigure");
    f.query     = (PfnFfxQuery)(void*)GetProcAddress(h, "ffxQuery");
    f.dispatch  = (PfnFfxDispatch)(void*)GetProcAddress(h, "ffxDispatch");
    const char* missing = !f.create ? "ffxCreateContext" : !f.destroy ? "ffxDestroyContext" : !f.configure ? "ffxConfigure"
                        : !f.query ? "ffxQuery" : !f.dispatch ? "ffxDispatch" : nullptr;
    if (missing) {
        Fail(RT_STATUS_FILES_MISSING, "RR: %s has no export %s", U8(loader.c_str()).c_str(), missing);
        FreeLibrary(h);
        return false;
    }
    wchar_t got[MAX_PATH * 2] = {};
    GetModuleFileNameW(h, got, (DWORD)(sizeof(got) / sizeof(got[0])) - 1);
    Log("RR: ffx loader %s, 5 of 5 entry points", U8(got).c_str());
    HMODULE first = GetModuleHandleW(kLoaderDll);   // the first module of that base name (FSR's, when FSR loaded first)
    if (first && first != h) {
        wchar_t other[MAX_PATH * 2] = {};
        GetModuleFileNameW(first, other, (DWORD)(sizeof(other) / sizeof(other[0])) - 1);
        Log("RR: another ffx loader is loaded from %s (FSR's); ours is a separate module", U8(other).c_str());
    }
    g_ffx = f;
    g_loader = h;   // kept for the process lifetime (never FreeLibrary'd: providers may hold references)
    g_loaded.store(true);
    return true;
}

// INIT, render thread: provider list (empty -> NO_RR), then a tiny sun context proves the provider accepts this device
// (the DLL refuses non-RDNA 4 at creation), names the provider really used and logs AMD's default key-values.
bool DenoiserProbe()
{
    if (!g_loaded.load()) { Fail(RT_STATUS_FILES_MISSING, "RR: ffx loader not loaded (RtInit)"); return false; }
    ID3D12Device* dev = G().d12.Get();
    if (!dev) { Fail(RT_STATUS_NO_DEVICE, "RR probe: no D3D12 device"); return false; }
    g_initMs = ClockMs();
    ConfigureLogging(false);

    uint64_t count = 0;
    ffxQueryDescGetVersions q = {};
    q.header.type    = FFX_API_QUERY_DESC_TYPE_GET_VERSIONS;
    q.createDescType = FFX_API_EFFECT_ID_DENOISER;   // as in AMD's sample and documentation
    q.device         = dev;
    q.outputCount    = &count;
    ffxReturnCode_t r = g_ffx.query(nullptr, &q.header);
    if (r != FFX_API_RETURN_OK) {
        Fail(RT_STATUS_NO_RR, "RR: provider query failed: code %u %s", (unsigned)r, CodeName(r));
        return false;
    }
    if (count == 0) {
        Fail(RT_STATUS_NO_RR, "RR: no FSR Ray Regeneration provider for this GPU/driver (needs Radeon RX 9000 / RDNA 4, Windows 11)");
        return false;
    }
    enum { kMax = 8 };
    uint64_t    ids[kMax] = {};
    const char* names[kMax] = {};
    uint64_t    cap = count < kMax ? count : (uint64_t)kMax;
    q.outputCount  = &cap;
    q.versionIds   = ids;
    q.versionNames = names;
    r = g_ffx.query(nullptr, &q.header);
    if (r != FFX_API_RETURN_OK) {
        Fail(RT_STATUS_NO_RR, "RR: provider list query failed: code %u %s", (unsigned)r, CodeName(r));
        return false;
    }
    if (cap > kMax) cap = kMax;
    for (uint64_t i = 0; i < cap; ++i)
        Log("RR: provider %u of %u: \"%s\" id 0x%08x%08x", (unsigned)(i + 1), (unsigned)count, names[i] ? names[i] : "?",
            (unsigned)(ids[i] >> 32), (unsigned)(ids[i] & 0xFFFFFFFFu));
    SetProvider(cap ? names[0] : nullptr);

    Ctx probe{"probe"};
    // The DLL refuses non-RDNA 4 devices here ("Device is not supported for provider."): NO_RR, code in the text.
    if (!Create(probe, FFX_DENOISER_SIGNAL_DOMINANT_LIGHT_VISIBILITY, 0, 0, 64, 64, RT_STATUS_NO_RR)) return false;
    LogDefaults(probe);
    bool ok = Destroy(probe, true);   // nothing was recorded with it: no GPU work to wait for
    if (!ok) return false;
    g_available = true;
    char name[128];
    { std::lock_guard<std::mutex> lk(g_nameMu); snprintf(name, sizeof(name), "%s", g_provider); }
    Log("RR: available, provider \"%s\", API %u.%u.%u", name, FFX_DENOISER_VERSION_MAJOR, FFX_DENOISER_VERSION_MINOR,
        FFX_DENOISER_VERSION_PATCH);
    return true;
}

// Test hook: rt\debug-scope-fail.txt with first line "1" makes the next scope context creation fail. Read
// at every scope creation (rare: prewarm, size / flag change).
bool ScopeFailHook()
{
    const wchar_t* dir = PluginDir(); wchar_t pth[MAX_PATH];
    FILE* f = (dir && swprintf(pth, MAX_PATH, L"%ls\\debug-scope-fail.txt", dir) > 0) ? _wfopen(pth, L"rb") : nullptr;
    if (!f) return false;
    char line[8] = {};
    if (!fgets(line, sizeof(line), f)) line[0] = 0;
    fclose(f);
    if (line[0] != '1') return false;
    Log("RR contexts (scope): creation failed on purpose (debug-scope-fail.txt)");
    return true;
}

// 1.4: what DenoiserEnsure does for (w, h, ff, view), as one plan for DenoiserEnsure and the staged size change
// (DenoiserEnsureOne). Index 0 = A (indirect diffuse + AO, possibly low-res), 1 = B (sun), 2 = C (indirect specular, mode C).
struct EnsurePlan { Ctx* c[3]; uint32_t sig[3], cb[3], w[3], h[3], cflags; bool ch[3]; };
bool PlanEnsure(uint32_t w, uint32_t h, uint32_t ff, int view, EnsurePlan& p)
{
    if (!Healthy()) return false;
    const ViewCtx vc = Ctxs(view);
    if (!vc.a || !vc.b || !vc.c) { Log("RR: view %d has no denoiser contexts", view); return false; }
    if (!g_available) { Fail(RT_STATUS_NO_RR, "RR: contexts requested but the provider probe has not passed"); return false; }
    if (w == 0 || h == 0 || w > D3D12_REQ_TEXTURE2D_U_OR_V_DIMENSION || h > D3D12_REQ_TEXTURE2D_U_OR_V_DIMENSION) {
        Fail(RT_STATUS_BAD_PARAMS, "RR: bad render size %ux%u", w, h);
        return false;
    }
    ConfigureLogging((ff & RT_FF_RR_VALIDATION) != 0);
    const uint32_t cflags = ((ff & RT_FF_RR_DEBUG) ? (uint32_t)FFX_DENOISER_ENABLE_DEBUGGING : 0u) |
                            ((ff & RT_FF_RR_VALIDATION) ? (uint32_t)FFX_DENOISER_ENABLE_VALIDATION : 0u);
    const bool reflA = (ff & RT_FF_REFL) && DenoiserReflInA(), reflC = (ff & RT_FF_REFL) && !DenoiserReflInA();   // reflections in A or C
    const uint32_t sigDiff = (ff & RT_FF_GI) ? (uint32_t)(FFX_DENOISER_SIGNAL_INDIRECT_DIFFUSE | FFX_DENOISER_SIGNAL_AMBIENT_OCCLUSION) : 0u;
    const uint32_t sigA = sigDiff | (reflA ? kSigSpec : 0u);              // + indirect specular in mode A
    // Context A runs at the low-res size while DnScale's resource set exists for this frame size (B and C: full size).
    // This also applies with checkerboard GI: CSDnDown fills the low-res input from the traced half, so A is then created
    // without the checkerboard flag (complete Wl x Hl input, checkerboardOrigin 0).
    uint32_t aw = w, ah = h;
    bool dnLo = false;
    { uint32_t wl, hl; if (DnScaleActive(wl, hl, view)) { aw = wl; ah = hl; dnLo = true; } }
    const bool scopeView = view != RT_VIEW_MAIN;       // a further view: the checkerboard flag is the sun's, never the GI's
    const uint32_t cbA  = ((ff & RT_FF_CHECKERBOARD) && !dnLo && !scopeView) ? sigDiff : 0u;   // the reflections are never checkerboarded
    const uint32_t sigC = reflC ? kSigSpec : 0u;                          // reflections in mode C
    const uint32_t sigB = (ff & RT_FF_SUN) ? (uint32_t)FFX_DENOISER_SIGNAL_DOMINANT_LIGHT_VISIBILITY : 0u;
    const uint32_t cbB  = (scopeView && (ff & RT_FF_CHECKERBOARD)) ? sigB : 0u;   // main view: the sun is traced at full resolution
    p.c[0] = vc.a; p.c[1] = vc.b; p.c[2] = vc.c;
    p.sig[0] = sigA; p.sig[1] = sigB; p.sig[2] = sigC;
    p.cb[0] = cbA; p.cb[1] = cbB; p.cb[2] = 0u;
    p.w[0] = aw; p.h[0] = ah; p.w[1] = p.w[2] = w; p.h[1] = p.h[2] = h;
    p.cflags = cflags;
    // Feature off: an existing context is kept as long as its size and create flags still fit (no destroy).
    for (int i = 0; i < 3; ++i) {
        const Ctx& c = *p.c[i];
        const bool same = !p.sig[i] ? (c.handle == nullptr || (c.createFlags == cflags && c.w == p.w[i] && c.h == p.h[i]))
                                    : (c.handle && c.signals == p.sig[i] && c.cbSignals == p.cb[i] && c.createFlags == cflags && c.w == p.w[i] && c.h == p.h[i]);
        p.ch[i] = !same;
    }
    return true;
}
// On / off bookkeeping of the contexts that stay: switched back on = history reset (its last dispatch is stale).
void MarkCtx(Ctx& c, uint32_t sig)
{
    const bool on = sig != 0 && c.handle != nullptr;
    if (on && !c.on && c.dispatches) { c.haveLast = false; Log("RR context %s: switched on again, kept context re-used (history reset)", c.tag); }
    if (!on && c.on && c.handle) Log("RR context %s: switched off, context kept (%.1f MB, no dispatch)", c.tag, c.bytes / kMiB);
    c.on = on;
    c.watch.slowSince = 0; c.watch.lastSeen = 0; c.watch.winN = 0; c.watch.winSum = 0;
}
// A context that changes: its state starts over (DenoiserEnsure and the staged path alike).
void ResetChanged(Ctx& c, bool watched)
{
    c.on = false; c.lost = false;
    if (watched) { c.watch.best = -1.0f; c.watch.after = false; }
}
void LogContexts(const EnsurePlan& p, int view, uint32_t w, uint32_t h)
{
    const Ctx& A = *p.c[0]; const Ctx& B = *p.c[1]; const Ctx& C = *p.c[2];
    g_dbgArmed = g_dbgArmed && (p.cflags & FFX_DENOISER_ENABLE_DEBUGGING);
    Log("RR contexts%s at %ux%u: A %s%s, B %s, C %s, RR total %.1f MB", view == RT_VIEW_MAIN ? "" : " (scope)", w, h, A.on ? "on" : A.handle ? "kept (off)" : "off",
        (A.signals & kSigSpec) ? " (+ indirect specular)" : "", B.on ? "on" : B.handle ? "kept (off)" : "off",
        C.on ? "on" : C.handle ? "kept (off)" : "off", (view == RT_VIEW_MAIN ? g_rrBytes.load() : g_rrScopeBytes.load()) / kMiB);
}

bool DenoiserEnsure(uint32_t w, uint32_t h, uint32_t ff, int view)
{
    EnsurePlan p;
    if (!PlanEnsure(w, h, ff, view, p)) return false;
    Ctx& A = *p.c[0]; Ctx& B = *p.c[1]; Ctx& C = *p.c[2];
    const bool chA = p.ch[0], chB = p.ch[1], chC = p.ch[2];
    if (!chA && !chB && !chC) { MarkCtx(A, p.sig[0]); MarkCtx(B, p.sig[1]); MarkCtx(C, p.sig[2]); return true; }

    if ((chA && A.handle) || (chB && B.handle) || (chC && C.handle)) {
        bool safe = SafeToDestroy();
        bool ok = true;
        if (chA) ok = Destroy(A, safe) && ok;
        if (chB) ok = Destroy(B, safe) && ok;
        if (chC) ok = Destroy(C, safe) && ok;
        if (!safe || !ok) return false;
    }
    if (chA) ResetChanged(A, true);
    if (chB) ResetChanged(B, true);
    if (chC) ResetChanged(C, false);
    const bool soft = view != RT_VIEW_MAIN;   // a scope context failure turns the scope view off, never RT
    if (soft && (chA || chB) && ScopeFailHook()) return false;
    if (chA && p.sig[0] && !Create(A, p.sig[0], p.cb[0], p.cflags, p.w[0], p.h[0], RT_STATUS_CONTEXT_FAILED, soft)) return false;   // possibly low-res
    if (chB && p.sig[1] && !Create(B, p.sig[1], p.cb[1], p.cflags, w, h, RT_STATUS_CONTEXT_FAILED, soft)) return false;
    if (chC && p.sig[2] && !Create(C, p.sig[2], 0u, p.cflags, w, h, RT_STATUS_CONTEXT_FAILED, soft)) return false;
    MarkCtx(A, p.sig[0]); MarkCtx(B, p.sig[1]); MarkCtx(C, p.sig[2]);
    LogContexts(p, view, w, h);
    return true;
}

// 1.4: staged size change of the main view (Frame.cpp): every context of the view goes; the caller has seen
// the GPU pass a fence signalled after the view's last use of them (no CPU wait here). Their heaps return to the pool.
void DenoiserDropView(int view)
{
    const ViewCtx vc = Ctxs(view);
    int i = 0;
    for (Ctx* c : {vc.a, vc.b, vc.c}) {
        if (c && c->handle) { Destroy(*c, true); ResetChanged(*c, i < 2); }
        ++i;
    }
}
// 1.4: creates at most ONE missing context per call, so a size change never creates two (~25-45 ms each) in one render
// event. 1 = one was created (call again next frame), 0 = all contexts are as DenoiserEnsure would leave them (summary logged
// when this call finished a staged set), -1 = failed (status set as by DenoiserEnsure). A context that exists but does not
// fit (not dropped first) takes DenoiserEnsure's path.
int DenoiserEnsureOne(uint32_t w, uint32_t h, uint32_t ff, int view)
{
    EnsurePlan p;
    if (!PlanEnsure(w, h, ff, view, p)) return -1;
    for (int i = 0; i < 3; ++i)
        if (p.ch[i] && p.c[i]->handle) return DenoiserEnsure(w, h, ff, view) ? 0 : -1;
    for (int i = 0; i < 3; ++i) {
        if (!p.ch[i] || !p.sig[i]) continue;
        Ctx& c = *p.c[i];
        ResetChanged(c, i < 2);
        if (!Create(c, p.sig[i], p.cb[i], p.cflags, p.w[i], p.h[i], RT_STATUS_CONTEXT_FAILED, view != RT_VIEW_MAIN)) return -1;
        MarkCtx(c, p.sig[i]);
        return 1;
    }
    MarkCtx(*p.c[0], p.sig[0]); MarkCtx(*p.c[1], p.sig[1]); MarkCtx(*p.c[2], p.sig[2]);
    LogContexts(p, view, w, h);
    return 0;
}

bool DenoiserDispatchSun(ID3D12GraphicsCommandList* cl, const DenoiserIo& io, const RtFrameParams& p, bool* dispatched, int view)
{
    if (dispatched) *dispatched = false;
    Ctx* cp = Ctxs(view).b;
    if (!cp) return true;                             // no context for this view: skipped
    Ctx& c = *cp;
    ffxDispatchDescDenoiser head;
    Prep pr = PrepareHead(c, head, cl, io, p, true);
    if (pr != Prep::Go) return pr == Prep::Skip;
    const bool cb = c.cbSignals != 0;                  // the scope's checkerboard sun: half-width packed input
    if (!CheckTex(c, "sunIn", io.sunIn, cb ? p.width / 2u : p.width, p.height) || !CheckTex(c, "sunOut", io.sunOut, p.width, p.height)) return false;

    const RtFrameConstants& g = p.gpu;
    ffxDispatchDescDenoiserDominantLight dl = {};
    dl.header.type               = FFX_API_DISPATCH_DESC_TYPE_DENOISER_DOMINANT_LIGHT;
    dl.signal.input              = In(io.sunIn);    // R16_FLOAT hit distance, 65504 = lit
    dl.signal.output             = Out(io.sunOut);  // R8_UNORM visibility
    dl.signal.checkerboardOrigin = cb ? (p.gpu.mode.z & 1u) : 0u;   // 0 unless checkerboarded (the scope's sun only)
    // gpu.sunDir is surface -> light; RR wants light -> target.
    float sx = -g.sunDir.x, sy = -g.sunDir.y, sz = -g.sunDir.z;
    float len = std::sqrt(sx * sx + sy * sy + sz * sz);
    if (!std::isfinite(len) || len < 1e-6f) {
        if (WarnOnce(W_SUNDIR)) Log("RR: sun direction (%g, %g, %g) unusable: straight down used", (double)g.sunDir.x, (double)g.sunDir.y, (double)g.sunDir.z);
        sx = 0.0f; sy = -1.0f; sz = 0.0f; len = 1.0f;
    }
    dl.direction = FfxApiFloatCoords3D{sx / len, sy / len, sz / len};
    float er = g.sunColor.x, eg = g.sunColor.y, eb = g.sunColor.z;
    if (!std::isfinite(er) || !std::isfinite(eg) || !std::isfinite(eb) || er < 0 || eg < 0 || eb < 0) {
        if (WarnOnce(W_EMISSION)) Log("RR: sun emission (%g, %g, %g) not finite and >= 0: clamped", (double)er, (double)eg, (double)eb);
        er = std::isfinite(er) ? std::fmin(std::fmax(er, 0.0f), kFp16Max) : 0.0f;
        eg = std::isfinite(eg) ? std::fmin(std::fmax(eg, 0.0f), kFp16Max) : 0.0f;
        eb = std::isfinite(eb) ? std::fmin(std::fmax(eb, 0.0f), kFp16Max) : 0.0f;
    }
    dl.emission = FfxApiFloatCoords3D{er, eg, eb};
    float rad = g.sunDir.w;   // must equal the cone CSTraceSun sampled (same constant)
    if (!std::isfinite(rad) || rad < 0.0f || rad > 0.5f) {
        if (WarnOnce(W_RADIUS)) Log("RR: sun angular radius %g rad out of [0, 0.5]: 0.0047 used (the sun trace used the same value)", (double)rad);
        rad = 0.0047f;
    }
    dl.angularRadius = rad;
    head.header.pNext = &dl.header;
    ffxDispatchDescHeader* tail = &dl.header;
    ffxDispatchDescDenoiserDebugView dv;
    const bool dbg = AddDebugView(c, dv, tail, io, p);
    const bool ok = Submit(c, head);
    if (dispatched) *dispatched = ok;
    if (ok && g_capRr[1]) CapFill(g_capRr[1], c, head, nullptr, nullptr, &dl, dbg ? &dv : nullptr);   // capture only
    return ok;
}

bool DenoiserDispatchGi(ID3D12GraphicsCommandList* cl, const DenoiserIo& io, const RtFrameParams& p, bool* dispatched, int view)
{
    if (dispatched) *dispatched = false;
    Ctx* cp = Ctxs(view).a;
    if (!cp) return true;                             // no context for this view: skipped
    Ctx& c = *cp;
    ffxDispatchDescDenoiser head;
    const bool spec = (c.signals & kSigSpec) != 0;                        // context A also denoises the reflections
    const bool diff = (c.signals & FFX_DENOISER_SIGNAL_INDIRECT_DIFFUSE) != 0;   // A may be specular-only (GI off)
    // Context A created at DnScale's low-res size -> its guides / noisy inputs, RR size Wl x Hl; the outputs stay the
    // full-size textures (RR writes their top-left Wl x Hl, the composite upsamples).
    uint32_t wl = 0, hl = 0;
    const bool lo = DnScaleActive(wl, hl, view) && c.w == wl && c.h == hl && (wl < p.width || hl < p.height);
    DenoiserIo lio = io;
    if (lo) DnScaleIo(lio, view);
    Prep pr = PrepareHead(c, head, cl, lio, p, spec, lo ? wl : 0u, lo ? hl : 0u);
    if (pr != Prep::Go) return pr == Prep::Skip;
    const bool cb = c.cbSignals != 0;
    const uint32_t RW = lo ? wl : p.width, RH = lo ? hl : p.height;   // RR's size
    const uint32_t inW = cb ? RW / 2u : RW;   // checkerboard: half-width packed input (see the RR documentation)
    if (diff && (!CheckTex(c, "giIn", lio.giIn, inW, RH) || !CheckTex(c, "giOut", lio.giOut, RW, RH) ||
        !CheckTex(c, "aoIn", lio.aoIn, inW, RH) || !CheckTex(c, "aoOut", lio.aoOut, RW, RH)))
        return false;
    if (spec && (!CheckTex(c, "reflIn", lio.reflIn, RW, RH) || !CheckTex(c, "reflOut", lio.reflOut, RW, RH)))
        return false;
    const uint32_t origin = cb ? (p.gpu.mode.z & 1u) : 0u;   // = frameIndex & 1 (set by C#), must be 0 when not checkerboarded

    ffxDispatchDescDenoiserAmbientOcclusion ao = {};
    ao.header.type               = FFX_API_DISPATCH_DESC_TYPE_DENOISER_AMBIENT_OCCLUSION;
    ao.signal.input              = In(lio.aoIn);     // R8_UNORM, 1 = open
    ao.signal.output             = Out(lio.aoOut);
    ao.signal.checkerboardOrigin = origin;
    ffxDispatchDescDenoiserIndirectDiffuse gi = {};
    gi.header.type               = FFX_API_DISPATCH_DESC_TYPE_DENOISER_INDIRECT_DIFFUSE;
    gi.signal.input              = In(lio.giIn);     // RGBA16F demodulated radiance, a = hit distance
    gi.signal.output             = Out(lio.giOut);
    gi.signal.checkerboardOrigin = origin;
    ffxDispatchDescDenoiserIndirectSpecular sp = {};                     // chained after diffuse (not checkerboarded)
    sp.header.type               = FFX_API_DISPATCH_DESC_TYPE_DENOISER_INDIRECT_SPECULAR;
    sp.signal.input              = In(lio.reflIn);   // RGBA16F radiance (frame space), a = hit distance
    sp.signal.output             = Out(lio.reflOut);
    sp.signal.checkerboardOrigin = 0;
    ffxDispatchDescHeader* tail;
    if (diff) { head.header.pNext = &ao.header; ao.header.pNext = &gi.header; tail = &gi.header; }
    else      { head.header.pNext = &sp.header; tail = &sp.header; }      // specular-only A
    if (diff && spec) { tail->pNext = &sp.header; tail = &sp.header; }
    ffxDispatchDescDenoiserDebugView dv;
    const bool dbg = AddDebugView(c, dv, tail, lio, p);
    const bool ok = Submit(c, head);
    if (dispatched) *dispatched = ok;
    if (ok && g_capRr[0]) CapFill(g_capRr[0], c, head, &ao, &gi, nullptr, dbg ? &dv : nullptr);   // capture only
    return ok;
}

// Context C (mode "C" only): indirect specular alone, after A in list B.
bool DenoiserDispatchRefl(ID3D12GraphicsCommandList* cl, const DenoiserIo& io, const RtFrameParams& p, bool* dispatched)
{
    if (dispatched) *dispatched = false;
    Ctx& c = g_ctxC;
    ffxDispatchDescDenoiser head;
    Prep pr = PrepareHead(c, head, cl, io, p, true);
    if (pr != Prep::Go) return pr == Prep::Skip;
    if (!CheckTex(c, "reflIn", io.reflIn, p.width, p.height) || !CheckTex(c, "reflOut", io.reflOut, p.width, p.height)) return false;
    ffxDispatchDescDenoiserIndirectSpecular sp = {};
    sp.header.type               = FFX_API_DISPATCH_DESC_TYPE_DENOISER_INDIRECT_SPECULAR;
    sp.signal.input              = In(io.reflIn);
    sp.signal.output             = Out(io.reflOut);
    sp.signal.checkerboardOrigin = 0;
    head.header.pNext = &sp.header;
    const bool ok = Submit(c, head);
    if (dispatched) *dispatched = ok;
    return ok;
}

// Reflection denoising mode: A (specular in context A, default) or C (rt\debug-refl-ctx.txt first line "C"). Read once,
// logged.
bool DenoiserReflInA()
{
    static int s = -1;
    if (s < 0) {
        s = 1;
        const wchar_t* dir = PluginDir(); wchar_t pth[MAX_PATH];
        FILE* f = (dir && swprintf(pth, MAX_PATH, L"%ls\\debug-refl-ctx.txt", dir) > 0) ? _wfopen(pth, L"rb") : nullptr;
        char line[16] = {};
        if (f) { if (!fgets(line, sizeof(line), f)) line[0] = 0; fclose(f); s = (line[0] == 'C' || line[0] == 'c') ? 0 : 1; }
        Log("RR reflections: %s%s", s ? "indirect specular in context A (one dispatch with diffuse + AO)" : "own context C (indirect specular only)",
            f ? " (debug-refl-ctx.txt)" : " (default)");
    }
    return s == 1;
}

// RR's debug view is not a dispatch of its own: it must ride in a context's ffxDispatch chain behind the "always required"
// head (ffx_denoiser.h). So this call only selects what the next DenoiserDispatchGi (or Sun, when A is off) adds:
// target (when io.debugOut is null), mode (0 overview, 1 one viewport) and viewport 0..11. Nothing is recorded into cl.
bool DenoiserDispatchDebugView(ID3D12GraphicsCommandList* cl, ID3D12Resource* out, uint32_t mode, uint32_t viewport)
{
    (void)cl;
    if (!Healthy()) return false;
    g_dbgMode     = mode ? (uint32_t)FFX_API_DENOISER_DEBUG_VIEW_MODE_FULLSCREEN_VIEWPORT : (uint32_t)FFX_API_DENOISER_DEBUG_VIEW_MODE_OVERVIEW;
    g_dbgViewport = viewport < FFX_API_DENOISER_DEBUG_VIEW_MAX_VIEWPORTS ? viewport : FFX_API_DENOISER_DEBUG_VIEW_MAX_VIEWPORTS - 1u;
    g_dbgOut      = out;
    g_dbgArmed    = out != nullptr;
    const bool debugCtx = (g_ctxA.handle && (g_ctxA.createFlags & FFX_DENOISER_ENABLE_DEBUGGING)) ||
                          (!g_ctxA.handle && g_ctxB.handle && (g_ctxB.createFlags & FFX_DENOISER_ENABLE_DEBUGGING));
    if (g_dbgArmed && !debugCtx)
        LogV("RR: debug view requested but no context has ENABLE_DEBUGGING (set RT_FF_RR_DEBUG): nothing drawn");
    return true;
}

// RELEASE_SCENE / SHUTDOWN, render thread (also while unhealthy).
void DenoiserRelease()
{
    if (g_ctxRA.handle || g_ctxRB.handle) { if (SafeToDestroy()) RrReplayDestroy(); else { g_ctxRA.handle = g_ctxRB.handle = nullptr; } }
    bool safe = true;
    if (g_ctxA.handle || g_ctxB.handle || g_ctxC.handle || g_ctxSA.handle || g_ctxSB.handle) {
        safe = SafeToDestroy();
        Destroy(g_ctxA, safe);
        Destroy(g_ctxB, safe);
        Destroy(g_ctxC, safe);
        Destroy(g_ctxSA, safe);
        Destroy(g_ctxSB, safe);
    }
    for (Ctx* c : {&g_ctxA, &g_ctxB, &g_ctxC, &g_ctxSA, &g_ctxSB}) {
        if (c->watch.recreations) Log("RR self-check: context %s: %u repair(s) this raid", c->tag, c->watch.recreations);
        c->watch = Ctx::Watch();
        c->on = false; c->lost = false;
    }
    if (safe) PoolRelease();   // GPU idle: the pooled heaps go too (leaked contexts: the pool stays, it may be in use)
    g_dbgOut.Reset();
    g_dbgArmed = false;
}

// Slow-state self-check: one GPU time per context and resolved frame (ms < 0 = it did not run). Render thread, at
// FRAME_BEGIN before anything is recorded (a re-creation quiesces the GPU first).
void DenoiserObserve(uint32_t frameFlags, float sunMs, float giMs, int view)
{
    if (!Healthy()) return;
    const ViewCtx vc = Ctxs(view);
    if (!vc.a || !vc.b) return;
    const bool enabled = (frameFlags & RT_FF_NO_SELFCHECK) == 0;
    for (int i = 0; i < 2; ++i) {
        Ctx& c = i ? *vc.b : *vc.a;
        const float ms = i ? sunMs : giMs;
        Ctx::Watch& w = c.watch;
        if (c.lost && !c.handle && enabled && !w.gaveUp) {      // lost by an earlier repair: retry every 20 s, same budget
            const double t = ClockMs();
            if (w.recreations >= kMaxRecreations) { w.gaveUp = true; Log("RR self-check: context %s stays without the denoiser this raid (5 repairs used)", c.tag); continue; }
            if (t - w.lastRecreate < kRetryMs) continue;
            ++w.recreations; w.lastRecreate = t;
            if (Create(c, c.lostSig, c.lostCb, c.lostFlags, c.lostW, c.lostH, RT_STATUS_CONTEXT_FAILED, true)) {
                c.lost = false; c.on = true; w.after = true; w.afterN = 0; w.afterSum = 0;
                Log("RR self-check: context %s re-created on retry %u in %.0f ms: denoised again", c.tag, w.recreations, ClockMs() - t);
            }
            continue;
        }
        if (!c.handle || !c.on || !(ms >= 0.0f) || !std::isfinite(ms)) continue;
        const double now = ClockMs();
        if (w.lastSeen && now - w.lastSeen > kGapMs) { w.slowSince = 0; w.winN = 0; w.winSum = 0; }   // paused / switched off
        w.lastSeen = now;
        if (!w.winN) w.winStart = now;
        w.winSum += ms; ++w.winN;
        if (now - w.winStart >= kWindowMs) {
            const float mean = (float)(w.winSum / w.winN);
            if (w.winN >= 20 && mean < c.floorMs && (w.best < 0.0f || mean < w.best)) w.best = mean;
            w.winN = 0; w.winSum = 0;
        }
        if (w.after) {                                           // the time after a self-check re-creation (one line)
            if (!w.afterN) w.afterStart = now;
            w.afterSum += ms; ++w.afterN;
            if (now - w.afterStart >= kAfterMs && w.afterN >= 10) {
                const float m = (float)(w.afterSum / w.afterN);
                const float thr = w.best > 0.0f ? std::fmax(c.factor * w.best, c.floorMs) : c.floorMs;
                Log("RR self-check: context %s after re-creation %u: %.2f ms (before %.2f ms, threshold %.1f ms): %s", c.tag,
                    w.recreations, (double)m, (double)w.before, (double)thr,
                    m <= thr ? "RECOVERED" : w.recreations >= kMaxRecreations ? "still slow" : "still slow, retry in 20 s");
                w.after = false;
            }
        }
        if (!enabled || w.gaveUp) { w.slowSince = 0; continue; }
        const float thr = w.best > 0.0f ? std::fmax(c.factor * w.best, c.floorMs) : c.floorMs;
        if (ms <= thr) { w.slowSince = 0; continue; }
        if (!w.slowSince) { w.slowSince = now; w.slowSum = 0; w.slowN = 0; }
        w.slowSum += ms; ++w.slowN;
        if (now - w.slowSince < kSlowForMs) continue;
        if (w.lastRecreate && now - w.lastRecreate < kRetryMs) continue;   // still slow: next try once 20 s have passed
        const float before = (float)(w.slowSum / (w.slowN ? w.slowN : 1));
        if (w.recreations >= kMaxRecreations) {
            Log("RR self-check: context %s still slow (%.1f ms > %.1f ms) after %u re-creations: giving up for this raid "
                "(ray tracing stays on)", c.tag, (double)before, (double)thr, w.recreations);
            w.gaveUp = true; w.slowSince = 0;
            continue;
        }
        double used = 0, budget = 0;
        const bool vram = VramQuery(used, budget);
        // First action: re-place our own memory (Evict + MakeResident at MAXIMUM priority) without touching the context
        // (this makes the video memory manager place it again); later actions re-create it (its heaps come back from the pool, already resident).
        const bool replace = w.recreations == 0 && !c.owned.empty();
        Log("RR self-check: context %s denoise %.1f ms for %.1f s (threshold %.1f ms, best 5 s mean %.2f ms): slow memory state "
            "suspected (VRAM %.0f / %.0f MB); %s (%u of %u)", c.tag, (double)before, (now - w.slowSince) / 1000.0,
            (double)thr, (double)w.best, vram ? used : -1.0, vram ? budget : -1.0,
            replace ? "re-placing its memory (Evict + MakeResident)" : "re-creating it", w.recreations + 1, kMaxRecreations);
        const uint32_t sig = c.signals, cb = c.cbSignals, fl = c.createFlags, cw = c.w, ch = c.h;
        const double t0 = ClockMs();
        if (!SafeToDestroy()) { w.gaveUp = true; return; }      // logged; leaking is better than freeing memory in use
        bool ok = true;
        if (replace) {
            std::vector<ID3D12Pageable*> v;
            for (const Owned& o : c.owned) v.push_back(o.p);
            ID3D12Device5* d = G().d12.Get();
            HRESULT he = d->Evict((UINT)v.size(), v.data());
            HRESULT hm = d->MakeResident((UINT)v.size(), v.data());
            ok = SUCCEEDED(hm);
            Log("RR self-check: context %s: %zu objects evicted (0x%08lx) and made resident again (0x%08lx)", c.tag, v.size(),
                (unsigned long)he, (unsigned long)hm);
            if (!ok) { Log("RR self-check: MakeResident failed: context %s runs without its denoiser until re-created", c.tag); }
        } else {
            if (!Destroy(c, true)) return;                      // Fail already called
            // Soft: a failed re-creation keeps RT on; that signal then runs without the denoiser (DenoiserLost).
            ok = Create(c, sig, cb, fl, cw, ch, RT_STATUS_CONTEXT_FAILED, true);
            if (!ok) { c.lostSig = sig; c.lostCb = cb; c.lostFlags = fl; c.lostW = cw; c.lostH = ch; }
        }
        const double t1 = ClockMs();
        ++w.recreations;
        w.lastRecreate = t1; w.slowSince = 0; w.winN = 0; w.winSum = 0;
        w.before = before; w.after = ok; w.afterN = 0; w.afterSum = 0;
        if (!ok) {
            c.on = false; c.lost = true;
            Log("RR self-check: context %s could not be %s: that signal runs WITHOUT the denoiser (noisy) until the next size / "
                "flag change or a later retry; RT stays on", c.tag, replace ? "re-placed" : "re-created");
            continue;
        }
        c.on = true; c.lost = false;
        Log("RR self-check: context %s %s in %.0f ms on the render thread (%u of %u this raid; was %.1f ms per frame)",
            c.tag, replace ? "re-placed" : "re-created", t1 - t0, w.recreations, kMaxRecreations, (double)before);
        if (!replace) PoolLog("after the self-check re-creation");
    }
}

// RELEASE_SCENE: the contexts stay; the per-raid self-check budget starts again (the best time stays: same size).
void DenoiserRaidEnd()
{
    for (Ctx* c : {&g_ctxA, &g_ctxB, &g_ctxSA, &g_ctxSB}) {
        Ctx::Watch& w = c->watch;
        if (w.recreations) Log("RR self-check: context %s: %u repair(s) this raid", c->tag, w.recreations);
        const float best = w.best;
        w = Ctx::Watch();
        w.best = best;
    }
    if (g_poolHits || g_poolMisses) PoolLog("raid end");
}

// A context the self-check lost: the frame must run that signal without the denoiser.
bool DenoiserLost(uint32_t frameFlags, int view)
{
    const ViewCtx vc = Ctxs(view);
    return ((frameFlags & RT_FF_GI) && vc.a && vc.a->lost) || ((frameFlags & RT_FF_SUN) && vc.b && vc.b->lost);
}

// One view's contexts only (the scope view: release it without touching the main view). GPU idle (caller).
void DenoiserReleaseView(int view)
{
    if (view == RT_VIEW_MAIN) return;
    const ViewCtx vc = Ctxs(view);
    for (Ctx* c : {vc.a, vc.b, vc.c}) {
        if (!c) continue;
        Destroy(*c, true);
        c->watch = Ctx::Watch(); c->on = false; c->lost = false;
    }
}
float DenoiserViewMB(int view)
{
    return (float)((view == RT_VIEW_MAIN ? g_rrBytes.load() : g_rrScopeBytes.load()) / kMiB);
}

void DenoiserFillStats(RtStats& s)
{
    s.rrMB = (float)(g_rrBytes.load() / kMiB);
}

} // namespace rt

// ---- exports (main thread) -----------------------------------------------------------------------------------
extern "C" RT_API int32_t RtConfigureDenoiser(int32_t key, float value)
{
    if (key < kKeyFirst || key > kKeyLast || !std::isfinite(value)) return RT_STATUS_BAD_PARAMS;
    if (value >= 0.0f) {   // the DLL's accepted ranges: out-of-range values would fail ffxConfigure
        switch (key) {
        case FFX_API_CONFIGURE_DENOISER_KEY_MAX_RADIANCE:
        case FFX_API_CONFIGURE_DENOISER_KEY_RADIANCE_CLIP_STD_K:            value = std::fmin(value, kFp16Max); break;
        case FFX_API_CONFIGURE_DENOISER_KEY_DEBUG_VIEW_LINEAR_DEPTH_BOUNDS: value = std::fmax(value, 0.001f); break;
        default:                                                            value = std::fmin(value, 1.0f); break;
        }
    } else {
        value = -1.0f;
    }
    {
        std::lock_guard<std::mutex> lk(g_kvMu);
        g_kv[key] = value;
        g_kvDirty |= 1u << key;
    }
    rt::LogV("RR: %s -> %g queued%s", KeyName(key), (double)value, value < 0.0f ? " (AMD default)" : "");
    return RT_STATUS_OK;
}

extern "C" RT_API int32_t RtGetProviderName(char* buf, int32_t cap)
{
    std::lock_guard<std::mutex> lk(g_nameMu);
    int32_t len = (int32_t)strlen(g_provider);
    if (!buf || cap <= 0) return len;
    int32_t n = len < cap - 1 ? len : cap - 1;
    memcpy(buf, g_provider, (size_t)n);
    buf[n] = '\0';
    return n;
}
