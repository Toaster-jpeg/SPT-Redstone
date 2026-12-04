// Fsr.cpp - AMD FSR 4 upscaling of SPT-Redstone inside ToastRT.dll, written against the public FidelityFX SDK 2.4.0 API headers
// (ffx_api.h, ffx_api_dx12.h, ffx_upscale.h) and the conventions of the game's own FSR 3 path (jitter sign, motion-vector scale,
// reactive-mask parameters, pre-exposure 1, metres per unit 1). C# (FsrFrame) decides every per-frame value; this file maps them
// into the ffx descriptors, owns the D3D12 side (device, shared textures, context, command lists) and reports a status.
// Provider choice: the newest "4.x" provider when FSR 4 is wanted, else the newest "3.x"; an FSR 4 crash in context creation or
// in the dispatch moves the session to FSR 3.1 once.
//
// Devices (RtFsrConfig.deviceMode): OWN = a second D3D12 device made here (Device.cpp CreateSecondDevice) with its own queue and
// shared fence; SHARED = ToastRT's device, queue and shared fence (Device.cpp fence helpers, so the values stay monotonic across
// RT's lists and ours). AUTO = kFsrAutoMode (Fsr.h). A lost shared device fails over to an own device; an own device that is
// lost is made again; at most kFsrMaxFailovers per session.
//
// Per frame (RT_EVENT_FSR_DISPATCH, render thread): D3D11 copies the C# owned RTs into D3D12-created shared
// textures -> shared fence -> D3D12: generate-reactive + upscale (+ sharpening) on one direct list -> shared fence -> D3D11 copies
// the output into the game's destination. Every ffx input is declared FFX_API_RESOURCE_STATE_COMPUTE_READ (compute-legal),
// with explicit barriers COMMON <-> NON_PIXEL_SHADER_RESOURCE / UNORDERED_ACCESS around the dispatches.
// Shared textures are keyed by size and format, never by Unity texture pointer.
//
// Status (RtFsrStats.status): RT_FSR_STATUS_*. Nothing here changes RT's status: every FSR event runs under this file's own
// SEH guard (a crash sets RT_FSR_STATUS_CRASHED) and RT's Healthy() gate does not apply.
//
// 1.4 (feature words fsr-dynres, fsr-debug-view, fsr-scope, fsr-game-input):
//   two contexts on the one device: 0 = the main camera, 1 = the scope camera (RT_FSRF_CTX_SCOPE on RtFsrPrewarm / RtFsrSubmit,
//     events 0x7424..0x7426, RtFsrGetStatsEx). Each has its own Set (context + shared textures), params ring, prewarm request,
//     stats and status; the device, allocator ring and query heap are shared (g_ci = the context of the running event). A
//     context-1 failure sets only context 1's status; device-level failures (loader, device, failovers) apply to both. RELEASE of
//     context 0 releases context 1 too.
//   DYNAMIC_RES (fsr-dynres): the context's maxRenderSize = its creation size; frames up to that size (same output, bits and
//     config) reuse it. Its shared input textures stay at that size and the frame's region (0,0,rw,rh) is copied in
//     (CopySubresourceRegion); the sources are exact frame size. RtFsrStats.renderWidth/Height = the maximum.
//   DEBUG_VIS (fsr-debug-view): a context bit like the others; RT_FSRF_DRAW_DEBUG per frame -> FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW.
//   RtFsrStats.optionalInputs: 0x80000000 | AMD's GET_RESOURCE_REQUIREMENTS optional_resources, asked after each creation.
//   fsr-game-input: p.color may be another D3D11 texture every frame (the game's own); it is described and copied per frame.
#include "RtInternal.h"
#include "Fsr.h"
#include "Interop.h"
#include "ffx_api.h"
#include "dx12/ffx_api_dx12.h"
#include "ffx_upscale.h"
#include <atomic>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

extern "C" int SehGuardCall(void (*fn)(int), int arg);   // compat seh_guard_x64.S: 0 = returned, 1 = an SEH exception was caught

namespace rt {
namespace n1 { bool LogDetail(); }
SkinMotionMergeFn g_skinMotionMerge = nullptr;   // Skin.cpp sets it (RtInternal.h); null = no skin-motion merge

namespace {
constexpr int kFsrSlots = 4;                    // RtFsrFrameParams slots (C#'s ring)
constexpr int kCtxN = 2;                        // 1.4: FSR context 0 (main) and 1 (scope, RT_FSRF_CTX_SCOPE)
int g_ci = 0;                                   // render thread: the context of the running event
constexpr int kA = kFsrAllocRing;
const wchar_t kLoaderDll[] = L"amd_fidelityfx_loader_dx12.dll";
const wchar_t kUpscalerDll[] = L"amd_fidelityfx_upscaler_dx12.dll";

// ---- log ----------------------------------------------------------------------------------------------------------------
// Every line gets the "[fsr] " prefix by string-literal concatenation (all call sites pass a literal format); Log's own line
// limit applies, there is no buffer of our own.
#define UPSCALE_LOG(fmt, ...) Log("[fsr] " fmt, ##__VA_ARGS__)
std::atomic<uint32_t> g_cfgFlags{0};
bool Verbose() { return n1::LogDetail() || (g_cfgFlags.load() & RT_FSRC_VERBOSE); }
#define UPSCALE_LOG_VERBOSE(...) do { if (Verbose()) UPSCALE_LOG(__VA_ARGS__); } while (0)

std::string U8(const wchar_t* w)
{
    char b[MAX_PATH * 3] = {};
    if (w) WideCharToMultiByte(CP_UTF8, 0, w, -1, b, sizeof(b) - 1, nullptr, nullptr);
    return b;
}

// ---- SEH guard (own: a crash here must not set RT's status) -------------------------------------------------------------
struct GFrame { void (*fn)(void*); void* ctx; bool cxx; };
thread_local GFrame* t_g = nullptr;
void GTramp(int)
{
    GFrame* f = t_g;
    if (!f || !f->fn) return;
    try { f->fn(f->ctx); } catch (...) { f->cxx = true; }
}
bool FGuard(void (*fn)(void*), void* ctx)   // false = an SEH or C++ exception was caught (destructors of faulting frames skipped)
{
    GFrame fr{fn, ctx, false};
    GFrame* prev = t_g;
    t_g = &fr;
    int caught = SehGuardCall(GTramp, 0);
    t_g = prev;
    return !caught && !fr.cxx;
}

// ---- state shared with the main thread ----------------------------------------------------------------------------------
std::mutex g_cfgMx;
uint32_t g_cfgMode = RT_FSR_DEV_AUTO;
uint64_t g_cfgProvider = 0;
std::wstring g_cfgDir;
uint32_t g_cfgSeq = 0;                       // bumped by RtFsrConfigure

struct Prewarm { int32_t rw = 0, rh = 0, ow = 0, oh = 0; uint32_t flags = 0; bool valid = false; };
Prewarm g_pw[kCtxN];                         // under g_cfgMx, per context

std::mutex g_ringMx;
RtFsrFrameParams g_fsrSlots[kCtxN][kFsrSlots] = {};

std::atomic<int32_t> g_status{RT_FSR_STATUS_NOT_READY};   // device / context 0
std::atomic<int32_t> g_status1{RT_FSR_STATUS_OK};         // context 1's own failures (device-level ones are g_status)
std::timed_mutex g_stMx;
RtFsrStats g_st[kCtxN] = {};                 // published copies (status comes from g_status / g_status1)

std::mutex g_provMx;
struct Provider { uint64_t id; char name[64]; };
std::vector<Provider> g_prov;

void SetErrorV(int ctx, int32_t status, const char* fmt, va_list a)
{
    char b[600];
    vsnprintf(b, sizeof(b), fmt, a);
    if (ctx == 1) g_status1.store(status); else g_status.store(status);
    if (ctx == 1) UPSCALE_LOG("scope context: status %d: %s", status, b); else UPSCALE_LOG("status %d: %s", status, b);
    std::unique_lock<std::timed_mutex> l(g_stMx, std::defer_lock);
    if (l.try_lock_for(std::chrono::milliseconds(20))) snprintf(g_st[ctx].lastError, sizeof(g_st[ctx].lastError), "%s", b);
}
// A failure of the running event's context (context 1: only the scope context stops).
void SetError(int32_t status, const char* fmt, ...) { va_list a; va_start(a, fmt); SetErrorV(g_ci, status, fmt, a); va_end(a); }
// A device-level failure: both contexts (it is stored as context 0's status, which context 1 reports too).
void SetErrorDev(int32_t status, const char* fmt, ...) { va_list a; va_start(a, fmt); SetErrorV(0, status, fmt, a); va_end(a); }
// Codes that stop the path for the session: every failure group (10..33) except DEVICE_LOST (recovering).
bool Hard(int32_t s) { return s >= RT_FSR_STATUS_LOADER && s != RT_FSR_STATUS_DEVICE_LOST; }
// The status a context reports: context 1 shows the device / start-up status while that is not OK-able, else its own.
int32_t CtxStatus(int c)
{
    const int32_t g = g_status.load();
    if (c == 0 || g == RT_FSR_STATUS_NOT_READY || Hard(g) || g == RT_FSR_STATUS_DEVICE_LOST) return g;
    const int32_t own = g_status1.load();
    return own != RT_FSR_STATUS_OK ? own : g;
}

// ---- render-thread state ----------------------------------------------------------------------------------------------------
HMODULE g_loader = nullptr;
PfnFfxCreateContext fCreate = nullptr;
PfnFfxDestroyContext fDestroy = nullptr;
PfnFfxQuery fQuery = nullptr;
PfnFfxDispatch fDispatch = nullptr;
uint64_t g_id31 = 0, g_id4 = 0;              // newest "3.x" / "4.x" provider ids
bool g_force31 = false;                      // the FSR 4 provider crashed this session: 3.1.x from now on
int g_failovers = 0;
bool g_pendingFailover = false;              // the device was lost: the next DISPATCH makes an own device
bool g_testFailoverDone = false;
bool g_testRemoveDone = false;                // RT_FSRC_TEST_REMOVE_DEVICE acted (once per session)
uint32_t g_contexts[kCtxN] = {};

struct Dev {
    int kind = 0;                            // 0 none, RT_FSR_DEV_SHARED, RT_FSR_DEV_OWN
    ComPtr<ID3D12Device5> d12;
    ComPtr<ID3D12CommandQueue> q;
    SecondDevice sec;                        // own only
    ComPtr<ID3D12Fence> f12;                 // own only (shared: G().fence12)
    ComPtr<ID3D11Fence> f11;
    uint64_t val = 0, last11 = 0, last12 = 0, waited11 = 0, waited12 = 0;
    HANDLE ev = nullptr;
    ComPtr<ID3D12CommandAllocator> alloc[kA];
    ComPtr<ID3D12GraphicsCommandList> list[kA];
    uint64_t allocatorDone[kA] = {};
    bool allocTimed[kA] = {};
    int allocCtx[kA] = {};                   // 1.4: the context whose dispatch used allocator slot k (its timings go there)
    ComPtr<ID3D12QueryHeap> qh;
    ComPtr<ID3D12Resource> rb;               // readback: kA x 2 timestamps
    uint64_t tsFreq = 0;
    uint64_t lastSignal = 0;                 // newest D3D12 signal after FSR work
    uint32_t next = 0;
};

struct Tex { ComPtr<ID3D12Resource> r12; ComPtr<ID3D11Texture2D> t11; uint32_t w = 0, h = 0; DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN; double mb = 0; };
struct Set {
    ffxContext ctx = nullptr;
    uint32_t rw = 0, rh = 0, ow = 0, oh = 0, contextWord = 0;
    uint64_t providerId = 0;
    uint32_t cfgKey = 0;                     // provider-relevant config when created
    bool isFsr4 = false, first = true;
    uint32_t frames = 0;                     // dispatches since creation (the first ones allocate inside ffx: not timed)
    char provider[48] = {};
    double ctxMB = 0, createMs = 0;
    Tex color, depth, motion, opaque, preUpscale, out;
    ComPtr<ID3D12Resource> reactive;
    uint32_t reactW = 0, reactH = 0;
    double reactMB = 0;                      // the R8 mask's allocation (counted in RtFsrStats.vramTexturesMB)
    uint32_t optional = 0;                   // 1.4 RtFsrStats.optionalInputs: 0x80000000 | AMD's optional_resources (0 = not asked)
};

// D3D11 timestamps per allocator slot: t0 before copy-in, t1 after it, t2 after copy-out
struct Q11 { ComPtr<ID3D11Query> dj, t0, t1, t2; bool pending = false; };
// COM objects of this module live in one heap object that is never deleted: nothing is released by a static destructor at
// process exit (DLL detach). FsrShutdown releases them in order while the devices still exist.
struct RenderState {
    ComPtr<ID3D11Device5> d11;
    ComPtr<ID3D11DeviceContext4> ctx11;
    Dev dev;
    Set set[kCtxN];
    Q11 q11[kA];
};
RenderState& g_rs = *new RenderState();
ComPtr<ID3D11Device5>& g_d11 = g_rs.d11;
ComPtr<ID3D11DeviceContext4>& g_ctx11 = g_rs.ctx11;
Dev& g_dev = g_rs.dev;
Set& CS() { return g_rs.set[g_ci]; }        // the running event's context
Q11 (&g_q11)[kA] = g_rs.q11;

struct Acc { double disp = 0, span = 0, copy = 0, cpu = 0; int nd = 0, ns = 0, nc = 0, ncpu = 0; LARGE_INTEGER start = {}; };
Acc g_accs[kCtxN];
double g_qpcMs = 0;

// [rthitch] lines: at most kHitchLines per kHitchWindowMs window; the window restarts kHitchWindowMs after it opened.
constexpr int kHitchLines = 20;
constexpr double kHitchWindowMs = 10000.0;
constexpr double kHitchDispatchMs = 20.0;    // a DISPATCH this long on the render thread gets a stage line (the hitch probe's limit)
LARGE_INTEGER g_hitchWindow = {};
int g_hitchUsed = 0;
bool HitchAllowed()
{
    LARGE_INTEGER now; QueryPerformanceCounter(&now);
    if (!g_hitchWindow.QuadPart || (now.QuadPart - g_hitchWindow.QuadPart) * g_qpcMs >= kHitchWindowMs) { g_hitchWindow = now; g_hitchUsed = 0; }
    if (g_hitchUsed >= kHitchLines) return false;
    ++g_hitchUsed;
    return true;
}

// Stopwatch of one DISPATCH on the render thread: StepMark(k) adds the time since the previous mark (or the reset) to step k.
enum FsrStep { kStepAllocWait, kStepTexChange, kStepContext, kStepCopyIn, kStepRecord, kStepSubmit, kStepCopyOut, kStepCount };
const char* const kStepName[kStepCount] = {"allocator wait", "texture change", "context create", "copy-in + D3D11 flush",
                                           "record (ffx)", "submit", "copy-out"};
struct StepTimes {
    double ms[kStepCount] = {};
    LARGE_INTEGER last = {};
    bool armed = false;                      // reset in this event (the event may stop before the first step)
};
StepTimes g_steps;
void StepReset() { g_steps = StepTimes(); QueryPerformanceCounter(&g_steps.last); g_steps.armed = true; }
void StepMark(int k)
{
    LARGE_INTEGER now; QueryPerformanceCounter(&now);
    g_steps.ms[k] += (now.QuadPart - g_steps.last.QuadPart) * g_qpcMs;
    g_steps.last = now;
}
uint32_t g_disjoint = 0, g_dispatches = 0;

int g_ffxMsgs = 0;
int g_reactiveFailLogs = 0;                  // generate-reactive failures logged this session (at most 5)
// generate-reactive parameters: the values the game's own FSR 3 gives its reactive shader
constexpr float kReactiveScale = 1.0f;
constexpr float kReactiveCutoff = 0.2f;
constexpr float kReactiveCutoffOptic = 0.05f; // optic or collimator on screen: more of the scope view counts as reactive
constexpr float kReactiveBinary = 0.9f;
void FfxMessage(uint32_t type, const wchar_t* msg)
{
    if (++g_ffxMsgs > 40) return;
    UPSCALE_LOG("ffx %s: %s", type == FFX_API_MESSAGE_TYPE_ERROR ? "error" : "warning", U8(msg).c_str());
}

// ---- stats ------------------------------------------------------------------------------------------------------------------
// f(stats of context c) under the stats lock (5 ms try; a busy reader only delays the update)
template <class F> void WithStats(F f, int c = -1)
{
    std::unique_lock<std::timed_mutex> l(g_stMx, std::defer_lock);
    if (l.try_lock_for(std::chrono::milliseconds(5))) f(g_st[c < 0 ? g_ci : c]);
}
double TexMB(const Set& x) { return x.color.mb + x.depth.mb + x.motion.mb + x.opaque.mb + x.preUpscale.mb + x.out.mb + x.reactMB; }
void PublishSet()
{
    std::unique_lock<std::timed_mutex> l(g_stMx, std::defer_lock);
    if (!l.try_lock_for(std::chrono::milliseconds(5))) return;
    for (int c = 0; c < kCtxN; ++c) {
        RtFsrStats& s = g_st[c];
        const Set& x = g_rs.set[c];
        s.deviceInUse = (uint32_t)g_dev.kind;
        s.failovers = (uint32_t)g_failovers;
        s.contextsCreated = g_contexts[c];
        s.isFsr4 = x.ctx && x.isFsr4 ? 1u : 0u;
        s.renderWidth = x.ctx ? (int32_t)x.rw : 0;  s.renderHeight = x.ctx ? (int32_t)x.rh : 0;   // DYNAMIC_RES: the maximum
        s.upscaleWidth = x.ctx ? (int32_t)x.ow : 0; s.upscaleHeight = x.ctx ? (int32_t)x.oh : 0;
        s.providerId = x.ctx ? x.providerId : 0;
        snprintf(s.provider, sizeof(s.provider), "%s", x.ctx ? x.provider : "");
        s.vramContextMB = (float)(x.ctx ? x.ctxMB : 0.0);
        s.vramTexturesMB = (float)TexMB(x);
        s.lastCreateMs = (float)x.createMs;
        s.optionalInputs = x.ctx ? x.optional : 0u;
    }
}
void AccAdd(double& sum, int& n, double v) { if (v >= 0) { sum += v; ++n; } }
void AccPublish(bool force, int c)
{
    Acc& A = g_accs[c];
    LARGE_INTEGER now; QueryPerformanceCounter(&now);
    if (!A.start.QuadPart) A.start = now;
    if (!force && (now.QuadPart - A.start.QuadPart) * g_qpcMs < 250.0) return;
    WithStats([&A](RtFsrStats& s) {
        s.gpuMsDispatch = A.nd ? (float)(A.disp / A.nd) : -1.f;
        s.gpuMsSpan = A.ns ? (float)(A.span / A.ns) : -1.f;
        s.gpuMsCopyIn = A.nc ? (float)(A.copy / A.nc) : -1.f;
        s.cpuMsEvent = A.ncpu ? (float)(A.cpu / A.ncpu) : -1.f;
    }, c);
    A = Acc();
    A.start = now;
}

// ---- device -----------------------------------------------------------------------------------------------------------------
ID3D12Fence* F12(Dev& d) { return d.kind == RT_FSR_DEV_SHARED ? G().fence12.Get() : d.f12.Get(); }

uint64_t Sig11(Dev& d)
{
    if (d.kind == RT_FSR_DEV_SHARED) return Signal11();
    if (d.last12 > d.waited11) { g_ctx11->Wait(d.f11.Get(), d.last12); d.waited11 = d.last12; }
    uint64_t v = ++d.val;
    g_ctx11->Signal(d.f11.Get(), v);
    g_ctx11->Flush();
    d.last11 = v;
    return v;
}
void Wait12On(Dev& d, uint64_t v)
{
    if (d.kind == RT_FSR_DEV_SHARED) { Wait12(v); return; }
    if (!v || v <= d.waited12) return;
    d.q->Wait(d.f12.Get(), v);
    d.waited12 = v;
}
uint64_t Sig12(Dev& d)
{
    uint64_t v;
    if (d.kind == RT_FSR_DEV_SHARED) {
        v = Signal12();
    } else {
        if (d.last11 > d.waited12) { d.q->Wait(d.f12.Get(), d.last11); d.waited12 = d.last11; }
        v = ++d.val;
        d.q->Signal(d.f12.Get(), v);
        d.last12 = v;
    }
    d.lastSignal = v;
    return v;
}
void Wait11On(Dev& d, uint64_t v)
{
    if (d.kind == RT_FSR_DEV_SHARED) { Wait11(v, true); return; }
    if (!v || v <= d.waited11) return;
    if (d.d12 && FAILED(d.d12->GetDeviceRemovedReason())) return;   // never queue a D3D11 wait that may not come
    g_ctx11->Wait(d.f11.Get(), v);
    d.waited11 = v;
}
// false = timed out or the device is gone
bool CpuWait(Dev& d, uint64_t v, DWORD ms)
{
    ID3D12Fence* f = F12(d);
    if (!v || !f) return true;
    auto t0 = std::chrono::steady_clock::now();
    for (;;) {
        uint64_t done = f->GetCompletedValue();
        if (done == UINT64_MAX) return false;
        if (done >= v) return true;
        DWORD spent = (DWORD)std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
        if (spent >= ms || !d.ev || FAILED(f->SetEventOnCompletion(v, d.ev))) return false;
        WaitForSingleObject(d.ev, ms - spent);
    }
}

bool SharedLost()
{
    Gpu& g = G();
    if (!DeviceHealthy() || !g.d12 || !g.queue || !g.fence12 || !g.ctx11 || !g.fence11) return true;
    if (FAILED(g.d12->GetDeviceRemovedReason())) return true;
    if (g.fence12->GetCompletedValue() == UINT64_MAX) return true;
    return Status() == RT_STATUS_DEVICE_LOST;
}
bool SharedUsable() { return !SharedLost() && G().d11.Get() == g_d11.Get(); }
int WantKind()
{
    uint32_t m;
    { std::lock_guard<std::mutex> l(g_cfgMx); m = g_cfgMode; }
    if (m == RT_FSR_DEV_AUTO || m > RT_FSR_DEV_OWN) m = kFsrAutoMode;
    if (m != RT_FSR_DEV_SHARED || g_failovers > 0) return RT_FSR_DEV_OWN;   // after a failover the session stays on its own device
    return SharedUsable() ? RT_FSR_DEV_SHARED : RT_FSR_DEV_OWN;
}

bool DevCommon(Dev& d)
{
    for (int k = 0; k < kA; ++k) {
        if (FAILED(d.d12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&d.alloc[k])))) return false;
        if (FAILED(d.d12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, d.alloc[k].Get(), nullptr, IID_PPV_ARGS(&d.list[k])))) return false;
        d.list[k]->Close();
        d.list[k]->SetName(L"ToastRT FSR list");
        d.allocatorDone[k] = 0; d.allocTimed[k] = false;
    }
    D3D12_QUERY_HEAP_DESC qd = {}; qd.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qd.Count = kA * 2;
    if (FAILED(d.d12->CreateQueryHeap(&qd, IID_PPV_ARGS(&d.qh)))) return false;
    D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_READBACK;
    D3D12_RESOURCE_DESC bd = {}; bd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; bd.Width = kA * 2 * 8; bd.Height = 1;
    bd.DepthOrArraySize = 1; bd.MipLevels = 1; bd.SampleDesc.Count = 1; bd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    if (FAILED(d.d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&d.rb)))) return false;
    if (FAILED(d.q->GetTimestampFrequency(&d.tsFreq))) d.tsFreq = 0;
    if (!d.ev) d.ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    d.next = 0; d.lastSignal = 0;
    for (Q11& q : g_q11) q.pending = false;
    return d.ev != nullptr;
}

void DevDestroy(Dev& d)
{
    if (!d.kind) return;
    if (!CpuWait(d, d.lastSignal, 2000)) UPSCALE_LOG("device release: the GPU did not finish our last work (lost or busy): releasing anyway");
    for (int k = 0; k < kA; ++k) { d.list[k].Reset(); d.alloc[k].Reset(); }
    d.qh.Reset(); d.rb.Reset(); d.f11.Reset(); d.f12.Reset(); d.q.Reset(); d.d12.Reset();
    if (d.kind == RT_FSR_DEV_OWN) ReleaseSecondDevice(d.sec);
    if (d.ev) CloseHandle(d.ev);
    d = Dev();
}

int32_t DevCreate(Dev& d, int kind)
{
    d = Dev();
    if (kind == RT_FSR_DEV_SHARED) {
        Gpu& g = G();
        d.kind = RT_FSR_DEV_SHARED; d.d12 = g.d12; d.q = g.queue;
        if (!DevCommon(d)) { DevDestroy(d); return RT_FSR_STATUS_DEVICE; }
        UPSCALE_LOG("device: shared with ray tracing (\"%s\")", g.adapterName);
        return RT_FSR_STATUS_OK;
    }
    const int32_t r = CreateSecondDevice(g_d11.Get(), AgilityDirA(), (InitFlags() & RT_INIT_DRED) != 0, "[fsr] own device", d.sec);
    if (r != RT_STATUS_OK) { d = Dev(); return r == RT_STATUS_NO_INTEROP ? RT_FSR_STATUS_INTEROP : RT_FSR_STATUS_DEVICE; }
    d.kind = RT_FSR_DEV_OWN; d.d12 = d.sec.d12;
    d.d12->SetName(L"ToastRT FSR device");
    D3D12_COMMAND_QUEUE_DESC qd = {}; qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    if (FAILED(d.d12->CreateCommandQueue(&qd, IID_PPV_ARGS(&d.q)))) { DevDestroy(d); return RT_FSR_STATUS_DEVICE; }
    d.q->SetName(L"ToastRT FSR direct queue");
    if (FAILED(d.d12->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&d.f12)))) { DevDestroy(d); return RT_FSR_STATUS_INTEROP; }
    HANDLE h = nullptr;
    HRESULT hr = d.d12->CreateSharedHandle(d.f12.Get(), nullptr, GENERIC_ALL, nullptr, &h);
    if (SUCCEEDED(hr)) { hr = g_d11->OpenSharedFence(h, IID_PPV_ARGS(&d.f11)); CloseHandle(h); }
    if (FAILED(hr)) { UPSCALE_LOG("own device: shared fence not opened in D3D11 (0x%08lx)", (unsigned long)hr); DevDestroy(d); return RT_FSR_STATUS_INTEROP; }
    if (!DevCommon(d)) { DevDestroy(d); return RT_FSR_STATUS_DEVICE; }
    UPSCALE_LOG("device: own (%s)", d.sec.agility ? "Agility 616" : "OS D3D12 runtime");
    return RT_FSR_STATUS_OK;
}

// ---- shared textures -------------------------------------------------------------------------------------------------------
bool CheckLost();

// One interop texture on d (FSR's own or the shared device), opened by Unity's D3D11 device; debug name "ToastRT FSR <name>".
// The old texture is dropped first (the caller made sure the GPU is done with it), so the two never coexist in VRAM.
bool FsrPairCreate(Dev& d, Tex& t, uint32_t w, uint32_t h, DXGI_FORMAT fmt, bool uav, const char* name)
{
    t = Tex();
    char full[64];
    snprintf(full, sizeof(full), "ToastRT FSR %s", name);
    InteropRequest rq;
    rq.d12 = d.d12.Get(); rq.d11 = g_d11.Get();
    rq.w = w; rq.h = h; rq.fmt = fmt; rq.uav = uav; rq.name = full;
    InteropPair p;
    if (!InteropPairCreate(rq, p)) return false;
    t.r12 = p.r12; t.t11 = p.t11; t.w = p.w; t.h = p.h; t.fmt = p.fmt;
    t.mb = p.bytes / 1048576.0;
    return true;
}

// Make t match (w, h, fmt) unless it already does. The device must be idle for the old texture (caller).
bool EnsureTex(Dev& d, Tex& t, uint32_t w, uint32_t h, DXGI_FORMAT fmt, bool uav, const char* name)
{
    if (t.r12 && t.w == w && t.h == h && t.fmt == fmt) return true;
    return FsrPairCreate(d, t, w, h, fmt, uav, name);
}

// The private R8 reactive mask at the render size (never shared). It starts in UNORDERED_ACCESS: every dispatch list moves it
// UAV -> read -> UAV. Replacing it needs our last work finished (the dispatch path waits on lastSignal before any texture change).
bool ReactiveMaskFit(Dev& d, Set& s, uint32_t w, uint32_t h)
{
    if (s.reactive && s.reactW == w && s.reactH == h) return true;
    s.reactive.Reset(); s.reactW = s.reactH = 0; s.reactMB = 0;
    D3D12_RESOURCE_DESC rd = {};
    rd.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    rd.Width = w; rd.Height = h; rd.DepthOrArraySize = 1; rd.MipLevels = 1;
    rd.Format = DXGI_FORMAT_R8_UNORM; rd.SampleDesc.Count = 1;
    rd.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
    rd.Flags = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    const HRESULT hr = d.d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &rd, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, nullptr,
                                                      IID_PPV_ARGS(&s.reactive));
    if (FAILED(hr)) {
        s.reactive.Reset();
        UPSCALE_LOG("reactive mask %ux%u R8_UNORM: create failed 0x%08lx", w, h, (unsigned long)hr);
        return false;
    }
    s.reactive->SetName(L"ToastRT FSR reactive");
    s.reactW = w; s.reactH = h;
    const D3D12_RESOURCE_ALLOCATION_INFO ai = d.d12->GetResourceAllocationInfo(0, 1, &rd);
    s.reactMB = ai.SizeInBytes == UINT64_MAX ? 0.0 : ai.SizeInBytes / 1048576.0;
    return true;
}

// ---- context ------------------------------------------------------------------------------------------------------------------
struct CreateCall { ffxContext* ctx; ffxCreateContextDescHeader* desc; ffxReturnCode_t rc; };
void CreateBody(void* p) { auto* c = static_cast<CreateCall*>(p); c->rc = fCreate(c->ctx, c->desc, nullptr); }
struct DestroyCall { ffxContext* ctx; };
void DestroyBody(void* p) { auto* c = static_cast<DestroyCall*>(p); fDestroy(c->ctx, nullptr); }
struct DispatchCall { ffxContext* ctx; const ffxDispatchDescHeader* desc; ffxReturnCode_t rc; };
void DispatchBody(void* p) { auto* c = static_cast<DispatchCall*>(p); c->rc = fDispatch(c->ctx, c->desc); }
struct QueryCall { ffxContext* ctx; ffxQueryDescHeader* desc; ffxReturnCode_t rc; };
void QueryBody(void* p) { auto* c = static_cast<QueryCall*>(p); c->rc = fQuery(c->ctx, c->desc); }
// ffxQuery under the guard: OK only when the call returned and reported success (a provider may fault on an unsupported GPU).
bool GuardedQuery(ffxContext* ctx, ffxQueryDescHeader* desc)
{
    QueryCall q{ctx, desc, FFX_API_RETURN_ERROR};
    return FGuard(QueryBody, &q) && q.rc == FFX_API_RETURN_OK;
}

void DropSet(Dev& d, Set& s)
{
    if (s.ctx || s.color.r12) {
        if (!CpuWait(d, d.lastSignal, 2000)) UPSCALE_LOG("release: the GPU did not finish our last work: releasing anyway");
    }
    if (s.ctx) {
        DestroyCall c{&s.ctx};
        if (!FGuard(DestroyBody, &c)) UPSCALE_LOG("ffxDestroyContext crashed (caught): the context is dropped");
    }
    s = Set();
    PublishSet();
}

// The flags word's context bits are AMD's own FFX_UPSCALE_ENABLE_* values (ToastRT.h): they pass through unchanged. AMD's
// DEBUG_CHECKING comes from the config switch RT_FSRC_DEBUG_CHECKING. Every other bit of the word is ours or reserved.
static_assert(RT_FSRF_HDR == FFX_UPSCALE_ENABLE_HIGH_DYNAMIC_RANGE && RT_FSRF_DEPTH_INVERTED == FFX_UPSCALE_ENABLE_DEPTH_INVERTED &&
              RT_FSRF_DEPTH_INFINITE == FFX_UPSCALE_ENABLE_DEPTH_INFINITE && RT_FSRF_AUTO_EXPOSURE == FFX_UPSCALE_ENABLE_AUTO_EXPOSURE,
              "RT_FSRF_* context bits must equal AMD's FFX_UPSCALE_ENABLE_* values");
// 1.4: DYNAMIC_RESOLUTION (fsr-dynres) and DEBUG_VISUALIZATION (fsr-debug-view) pass through as well (RT_FSRF_AMD_MASK 0x279).
static_assert(RT_FSRF_DYNAMIC_RES == FFX_UPSCALE_ENABLE_DYNAMIC_RESOLUTION && RT_FSRF_DEBUG_VIS == FFX_UPSCALE_ENABLE_DEBUG_VISUALIZATION &&
              kFsrAmdMask == (RT_FSRF_HDR | RT_FSRF_DEPTH_INVERTED | RT_FSRF_DEPTH_INFINITE | RT_FSRF_AUTO_EXPOSURE | RT_FSRF_DYNAMIC_RES | RT_FSRF_DEBUG_VIS),
              "RT_FSRF_AMD_MASK = the four 1.3 context bits + DYNAMIC_RES + DEBUG_VIS (AMD's values)");
static_assert((kFsrAmdMask & (FFX_UPSCALE_ENABLE_DEBUG_CHECKING | FFX_UPSCALE_ENABLE_MOTION_VECTORS_JITTER_CANCELLATION |
                              FFX_UPSCALE_ENABLE_DISPLAY_RESOLUTION_MOTION_VECTORS)) == 0,
              "only the six context bits pass through");
static_assert(((RT_FSRF_DRAW_DEBUG | RT_FSRF_CTX_SCOPE) & kFsrCtxFlagMask) == 0, "per-frame / routing bits never enter the context word");
uint32_t AmdFlagsFor(uint32_t word)
{
    return (word & kFsrAmdMask) | ((g_cfgFlags.load() & RT_FSRC_DEBUG_CHECKING) ? (uint32_t)FFX_UPSCALE_ENABLE_DEBUG_CHECKING : 0u);
}

uint32_t CfgKey()
{
    std::lock_guard<std::mutex> l(g_cfgMx);
    return (uint32_t)(g_cfgProvider * 2654435761u) ^ (g_cfgFlags.load() & (RT_FSRC_PREFER_31 | RT_FSRC_DEBUG_CHECKING)) ^ (g_force31 ? 0x100u : 0u);
}

// Provider id for a new context: an explicit id from RtFsrConfigure wins; otherwise the newest 4.x when FSR 4 is wanted (0 = the
// loader's default when there is none), else the newest 3.x (0 when there is none).
uint64_t PickProvider(uint32_t word)
{
    uint64_t explicitId;
    { std::lock_guard<std::mutex> l(g_cfgMx); explicitId = g_cfgProvider; }
    if (explicitId) return explicitId;
    const bool wantFsr4 = (word & RT_FSRF_PREFER_FSR4) && !(g_cfgFlags.load() & RT_FSRC_PREFER_31) && !g_force31;
    return wantFsr4 ? g_id4 : g_id31;
}

// Dotted version names compared as numbers, part by part: "3.1.10" > "3.1.9" (plain string order would say the opposite).
// < 0, 0 or > 0 like strcmp. Text after the numeric parts is ignored.
int CompareVersions(const char* a, const char* b)
{
    for (;;) {
        char* endA = nullptr; char* endB = nullptr;
        const unsigned long x = strtoul(a, &endA, 10), y = strtoul(b, &endB, 10);
        if (x != y) return x < y ? -1 : 1;
        const bool moreA = *endA == '.', moreB = *endB == '.';
        if (!moreA || !moreB) return (int)moreA - (int)moreB;
        a = endA + 1; b = endB + 1;
    }
}

// The upscale providers the loader offers for this device -> g_prov; g_id4 / g_id31 = the newest "4.x" / "3.x" (0 = none).
void QueryProviders(ID3D12Device* dev)
{
    ffxQueryDescGetVersions vq = {};
    vq.header.type = FFX_API_QUERY_DESC_TYPE_GET_VERSIONS;
    vq.createDescType = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
    vq.device = dev;
    uint64_t listed = 0;
    vq.outputCount = &listed;                // ids and names null: the first call only counts
    if (!GuardedQuery(nullptr, &vq.header)) listed = 0;
    const uint64_t count = listed;
    std::vector<uint64_t> idList((size_t)count, 0);
    std::vector<const char*> nameList((size_t)count, nullptr);
    if (count) {
        vq.versionIds = idList.data();          // capacity = count; the loader writes back how many it filled
        vq.versionNames = nameList.data();
        if (!GuardedQuery(nullptr, &vq.header)) listed = 0;
        if (listed > count) listed = count;
    }
    std::vector<Provider> found;
    found.reserve((size_t)count);            // best4 / best3 point into it: no reallocation while the list is built
    const char* best4 = nullptr; const char* best3 = nullptr;
    uint64_t id4 = 0, id3 = 0;
    std::string list;
    for (size_t i = 0; i < (size_t)listed; ++i) {
        Provider pr = {};
        pr.id = idList[i];
        snprintf(pr.name, sizeof(pr.name), "%s", nameList[i] ? nameList[i] : "?");
        found.push_back(pr);
        const char* n = found.back().name;
        if (!strncmp(n, "4.", 2) && (!best4 || CompareVersions(n, best4) > 0)) { best4 = n; id4 = pr.id; }
        if (!strncmp(n, "3.", 2) && (!best3 || CompareVersions(n, best3) > 0)) { best3 = n; id3 = pr.id; }
        char item[96];
        snprintf(item, sizeof(item), "%s%s (0x%llx)", list.empty() ? "" : ", ", pr.name, (unsigned long long)pr.id);
        list += item;
    }
    g_id4 = id4;
    g_id31 = id3;
    UPSCALE_LOG("upscale providers: %s; FSR 4: %s, FSR 3: %s", list.empty() ? "none" : list.c_str(), best4 ? best4 : "none", best3 ? best3 : "none");
    std::lock_guard<std::mutex> l(g_provMx);
    g_prov.swap(found);
}

// A new upscale context for (rw x rh -> ow x oh) with the context bits of `word`. At most two attempts: after an FSR 4 crash the
// session moves to the 3.x provider (FSR 4 needs an RDNA 4 GPU; elsewhere its provider can fault inside creation); after a plain
// failure with an explicit provider the loader's default is tried. False = status RT_FSR_STATUS_CONTEXT set.
bool CreateCtx(Dev& d, Set& s, uint32_t rw, uint32_t rh, uint32_t ow, uint32_t oh, uint32_t word, const char* how)
{
    const uint32_t amdCreateFlags = AmdFlagsFor(word);
    uint64_t id = PickProvider(word);

    // descriptor chain: upscale -> DX12 backend -> API version -> (provider override, only for an explicit id)
    ffxCreateContextDescUpscale up = {};
    up.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE;
    up.flags = amdCreateFlags;
    up.maxRenderSize = {rw, rh};
    up.maxUpscaleSize = {ow, oh};
    up.fpMessage = FfxMessage;
    ffxCreateBackendDX12Desc onDx12 = {};
    onDx12.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12;
    onDx12.device = d.d12.Get();
    ffxCreateContextDescUpscaleVersion apiVer = {};
    apiVer.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_UPSCALE_VERSION;
    apiVer.version = FFX_UPSCALER_VERSION;
    ffxOverrideVersion pin = {};
    pin.header.type = FFX_API_DESC_TYPE_OVERRIDE_VERSION;
    up.header.pNext = &onDx12.header;
    onDx12.header.pNext = &apiVer.header;

    // AMD's VRAM estimate for this provider and size (0 when the provider does not answer)
    FfxApiEffectMemoryUsage usage = {};
    ffxQueryDescUpscaleGetGPUMemoryUsageV2 mq = {};
    mq.header.type = FFX_API_QUERY_DESC_TYPE_UPSCALE_GPU_MEMORY_USAGE_V2;
    mq.device = d.d12.Get();
    mq.maxRenderSize = {rw, rh};
    mq.maxUpscaleSize = {ow, oh};
    mq.flags = amdCreateFlags;
    mq.gpuMemoryUsageUpscaler = &usage;
    pin.versionId = id;
    mq.header.pNext = id ? &pin.header : nullptr;
    const double estMB = GuardedQuery(nullptr, &mq.header) ? usage.totalUsageInBytes / 1048576.0 : 0.0;

    LARGE_INTEGER t0, t1;
    QueryPerformanceCounter(&t0);
    bool crashed = false;
    ffxReturnCode_t rc = FFX_API_RETURN_ERROR;
    for (int attempt = 1; attempt <= 2; ++attempt) {
        pin.versionId = id;
        apiVer.header.pNext = id ? &pin.header : nullptr;
        s.ctx = nullptr;
        CreateCall call{&s.ctx, &up.header, FFX_API_RETURN_ERROR};
        crashed = !FGuard(CreateBody, &call);
        rc = call.rc;
        if (!crashed && rc == FFX_API_RETURN_OK && s.ctx) break;
        s.ctx = nullptr;                     // whatever a failed or faulting creation left behind is not used
        if (attempt == 2) break;
        if (crashed && id && id == g_id4 && !g_force31) {
            UPSCALE_LOG("FSR 4 provider crashed while creating the context (caught): FSR 3.1 for the rest of this session");
            g_force31 = true;
            id = g_id31;
        } else if (!crashed && id) {
            UPSCALE_LOG("context creation with provider 0x%llx failed (rc %u): trying the loader's default provider", (unsigned long long)id, (unsigned)rc);
            id = 0;
        } else {
            break;
        }
    }
    QueryPerformanceCounter(&t1);
    if (!s.ctx) {
        SetError(RT_FSR_STATUS_CONTEXT, "context %ux%u -> %ux%u not created: %s (rc %u)", rw, rh, ow, oh, crashed ? "crashed" : "failed", (unsigned)rc);
        return false;
    }

    s.rw = rw; s.rh = rh; s.ow = ow; s.oh = oh;
    s.contextWord = word & kFsrCtxFlagMask;
    s.providerId = id;
    s.cfgKey = CfgKey();
    s.first = true;
    s.ctxMB = estMB;
    s.createMs = (t1.QuadPart - t0.QuadPart) * g_qpcMs;
    // the provider that actually serves the context (the loader's default resolves to a concrete version here)
    ffxQueryGetProviderVersion live = {};
    live.header.type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
    if (GuardedQuery(&s.ctx, &live.header) && live.versionName) {
        snprintf(s.provider, sizeof(s.provider), "%s", live.versionName);
        if (live.versionId) s.providerId = live.versionId;
    } else {
        snprintf(s.provider, sizeof(s.provider), "unknown");
    }
    s.isFsr4 = strncmp(s.provider, "4.", 2) == 0;
    // 1.4: which inputs this live context reads besides the required ones (FSR 4.1.2: none; 3.1.6: reactive + T&C)
    ffxQueryDescUpscaleGetResourceRequirements req = {};
    req.header.type = FFX_API_QUERY_DESC_TYPE_UPSCALE_GET_RESOURCE_REQUIREMENTS;
    s.optional = GuardedQuery(&s.ctx, &req.header) ? (0x80000000u | (uint32_t)(req.optional_resources & 0x7FFFFFFFull)) : 0u;
    ++g_contexts[g_ci];
    g_accs[g_ci] = Acc();
    UPSCALE_LOG("%scontext %ux%u -> %ux%u provider \"%s\" on %s device, %.0f ms (%s), AMD estimate %.1f MB, flags 0x%x, optional inputs 0x%x",
         g_ci ? "scope " : "", rw, rh, ow, oh, s.provider, d.kind == RT_FSR_DEV_SHARED ? "shared" : "own", s.createMs, how, estMB,
         word & kFsrCtxFlagMask, s.optional);
    PublishSet();
    return true;
}

// Default shared textures for a prewarmed size (C#'s owned RTs: colour / reactive captures RGBA16F, depth R32F, motion RG16F;
// the destination RGBA16F). A frame with other formats replaces only the texture that differs.
bool PrewarmTextures(Dev& d, Set& s, uint32_t rw, uint32_t rh, uint32_t ow, uint32_t oh, uint32_t flags)
{
    bool ok = EnsureTex(d, s.color, rw, rh, DXGI_FORMAT_R16G16B16A16_FLOAT, false, "color") &&
              EnsureTex(d, s.depth, rw, rh, DXGI_FORMAT_R32_FLOAT, false, "depth") &&
              EnsureTex(d, s.motion, rw, rh, DXGI_FORMAT_R16G16_FLOAT, true, "motion") &&   // UAV: the skin-motion merge writes it
              EnsureTex(d, s.out, ow, oh, DXGI_FORMAT_R16G16B16A16_FLOAT, true, "output");
    if (ok && (flags & RT_FSRF_REACTIVE))
        ok = EnsureTex(d, s.opaque, rw, rh, DXGI_FORMAT_R16G16B16A16_FLOAT, false, "opaque") &&
             EnsureTex(d, s.preUpscale, rw, rh, DXGI_FORMAT_R16G16B16A16_FLOAT, false, "preUpscale") && ReactiveMaskFit(d, s, rw, rh);
    else if (ok && (s.opaque.r12 || s.preUpscale.r12 || s.reactive)) {
        // REACTIVE off (FSR 4 runs without the reactive mask): free its two input copies and the R8 mask, after our last work on
        // them finished, so a session that had it on before does not keep them (~73 MB at 2293x960). The dispatch reads them only
        // with REACTIVE (useAfter / reactive), so nothing else needs them.
        if (!CpuWait(d, d.lastSignal, 2000)) UPSCALE_LOG("release: the GPU did not finish our last work: releasing the reactive textures anyway");
        const double mb = s.opaque.mb + s.preUpscale.mb + s.reactMB;
        s.opaque = Tex(); s.preUpscale = Tex(); s.reactive.Reset(); s.reactW = s.reactH = 0; s.reactMB = 0;
        UPSCALE_LOG("reactive mask off: its textures released (%.1f MB: two input copies + the R8 mask)", mb);
    }
    return ok;
}

// ---- device lifecycle per event ----------------------------------------------------------------------------------------------
// Detects a lost device (and the one-time simulated loss of RT_FSRC_TEST_REMOVE_DEVICE). Returns false when this event must stop (status 9 set).
bool CheckLost()
{
    if (!g_dev.kind) return true;
    bool lost = false; const char* why = "";
    if (g_dev.kind == RT_FSR_DEV_SHARED) {
        if (SharedLost()) { lost = true; why = "ray tracing's device was lost"; }
        else if ((g_cfgFlags.load() & RT_FSRC_TEST_FAILOVER) && !g_testFailoverDone) { lost = true; why = "simulated loss (RT_FSRC_TEST_FAILOVER)"; g_testFailoverDone = true; }
    } else {
        HRESULT hr = g_dev.d12->GetDeviceRemovedReason();
        if (FAILED(hr)) { lost = true; why = "own device removed"; UPSCALE_LOG("own device removed: reason 0x%08lx", (unsigned long)hr);
                          DeviceLossReport(g_dev.d12.Get(), "[fsr] own device"); }   // a lost shared device is reported by CheckDeviceLost
    }
    if (!lost) return true;
    UPSCALE_LOG("device lost (%s): failing over to an own device at the next frame", why);
    for (Set& x : g_rs.set) DropSet(g_dev, x);
    DevDestroy(g_dev);
    g_pendingFailover = true;
    g_status.store(RT_FSR_STATUS_DEVICE_LOST);
    PublishSet();
    return false;
}

// A device exists after this (true), or a status was set (false).
bool EnsureDevice(bool allowSwitch)
{
    if (!CheckLost()) return false;
    if (g_dev.kind && allowSwitch && !g_pendingFailover) {
        const int want = WantKind();
        if (want != g_dev.kind) {
            UPSCALE_LOG("device mode change: %s -> %s", g_dev.kind == RT_FSR_DEV_SHARED ? "shared" : "own", want == RT_FSR_DEV_SHARED ? "shared" : "own");
            for (Set& x : g_rs.set) DropSet(g_dev, x);
            DevDestroy(g_dev);
        }
    }
    if (g_dev.kind) return true;
    int kind = WantKind();
    if (g_pendingFailover) {
        if (g_failovers >= kFsrMaxFailovers) {
            SetErrorDev(RT_FSR_STATUS_DISPATCH, "device lost again after %d failovers: FSR 4 stops for this session", g_failovers);
            return false;
        }
        kind = RT_FSR_DEV_OWN;
    }
    const int32_t r = DevCreate(g_dev, kind);
    if (r != RT_FSR_STATUS_OK) { SetErrorDev(r, "%s device could not be created", kind == RT_FSR_DEV_SHARED ? "shared" : "own"); return false; }
    if (g_pendingFailover) { g_pendingFailover = false; ++g_failovers; UPSCALE_LOG("failover %d of %d: now on an own device", g_failovers, kFsrMaxFailovers); }
    if (g_status.load() == RT_FSR_STATUS_DEVICE_LOST) g_status.store(RT_FSR_STATUS_OK);
    PublishSet();
    return true;
}

// ---- events -------------------------------------------------------------------------------------------------------------------
void EvInit(void* data)
{
    if (g_loader && g_d11 && g_status.load() == RT_FSR_STATUS_OK) { UPSCALE_LOG_VERBOSE("FSR_INIT again: ignored"); return; }
    if (!data) { SetError(RT_FSR_STATUS_INTEROP, "FSR_INIT without a D3D11 resource (data = null)"); return; }
    ComPtr<ID3D11Device> dev;
    reinterpret_cast<ID3D11Resource*>(data)->GetDevice(&dev);
    ComPtr<ID3D11Device5> d5; ComPtr<ID3D11DeviceContext> c; ComPtr<ID3D11DeviceContext4> c4;
    if (!dev || FAILED(dev.As(&d5))) { SetError(RT_FSR_STATUS_INTEROP, "Unity's D3D11 device has no ID3D11Device5"); return; }
    d5->GetImmediateContext(&c);
    if (!c || FAILED(c.As(&c4))) { SetError(RT_FSR_STATUS_INTEROP, "no ID3D11DeviceContext4"); return; }
    g_d11 = d5; g_ctx11 = c4;

    if (!g_loader) {
        std::wstring dir;
        { std::lock_guard<std::mutex> l(g_cfgMx); dir = g_cfgDir; }
        if (dir.empty() && PluginDir() && PluginDir()[0]) dir = PluginDir();
        if (dir.empty()) { SetError(RT_FSR_STATUS_LOADER, "no ffx folder (RtFsrConfigure ffxDir or RtInit folder)"); return; }
        if (dir.back() != L'\\' && dir.back() != L'/') dir += L'\\';
        const std::wstring ld = dir + kLoaderDll, up = dir + kUpscalerDll;
        if (GetFileAttributesW(ld.c_str()) == INVALID_FILE_ATTRIBUTES) { SetError(RT_FSR_STATUS_LOADER, "%s not found", U8(ld.c_str()).c_str()); return; }
        if (GetFileAttributesW(up.c_str()) == INVALID_FILE_ATTRIBUTES) { SetError(RT_FSR_STATUS_LOADER, "%s not found (the loader takes providers from its own folder)", U8(up.c_str()).c_str()); return; }
        HMODULE h = LoadLibraryExW(ld.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);   // full path; the same module as RR's when it is rt\'s
        if (!h) {
            DWORD e = GetLastError();
            SetError(RT_FSR_STATUS_LOADER, "LoadLibrary(%s) failed, error %lu%s", U8(ld.c_str()).c_str(), (unsigned long)e,
                     e == ERROR_MOD_NOT_FOUND ? " (VC++ 2015-2022 x64 runtime missing?)" : "");
            return;
        }
        fCreate = (PfnFfxCreateContext)(void*)GetProcAddress(h, "ffxCreateContext");
        fDestroy = (PfnFfxDestroyContext)(void*)GetProcAddress(h, "ffxDestroyContext");
        fQuery = (PfnFfxQuery)(void*)GetProcAddress(h, "ffxQuery");
        fDispatch = (PfnFfxDispatch)(void*)GetProcAddress(h, "ffxDispatch");
        if (!fCreate || !fDestroy || !fQuery || !fDispatch) { SetError(RT_FSR_STATUS_ENTRY_POINTS, "%s lacks ffx entry points", U8(ld.c_str()).c_str()); return; }
        g_loader = h;   // kept for the process lifetime
        wchar_t got[MAX_PATH * 2] = {};
        GetModuleFileNameW(h, got, MAX_PATH * 2 - 1);
        UPSCALE_LOG("ffx loader %s", U8(got).c_str());
    }
    g_status.store(RT_FSR_STATUS_NOT_READY);
    if (!EnsureDevice(true)) return;
    QueryProviders(g_dev.d12.Get());
    { std::lock_guard<std::mutex> l(g_provMx); if (g_prov.empty()) { SetError(RT_FSR_STATUS_NO_VERSIONS, "the ffx loader lists no upscale provider for this device"); return; } }
    g_status.store(RT_FSR_STATUS_OK);
    WithStats([](RtFsrStats& s) { s.lastError[0] = 0; });
    UPSCALE_LOG("FSR_INIT done (%s device)", g_dev.kind == RT_FSR_DEV_SHARED ? "shared" : "own");
}

void EvPrewarm(void*)
{
    const int32_t st = g_status.load();
    if (st == RT_FSR_STATUS_NOT_READY) { UPSCALE_LOG("PREWARM before a successful FSR_INIT: ignored"); return; }
    if (Hard(st)) return;
    if (g_ci == 1 && Hard(g_status1.load())) return;
    Prewarm pw;
    { std::lock_guard<std::mutex> l(g_cfgMx); pw = g_pw[g_ci]; }
    if (!pw.valid) { UPSCALE_LOG_VERBOSE("PREWARM without RtFsrPrewarm: ignored"); return; }
    if (!EnsureDevice(true)) return;
    const uint32_t rw = (uint32_t)pw.rw, rh = (uint32_t)pw.rh, ow = (uint32_t)pw.ow, oh = (uint32_t)pw.oh;
    Set& s = CS();
    const uint32_t word = pw.flags & kFsrCtxFlagMask;
    // DYNAMIC_RES: a live context whose maximum covers the size is kept (its textures stay at the maximum)
    const bool covered = s.ctx && s.ow == ow && s.oh == oh && s.contextWord == word && s.cfgKey == CfgKey() &&
                         ((word & RT_FSRF_DYNAMIC_RES) ? (rw <= s.rw && rh <= s.rh) : (s.rw == rw && s.rh == rh));
    if (covered) {
        if (!PrewarmTextures(g_dev, s, s.rw, s.rh, ow, oh, pw.flags) && CheckLost()) SetError(RT_FSR_STATUS_INTEROP, "shared textures for %ux%u -> %ux%u failed", rw, rh, ow, oh);
        PublishSet();   // the texture memory changes when the reactive textures were just released
        UPSCALE_LOG_VERBOSE("PREWARM %ux%u -> %ux%u: already prepared (context %ux%u)", rw, rh, ow, oh, s.rw, s.rh);
        return;
    }
    DropSet(g_dev, s);
    if (!CreateCtx(g_dev, s, rw, rh, ow, oh, pw.flags, "prewarm")) return;
    if (!PrewarmTextures(g_dev, s, rw, rh, ow, oh, pw.flags)) {
        if (CheckLost()) SetError(RT_FSR_STATUS_INTEROP, "shared textures for %ux%u -> %ux%u failed", rw, rh, ow, oh);
        return;
    }
    PublishSet();
}

void Barrier(D3D12_RESOURCE_BARRIER* b, int& n, ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to)
{
    if (!r) return;
    D3D12_RESOURCE_BARRIER& x = b[n++];
    x = {};
    x.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION; x.Transition.pResource = r; x.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    x.Transition.StateBefore = from; x.Transition.StateAfter = to;
}

// Results of allocator slot k from kA frames ago (its fence value has completed: the caller waited).
void Collect(int k)
{
    Dev& d = g_dev;
    Acc& A = g_accs[d.allocCtx[k] == 1 ? 1 : 0];
    if (d.allocTimed[k] && d.rb && d.tsFreq) {
        uint64_t* p = nullptr; D3D12_RANGE rr = {(SIZE_T)k * 16, (SIZE_T)k * 16 + 16};
        if (SUCCEEDED(d.rb->Map(0, &rr, (void**)&p)) && p) {
            const uint64_t a = p[k * 2], b = p[k * 2 + 1];
            if (b >= a) AccAdd(A.disp, A.nd, (double)(b - a) * 1000.0 / (double)d.tsFreq);
            D3D12_RANGE w = {0, 0}; d.rb->Unmap(0, &w);
        }
    }
    d.allocTimed[k] = false;
    Q11& q = g_q11[k];
    if (q.pending) {
        q.pending = false;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj = {}; UINT64 t0 = 0, t1 = 0, t2 = 0;
        const UINT nf = D3D11_ASYNC_GETDATA_DONOTFLUSH;
        const bool got = g_ctx11->GetData(q.dj.Get(), &dj, sizeof(dj), nf) == S_OK && g_ctx11->GetData(q.t0.Get(), &t0, 8, nf) == S_OK &&
                         g_ctx11->GetData(q.t1.Get(), &t1, 8, nf) == S_OK && g_ctx11->GetData(q.t2.Get(), &t2, 8, nf) == S_OK;
        if (got && dj.Disjoint) {
            ++g_disjoint;
            if ((g_disjoint & (g_disjoint - 1)) == 0 && HitchAllowed()) UPSCALE_LOG("[rthitch] D3D11 timestamps disjoint around the FSR span %d dispatches ago (%u so far in %u dispatches): "
                                     "that frame's GPU span is unknown", kA, g_disjoint, g_dispatches);
        }
        if (got && !dj.Disjoint && dj.Frequency && t1 >= t0 && t2 >= t1) {
            const double f = 1000.0 / (double)dj.Frequency;
            AccAdd(A.copy, A.nc, (t1 - t0) * f);
            AccAdd(A.span, A.ns, (t2 - t0) * f);
            const double span = (t2 - t0) * f;
            // The span runs on the D3D11 timeline from before the copy-in to after the copy-out: it includes the two cross-device
            // waits, so a stall of our own FSR device (or of the GPU around it) shows here even when the CPU never waited.
            if (span >= 20.0 && HitchAllowed())
                UPSCALE_LOG("[rthitch] FSR GPU span %.1f ms (copy-in %.1f ms, D3D12 part + waits + copy-out %.1f ms) on the frame %d dispatches ago",
                     span, (t1 - t0) * f, (t2 - t1) * f, kA);
        }
    }
}

bool Q11Ready(Q11& q)
{
    if (q.dj) return true;
    D3D11_QUERY_DESC dj = {D3D11_QUERY_TIMESTAMP_DISJOINT, 0}, ts = {D3D11_QUERY_TIMESTAMP, 0};
    if (FAILED(g_d11->CreateQuery(&dj, &q.dj)) || FAILED(g_d11->CreateQuery(&ts, &q.t0)) || FAILED(g_d11->CreateQuery(&ts, &q.t1)) ||
        FAILED(g_d11->CreateQuery(&ts, &q.t2))) { q = Q11(); return false; }
    return true;
}

struct SrcDesc { ID3D11Texture2D* t; uint32_t w, h; DXGI_FORMAT f; };
bool Describe(void* p, SrcDesc& o)
{
    o = {static_cast<ID3D11Texture2D*>(p), 0, 0, DXGI_FORMAT_UNKNOWN};
    if (!o.t) return false;
    D3D11_TEXTURE2D_DESC d = {};
    o.t->GetDesc(&d);
    o.w = d.Width; o.h = d.Height; o.f = ConcreteFormat(d.Format);
    return o.w && o.h && d.SampleDesc.Count == 1;
}

// D3D11 copy-in of one source into its shared texture: the whole resource when the sizes match, else (DYNAMIC_RES: the shared
// texture is at the context's maximum) the source's region at (0, 0).
void CopyIn(Tex& t, const SrcDesc& x)
{
    if (t.w == x.w && t.h == x.h) { g_ctx11->CopyResource(t.t11.Get(), x.t); return; }
    D3D11_BOX box = {0, 0, 0, x.w < t.w ? x.w : t.w, x.h < t.h ? x.h : t.h, 1};
    g_ctx11->CopySubresourceRegion(t.t11.Get(), 0, 0, 0, 0, x.t, 0, &box);
}

// The reverse of CopyIn: the shared texture's region (0, 0, source size) back into the source.
void CopyOut(const SrcDesc& x, Tex& t)
{
    if (t.w == x.w && t.h == x.h) { g_ctx11->CopyResource(x.t, t.t11.Get()); return; }
    D3D11_BOX box = {0, 0, 0, x.w < t.w ? x.w : t.w, x.h < t.h ? x.h : t.h, 1};
    g_ctx11->CopySubresourceRegion(x.t, 0, 0, 0, 0, t.t11.Get(), 0, &box);
}
bool g_lastMerged = false;

void EvDispatch(void* data)
{
    const int32_t st = g_status.load();
    if (st == RT_FSR_STATUS_NOT_READY || Hard(st)) return;
    if (g_ci == 1 && Hard(g_status1.load())) return;
    const int slot = (int)((intptr_t)data & (kFsrSlots - 1));
    RtFsrFrameParams p;
    { std::lock_guard<std::mutex> l(g_ringMx); p = g_fsrSlots[g_ci][slot]; }
    if (p.structSize != sizeof(RtFsrFrameParams)) { UPSCALE_LOG_VERBOSE("DISPATCH slot %d: nothing submitted", slot); return; }
    if (p.renderWidth <= 0 || p.renderHeight <= 0 || p.upscaleWidth <= 0 || p.upscaleHeight <= 0) {
        SetError(RT_FSR_STATUS_BAD_PARAMS, "size %dx%d -> %dx%d", p.renderWidth, p.renderHeight, p.upscaleWidth, p.upscaleHeight); return;
    }
    const bool reactive = (p.flags & RT_FSRF_REACTIVE) && p.colorOpaqueOnly;
    SrcDesc sc, sd, sm, so, sa = {}, sb = {};
    if (!Describe(p.color, sc) || !Describe(p.depth, sd) || !Describe(p.motionVectors, sm) || !Describe(p.output, so)) {
        SetError(RT_FSR_STATUS_BAD_PARAMS, "a colour / depth / motion / output texture is missing or multisampled"); return;
    }
    if (reactive) { Describe(p.colorOpaqueOnly, sa); if (p.colorPreUpscale) Describe(p.colorPreUpscale, sb); }
    {
        ComPtr<ID3D11Device> td; sc.t->GetDevice(&td);
        ComPtr<ID3D11Device5> td5; if (td) td.As(&td5);
        if (td5.Get() != g_d11.Get()) { SetError(RT_FSR_STATUS_INTEROP, "the frame's textures belong to another D3D11 device (renderer changed)"); return; }
    }
    const uint32_t rw = (uint32_t)p.renderWidth, rh = (uint32_t)p.renderHeight, ow = (uint32_t)p.upscaleWidth, oh = (uint32_t)p.upscaleHeight;
    const uint32_t word = p.flags & kFsrCtxFlagMask;
    const bool dyn = (word & RT_FSRF_DYNAMIC_RES) != 0;
    const Set& cur = CS();
    // DYNAMIC_RES: any render size up to the context's maximum reuses it (no history reset, no creation)
    const bool fits = dyn ? (rw <= cur.rw && rh <= cur.rh) : (cur.rw == rw && cur.rh == rh);
    const bool needCtx = !cur.ctx || !fits || cur.ow != ow || cur.oh != oh || cur.contextWord != word || cur.cfgKey != CfgKey();
    // Test only (RT_FSRC_TEST_REMOVE_DEVICE): a real removal of the device FSR runs on (ID3D12Device5::RemoveDevice), once
    // per session. EnsureDevice below then takes the normal loss path: DRED report (own device here, a shared one by ray
    // tracing's CheckDeviceLost) and the failover to a new own device.
    if ((g_cfgFlags.load() & RT_FSRC_TEST_REMOVE_DEVICE) && !g_testRemoveDone && g_dev.kind && g_dev.d12) {
        g_testRemoveDone = true;
        UPSCALE_LOG("device-removal test: removing the %s device on purpose (RT_FSRC_TEST_REMOVE_DEVICE)", g_dev.kind == RT_FSR_DEV_SHARED ? "shared" : "own");
        g_dev.d12->RemoveDevice();
    }
    // A frame that has to create a context anyway (after RELEASE, a size or setting change) also applies a changed device mode:
    // the hitch is paid once either way. Otherwise the mode applies at the next PREWARM.
    if (!EnsureDevice(needCtx)) return;
    StepReset();
    ++g_dispatches;
    Dev& d = g_dev;
    Set& s = CS();
    if (needCtx || !s.ctx) {
        char had[64];
        if (s.ctx) snprintf(had, sizeof(had), "%ux%u->%ux%u flags 0x%x", s.rw, s.rh, s.ow, s.oh, s.contextWord); else snprintf(had, sizeof(had), "none");
        DropSet(d, s);
        if (!CreateCtx(d, s, rw, rh, ow, oh, p.flags, "in-frame")) return;
        UPSCALE_LOG("%scontext created in the frame (prewarm missed: wanted %ux%u->%ux%u flags 0x%x, had %s), %.1f ms", g_ci ? "scope " : "",
             rw, rh, ow, oh, word, had, s.createMs);
    }
    StepMark(kStepContext);
    // Shared textures follow the sources' size and format (replacing one needs our last work finished). DYNAMIC_RES: the input
    // textures stay at the context's maximum and the frame's region is copied in (the sources are the frame's size).
    const uint32_t iw = dyn ? s.rw : 0, ih = dyn ? s.rh : 0;   // 0 = the source's own size
    auto W = [iw](const SrcDesc& x) { return iw ? iw : x.w; };
    auto H = [ih](const SrcDesc& x) { return ih ? ih : x.h; };
    auto need = [&](const Tex& t, const SrcDesc& x) { return !t.r12 || t.w != W(x) || t.h != H(x) || t.fmt != x.f; };
    auto needOut = [](const Tex& t, const SrcDesc& x) { return !t.r12 || t.w != x.w || t.h != x.h || t.fmt != x.f; };
    const uint32_t mw = dyn ? s.rw : rw, mh = dyn ? s.rh : rh;   // the reactive mask's size
    if (dyn && (sc.w < rw || sc.h < rh || sd.w < rw || sd.h < rh || sm.w < rw || sm.h < rh || sc.w > s.rw || sc.h > s.rh ||
                sd.w > s.rw || sd.h > s.rh || sm.w > s.rw || sm.h > s.rh)) {
        SetError(RT_FSR_STATUS_BAD_PARAMS, "dynamic resolution: a source (colour %ux%u, depth %ux%u, motion %ux%u) is smaller than the frame %ux%u "
                 "or larger than the context's maximum %ux%u", sc.w, sc.h, sd.w, sd.h, sm.w, sm.h, rw, rh, s.rw, s.rh);
        return;
    }
    bool change = need(s.color, sc) || need(s.depth, sd) || need(s.motion, sm) || needOut(s.out, so) ||
                  (reactive && (need(s.opaque, sa) || (sb.t && need(s.preUpscale, sb)) || !s.reactive || s.reactW != mw || s.reactH != mh));
    if (change) {
        CpuWait(d, d.lastSignal, 2000);
        bool ok = EnsureTex(d, s.color, W(sc), H(sc), sc.f, false, "color") && EnsureTex(d, s.depth, W(sd), H(sd), sd.f, false, "depth") &&
                  EnsureTex(d, s.motion, W(sm), H(sm), sm.f, true, "motion") && EnsureTex(d, s.out, so.w, so.h, so.f, true, "output");
        if (ok && reactive) {
            ok = EnsureTex(d, s.opaque, W(sa), H(sa), sa.f, false, "opaque") && ReactiveMaskFit(d, s, mw, mh);
            if (ok && sb.t) ok = EnsureTex(d, s.preUpscale, W(sb), H(sb), sb.f, false, "preUpscale");
        }
        if (!ok) {
            if (!CheckLost()) return;        // a removed device fails over instead of stopping FSR for the session
            SetError(RT_FSR_STATUS_INTEROP, "shared textures for this frame could not be created");
            return;
        }
        UPSCALE_LOG_VERBOSE("shared textures follow the frame: colour %ux%u fmt %d, output %ux%u fmt %d", sc.w, sc.h, (int)sc.f, so.w, so.h, (int)so.f);
        PublishSet();
    }
    StepMark(kStepTexChange);
    const bool useAfter = reactive && sb.t && s.preUpscale.r12;

    // allocator slot (reused only after its last use finished: a wait only when the GPU is kA frames behind)
    const int k = (int)(d.next++ % kA);
    if (d.allocatorDone[k] && !CpuWait(d, d.allocatorDone[k], 2000)) {
        if (!CheckLost()) return;
        SetError(RT_FSR_STATUS_DISPATCH, "GPU did not finish the frame from %d frames ago within 2 s", kA);
        return;
    }
    StepMark(kStepAllocWait);
    Collect(k);
    d.allocCtx[k] = g_ci;
    Q11& q = g_q11[k];
    const bool warm = s.frames >= 8;         // timings start after ffx's first frames (lazy allocations make them seconds long)
    const bool timed = warm && Q11Ready(q);

    // 1. D3D11: copy in
    if (timed) { g_ctx11->Begin(q.dj.Get()); g_ctx11->End(q.t0.Get()); }
    CopyIn(s.color, sc); CopyIn(s.depth, sd); CopyIn(s.motion, sm);
    if (reactive) { CopyIn(s.opaque, sa); if (useAfter) CopyIn(s.preUpscale, sb); }
    if (timed) g_ctx11->End(q.t1.Get());
    // 2. to D3D12
    const uint64_t v11 = Sig11(d);
    Wait12On(d, v11);
    StepMark(kStepCopyIn);
    // 3. record
    ID3D12GraphicsCommandList* l = d.list[k].Get();
    if (FAILED(d.alloc[k]->Reset()) || FAILED(l->Reset(d.alloc[k].Get(), nullptr))) {
        if (!CheckLost()) return;
        SetError(RT_FSR_STATUS_DISPATCH, "command list reset failed");
        return;
    }
    const D3D12_RESOURCE_STATES C = D3D12_RESOURCE_STATE_COMMON, R = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, U = D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
    D3D12_RESOURCE_BARRIER b[8]; int n = 0;
    // 1.4 skin motion: only on ToastRT's own device (the skin motion lives there), main context, an R16G16_FLOAT copy
    const bool tryMerge = g_skinMotionMerge && g_ci == 0 && d.kind == RT_FSR_DEV_SHARED && s.motion.fmt == DXGI_FORMAT_R16G16_FLOAT;
    bool merged = false;
    if (tryMerge) {
        D3D12_RESOURCE_BARRIER m[1]; int mn = 0;
        Barrier(m, mn, s.motion.r12.Get(), C, U);
        l->ResourceBarrier(mn, m);
        merged = g_skinMotionMerge(l, s.motion.r12.Get(), rw, rh);
        D3D12_RESOURCE_BARRIER m2[2] = {};
        m2[0].Type = D3D12_RESOURCE_BARRIER_TYPE_UAV; m2[0].UAV.pResource = s.motion.r12.Get();
        int m2n = 1;
        Barrier(m2, m2n, s.motion.r12.Get(), U, C);
        l->ResourceBarrier(m2n, m2);
        if (merged != g_lastMerged) { g_lastMerged = merged; UPSCALE_LOG("skin motion: %s FSR's motion copy", merged ? "merged into" : "no longer merged into"); }
    }
    Barrier(b, n, s.color.r12.Get(), C, R); Barrier(b, n, s.depth.r12.Get(), C, R); Barrier(b, n, s.motion.r12.Get(), C, R);
    if (reactive) { Barrier(b, n, s.opaque.r12.Get(), C, R); if (useAfter) Barrier(b, n, s.preUpscale.r12.Get(), C, R); }
    Barrier(b, n, s.out.r12.Get(), C, U);
    l->ResourceBarrier(n, b);
    if (d.qh) l->EndQuery(d.qh.Get(), D3D12_QUERY_TYPE_TIMESTAMP, k * 2);
    // Reactive mask from the two captures, on this list before the upscale. The parameters are the game's own FSR 3 ones: scale 1,
    // cutoff 0.2 (0.05 while an optic or collimator is on screen), binary value 0.9, tonemap + threshold + max component.
    bool maskMade = false;
    if (reactive) {
        ffxDispatchDescUpscaleGenerateReactiveMask gen = {};
        gen.header.type = FFX_API_DISPATCH_DESC_TYPE_UPSCALE_GENERATEREACTIVEMASK;
        gen.commandList = l;
        gen.colorOpaqueOnly = ffxApiGetResourceDX12(s.opaque.r12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
        gen.colorPreUpscale = ffxApiGetResourceDX12(useAfter ? s.preUpscale.r12.Get() : s.color.r12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
        gen.outReactive = ffxApiGetResourceDX12(s.reactive.Get(), FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
        gen.renderSize = {rw, rh};
        gen.scale = kReactiveScale;
        gen.cutoffThreshold = (p.flags & RT_FSRF_OPTIC) ? kReactiveCutoffOptic : kReactiveCutoff;
        gen.binaryValue = kReactiveBinary;
        gen.flags = FFX_UPSCALE_AUTOREACTIVEFLAGS_APPLY_TONEMAP | FFX_UPSCALE_AUTOREACTIVEFLAGS_APPLY_THRESHOLD |
                    FFX_UPSCALE_AUTOREACTIVEFLAGS_USE_COMPONENTS_MAX;
        DispatchCall rg{&s.ctx, &gen.header, FFX_API_RETURN_ERROR};
        const bool returned = FGuard(DispatchBody, &rg);
        maskMade = returned && rg.rc == FFX_API_RETURN_OK;
        if (!maskMade && g_reactiveFailLogs < 5) {
            ++g_reactiveFailLogs;
            UPSCALE_LOG("generate-reactive %s (rc %u): this frame is upscaled without a reactive mask", returned ? "failed" : "crashed (caught)", (unsigned)rg.rc);
        }
        // the closing barriers move it back to UNORDERED_ACCESS, so this transition happens whether or not the pass ran
        D3D12_RESOURCE_BARRIER rb[1]; int rn = 0;
        Barrier(rb, rn, s.reactive.Get(), U, R);
        l->ResourceBarrier(rn, rb);
    }
    ffxDispatchDescUpscale u = {};
    u.header.type = FFX_API_DISPATCH_DESC_TYPE_UPSCALE; u.commandList = l;
    u.color = ffxApiGetResourceDX12(s.color.r12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
    u.depth = ffxApiGetResourceDX12(s.depth.r12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
    u.motionVectors = ffxApiGetResourceDX12(s.motion.r12.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
    if (maskMade) u.reactive = ffxApiGetResourceDX12(s.reactive.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
    u.output = ffxApiGetResourceDX12(s.out.r12.Get(), FFX_API_RESOURCE_STATE_UNORDERED_ACCESS);
    // RtFsrFrameParams carries AMD's ffxDispatchDescUpscale names: the fields map one to one.
    u.jitterOffset = {p.jitterOffsetX, p.jitterOffsetY};
    u.motionVectorScale = {p.motionVectorScaleX, p.motionVectorScaleY};
    u.renderSize = {rw, rh};
    u.upscaleSize = {ow, oh};
    u.enableSharpening = p.sharpness > 0.0f;   // 0 = no additional sharpness: the pass is skipped
    u.sharpness = p.sharpness;
    u.frameTimeDelta = p.frameTimeDelta;
    u.preExposure = 1.0f;
    u.reset = s.first || (p.flags & RT_FSRF_RESET) != 0;
    u.cameraNear = p.cameraNear;
    u.cameraFar = p.cameraFar;
    u.cameraFovAngleVertical = p.cameraFovAngleVertical;
    u.viewSpaceToMetersFactor = 1.0f;
    // 1.4 fsr-debug-view: AMD's debug view into the output while C# holds the key (only a DEBUG_VIS context can draw it)
    u.flags = ((p.flags & RT_FSRF_DRAW_DEBUG) && (s.contextWord & RT_FSRF_DEBUG_VIS)) ? (uint32_t)FFX_UPSCALE_FLAG_DRAW_DEBUG_VIEW : 0u;
    DispatchCall c{&s.ctx, &u.header, FFX_API_RETURN_ERROR};
    const bool okU = FGuard(DispatchBody, &c);
    if (!okU || c.rc != FFX_API_RETURN_OK) {
        // Nothing recorded on this list is executed; D3D11 keeps the destination's previous content for this frame.
        l->Close();
        if (!okU && s.isFsr4 && g_id31 && !g_force31) {
            UPSCALE_LOG("FSR 4 provider %s crashed in the upscale dispatch (caught): FSR 3.1 for the rest of this session", s.provider);
            g_force31 = true;                // CfgKey changes: the next frame creates a 3.x context
            DropSet(d, s);
            return;
        }
        if (!okU) SetError(RT_FSR_STATUS_CRASHED, "upscale dispatch crashed (provider %s)", s.provider);
        else SetError(RT_FSR_STATUS_DISPATCH, "upscale dispatch failed (rc %u, provider %s)", (unsigned)c.rc, s.provider);
        return;
    }
    if (d.qh) l->EndQuery(d.qh.Get(), D3D12_QUERY_TYPE_TIMESTAMP, k * 2 + 1);
    n = 0;
    Barrier(b, n, s.color.r12.Get(), R, C); Barrier(b, n, s.depth.r12.Get(), R, C); Barrier(b, n, s.motion.r12.Get(), R, C);
    if (reactive) { Barrier(b, n, s.opaque.r12.Get(), R, C); if (useAfter) Barrier(b, n, s.preUpscale.r12.Get(), R, C); Barrier(b, n, s.reactive.Get(), R, U); }
    Barrier(b, n, s.out.r12.Get(), U, C);
    l->ResourceBarrier(n, b);
    if (d.qh && d.rb) l->ResolveQueryData(d.qh.Get(), D3D12_QUERY_TYPE_TIMESTAMP, k * 2, 2, d.rb.Get(), (UINT64)k * 16);
    if (FAILED(l->Close())) {
        if (!CheckLost()) return;
        SetError(RT_FSR_STATUS_DISPATCH, "command list Close failed (invalid command recorded)");
        return;
    }
    StepMark(kStepRecord);
    ID3D12CommandList* ls[] = {l};
    d.q->ExecuteCommandLists(1, ls);
    // 4. back to D3D11, copy out
    const uint64_t v12 = Sig12(d);
    d.allocatorDone[k] = v12;
    d.allocTimed[k] = warm && d.qh && d.rb;
    StepMark(kStepSubmit);
    Wait11On(d, v12);
    g_ctx11->CopyResource(so.t, s.out.t11.Get());
    // 1.4: the merged motion back into C#'s motion texture, which frame generation reads after this event (same command buffer)
    if (merged) CopyOut(sm, s.motion);
    if (timed) { g_ctx11->End(q.t2.Get()); g_ctx11->End(q.dj.Get()); q.pending = true; }
    StepMark(kStepCopyOut);
    s.first = false;
    ++s.frames;
    if (g_status.load() == RT_FSR_STATUS_DEVICE_LOST) g_status.store(RT_FSR_STATUS_OK);
}

// RELEASE (context 0) frees the scope context too (C# makes it again through its prewarm); RELEASE_SCOPE only context 1.
void EvRelease(void*)
{
    const int first = g_ci, last = g_ci == 0 ? kCtxN - 1 : g_ci;
    for (int c = first; c <= last; ++c) {
        Set& x = g_rs.set[c];
        if (!x.ctx && !x.color.r12) continue;
        DropSet(g_dev, x);
        UPSCALE_LOG("RELEASE%s: context and shared textures freed", c ? " (scope context)" : "");
    }
}

struct Ev { int id; void* data; };
void EvBody(void* p)
{
    const Ev& e = *static_cast<const Ev*>(p);
    switch (e.id) {
    case RT_EVENT_FSR_INIT: EvInit(e.data); break;
    case RT_EVENT_FSR_PREWARM: case RT_EVENT_FSR_PREWARM_SCOPE: EvPrewarm(e.data); break;
    case RT_EVENT_FSR_DISPATCH: case RT_EVENT_FSR_DISPATCH_SCOPE: EvDispatch(e.data); break;
    case RT_EVENT_FSR_RELEASE: case RT_EVENT_FSR_RELEASE_SCOPE: EvRelease(e.data); break;
    default: break;
    }
}
int CtxOfEvent(int id) { return id >= RT_EVENT_FSR_PREWARM_SCOPE && id <= RT_EVENT_FSR_RELEASE_SCOPE ? 1 : 0; }
} // namespace

void FsrOnEvent(int id, void* data)
{
    if (!g_qpcMs) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); g_qpcMs = f.QuadPart ? 1000.0 / (double)f.QuadPart : 0.0; }
    if (g_status.load() == RT_FSR_STATUS_CRASHED) return;
    const int ci = CtxOfEvent(id);
    if (ci == 1 && g_status1.load() == RT_FSR_STATUS_CRASHED) return;
    LARGE_INTEGER a, b; QueryPerformanceCounter(&a);
    Ev e{id, data};
    g_ci = ci;
    const bool ok = FGuard(EvBody, &e);
    g_ci = 0;
    if (!ok) {
        // a crash in the scope context stops only that context; anywhere else FSR 4 stops for the session
        if (ci == 1) g_status1.store(RT_FSR_STATUS_CRASHED); else g_status.store(RT_FSR_STATUS_CRASHED);
        UPSCALE_LOG("status %d: exception caught in FSR event 0x%x: %s (ray tracing is not affected)", RT_FSR_STATUS_CRASHED, id,
                    ci == 1 ? "the scope context stops for this session" : "FSR 4 stops for this session");
        WithStats([](RtFsrStats& s) { snprintf(s.lastError, sizeof(s.lastError), "exception caught in an FSR event"); }, ci);
        return;
    }
    if (id == RT_EVENT_FSR_DISPATCH || id == RT_EVENT_FSR_DISPATCH_SCOPE) {
        QueryPerformanceCounter(&b);
        const double ms = (b.QuadPart - a.QuadPart) * g_qpcMs;
        AccAdd(g_accs[ci].cpu, g_accs[ci].ncpu, ms);
        AccPublish(false, ci);
        if (ms >= kHitchDispatchMs && HitchAllowed()) {
            // one item per step; "other" = the event's time outside the steps (device checks / creation before the reset)
            char line[512];
            int n = snprintf(line, sizeof(line), "%.1f ms on the render thread:", ms);
            double sum = 0;
            for (int k = 0; k < kStepCount && n > 0 && n < (int)sizeof(line); ++k) {
                const double v = g_steps.armed ? g_steps.ms[k] : 0.0;
                sum += v;
                n += snprintf(line + n, sizeof(line) - (size_t)n, "%s %s %.1f", k ? "," : "", kStepName[k], v);
            }
            if (n > 0 && n < (int)sizeof(line)) snprintf(line + n, sizeof(line) - (size_t)n, ", other %.1f", ms - sum > 0 ? ms - sum : 0.0);
            UPSCALE_LOG("[rthitch] %s took %s", ci ? "DISPATCH_SCOPE" : "DISPATCH", line);
        }
        g_steps.armed = false;
    }
}

void FsrShutdown()
{
    struct L { static void Body(void*) {
        if (g_dev.kind || g_rs.set[0].ctx || g_rs.set[1].ctx) UPSCALE_LOG("SHUTDOWN: FSR released before the ray tracing device");
        for (Set& x : g_rs.set) DropSet(g_dev, x);
        DevDestroy(g_dev);
        for (Q11& q : g_q11) q = Q11();
        g_ctx11.Reset(); g_d11.Reset();
        if (g_status.load() < RT_FSR_STATUS_LOADER || g_status.load() == RT_FSR_STATUS_DEVICE_LOST) g_status.store(RT_FSR_STATUS_NOT_READY);
        PublishSet();
    } };
    if (!FGuard(&L::Body, nullptr)) g_status.store(RT_FSR_STATUS_CRASHED);
}

} // namespace rt

using namespace rt;

extern "C" RT_API int32_t RtFsrConfigure(const RtFsrConfig* cfg)
{
    if (!cfg || cfg->structSize != sizeof(RtFsrConfig)) return RT_STATUS_BAD_PARAMS;
    std::lock_guard<std::mutex> l(g_cfgMx);
    g_cfgMode = cfg->deviceMode;
    g_cfgProvider = cfg->providerId;
    g_cfgFlags.store(cfg->cfgFlags);
    std::wstring dir = cfg->ffxDir ? cfg->ffxDir : L"";
    if (g_loader && dir != g_cfgDir && !dir.empty()) Log("[fsr] RtFsrConfigure: ffxDir changed after the loader was loaded: kept the first one");
    else g_cfgDir = dir;
    ++g_cfgSeq;
    return RT_STATUS_OK;
}

extern "C" RT_API int32_t RtFsrPrewarm(int32_t renderWidth, int32_t renderHeight, int32_t upscaleWidth, int32_t upscaleHeight, uint32_t fsrFlags)
{
    if (renderWidth <= 0 || renderHeight <= 0 || upscaleWidth <= 0 || upscaleHeight <= 0 ||
        renderWidth > 16384 || renderHeight > 16384 || upscaleWidth > 16384 || upscaleHeight > 16384)
        return RT_STATUS_BAD_PARAMS;
    std::lock_guard<std::mutex> l(g_cfgMx);
    Prewarm& pw = g_pw[(fsrFlags & RT_FSRF_CTX_SCOPE) ? 1 : 0];   // 1.4: CTX_SCOPE = the scope context's request (event 0x7424)
    pw.rw = renderWidth; pw.rh = renderHeight; pw.ow = upscaleWidth; pw.oh = upscaleHeight; pw.flags = fsrFlags; pw.valid = true;
    return RT_STATUS_OK;
}

extern "C" RT_API int32_t RtFsrSubmit(const RtFsrFrameParams* p)
{
    if (!p || p->structSize != sizeof(RtFsrFrameParams) || p->slot >= (uint32_t)kFsrSlots) return RT_STATUS_BAD_PARAMS;
    std::lock_guard<std::mutex> l(g_ringMx);
    memcpy(&g_fsrSlots[(p->flags & RT_FSRF_CTX_SCOPE) ? 1 : 0][p->slot], p, sizeof(RtFsrFrameParams));   // 1.4: a ring per context
    return RT_STATUS_OK;
}

namespace rt { namespace {
void StatsOf(int c, RtFsrStats* out)
{
    RtFsrStats s;
    memset(&s, 0, sizeof(s));
    s.gpuMsDispatch = s.gpuMsSpan = s.gpuMsCopyIn = s.cpuMsEvent = -1.f;
    {
        std::unique_lock<std::timed_mutex> l(g_stMx, std::defer_lock);
        if (l.try_lock_for(std::chrono::milliseconds(20))) s = g_st[c];
    }
    s.structSize = sizeof(RtFsrStats);
    s.status = (uint32_t)CtxStatus(c);
    *out = s;
}
} }

extern "C" RT_API void RtFsrGetStats(RtFsrStats* out)
{
    if (!out || out->structSize != sizeof(RtFsrStats)) return;
    StatsOf(0, out);
}

// 55 (1.4 "fsr-scope"): the stats of context ctx (RT_FSR_CTX_MAIN = RtFsrGetStats, RT_FSR_CTX_SCOPE = the scope context).
extern "C" RT_API int32_t RtFsrGetStatsEx(int32_t ctx, RtFsrStats* out)
{
    if (!out || out->structSize != sizeof(RtFsrStats) || ctx < RT_FSR_CTX_MAIN || ctx > RT_FSR_CTX_SCOPE) return -RT_STATUS_BAD_PARAMS;
    StatsOf(ctx, out);
    return RT_STATUS_OK;
}

extern "C" RT_API int32_t RtFsrGetProviders(uint64_t* ids, char* names64, int32_t cap)
{
    std::lock_guard<std::mutex> l(g_provMx);
    const int32_t n = (int32_t)g_prov.size();
    for (int32_t i = 0; i < n && i < cap; ++i) {
        if (ids) ids[i] = g_prov[i].id;
        if (names64) snprintf(names64 + (size_t)i * 64, 64, "%s", g_prov[i].name);
    }
    return n;
}
