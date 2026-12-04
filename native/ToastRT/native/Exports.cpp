// Exports.cpp - the device-level exports of ToastRT.h, the params ring (FrameSlot), the plugin/Agility folders and the
// render-event dispatcher (RtInternal.h "Event dispatcher order").
#include "RtInternal.h"
#include "Timeline.h"   // RT_EVENT_TL_MARK
#include <atomic>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <mutex>

namespace rt {
namespace n1 {   // Log.cpp / Device.cpp
bool DevicePresent();
bool DeviceCreate(void* d11Resource, uint32_t initFlags, const char* agilityDirA);
void DeviceDestroy();
void LogMemorySummary(const char* when);
void FillD11Stats(RtStats& s);
void SetLogDetail(bool on);
int32_t NextLogLine(char* buf, int32_t cap);
int32_t StatusText(char* buf, int32_t cap);
void SetInitDone(bool done);
void SetSoftStatus(int32_t s);
void ResetForReinit();
void SetDebugLayer(int mode);          // Device.cpp: 0 off, 1 D3D12 debug layer, 2 + GPU-based validation
}

// Frame.cpp (also declared in RtInternal.h): releases the root signature, PSOs, heaps and query heap.
void FramePipelinesRelease();

namespace {
// ---- folders ------------------------------------------------------------------------------------------------------
wchar_t g_pluginDir[MAX_PATH] = L"";
wchar_t g_agilityW[MAX_PATH] = L"";     // with a trailing backslash, or empty
char g_agilityA[MAX_PATH] = "";          // ANSI form for CreateDeviceFactory (LPCSTR)
uint32_t g_initFlags = 0;
std::atomic<bool> g_rtInitOk{false};
std::mutex g_initMx;

// ---- params ring ------------------------------------------------------------------------------------------------------
std::mutex g_ringMx;
RtFrameParams g_ring[RT_RING] = {};     // written by RtSubmitFrame (main)
uint32_t g_seq[RT_RING] = {};           // submissions per slot (main writes under the lock)
uint32_t g_used[RT_RING] = {};          // render thread: g_seq value taken at the slot's last FRAME_BEGIN
RtFrameParams g_snap[RT_RING] = {};     // render thread copy, stable from FRAME_BEGIN to FRAME_END of that slot
bool g_begun[RT_RING] = {};             // FRAME_BEGIN ran for this slot and FRAME_END not yet

// ---- stats (written on the render thread, read by RtQueryStats) -----------------------------------------------------------
std::atomic<uint32_t> g_framesRendered{0}, g_lastFrameIndex{0}, g_lastW{0}, g_lastH{0};
std::atomic<float> g_renderMs{0.f};
double g_evMs[RT_RING] = {};
double g_qpcToMs = 0;

bool DirExists(const wchar_t* p) { DWORD a = GetFileAttributesW(p); return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY); }
bool FileExists(const wchar_t* p) { DWORD a = GetFileAttributesW(p); return a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY); }

void ToUtf8(const wchar_t* w, char* out, int cap)
{
    out[0] = 0;
    if (w && WideCharToMultiByte(CP_UTF8, 0, w, -1, out, cap, nullptr, nullptr) <= 0) out[0] = 0;
    out[cap - 1] = 0;
}

// Full path, no trailing separator (trailing=false) or exactly one backslash (trailing=true). false if it does not fit.
bool Normalize(const wchar_t* in, wchar_t* out, bool trailing)
{
    out[0] = 0;
    DWORD n = GetFullPathNameW(in, MAX_PATH - 2, out, nullptr);
    if (!n || n >= MAX_PATH - 2) { out[0] = 0; return false; }
    while (n > 3 && (out[n - 1] == L'\\' || out[n - 1] == L'/')) out[--n] = 0;   // keep "C:\"
    if (trailing && out[n - 1] != L'\\') { out[n] = L'\\'; out[n + 1] = 0; }
    return true;
}

// CreateDeviceFactory takes an ANSI path: convert; if the path has characters outside the ANSI code page, use its 8.3 form.
bool AnsiPath(const wchar_t* w, char* out, int cap)
{
    BOOL lossy = FALSE;
    int n = WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, w, -1, out, cap, nullptr, &lossy);
    if (n > 0 && !lossy) return true;
    wchar_t sh[MAX_PATH];
    DWORD k = GetShortPathNameW(w, sh, MAX_PATH);
    if (!k || k >= MAX_PATH) { out[0] = 0; return false; }
    lossy = FALSE;
    n = WideCharToMultiByte(CP_ACP, WC_NO_BEST_FIT_CHARS, sh, -1, out, cap, nullptr, &lossy);
    if (n <= 0 || lossy) { out[0] = 0; return false; }
    return true;
}

void ResolveAgility(const wchar_t* agilityDir, uint32_t flags)
{
    g_agilityW[0] = 0; g_agilityA[0] = 0;
    wchar_t cand[MAX_PATH];
    if (agilityDir && agilityDir[0]) {
        if (!Normalize(agilityDir, cand, true)) { Log("Agility folder path too long: OS runtime"); return; }
    } else if (flags & RT_INIT_PREFER_AGILITY) {
        // Default: the product's one Agility folder, rt\D3D12\ (ToastRT, its FSR path and RedstoneFG's preloader use it).
        wchar_t rel[MAX_PATH];
        if (swprintf(rel, MAX_PATH, L"%ls\\D3D12\\", g_pluginDir) < 0 || !Normalize(rel, cand, true)) return;
    } else {
        Log("Agility: no folder given: OS D3D12 runtime");
        return;
    }
    wchar_t core[MAX_PATH];
    char u8[MAX_PATH * 3];
    ToUtf8(cand, u8, sizeof(u8));
    if (swprintf(core, MAX_PATH, L"%lsD3D12Core.dll", cand) < 0 || !FileExists(core)) {
        Log("Agility: no D3D12Core.dll in \"%s\": OS D3D12 runtime", u8);
        return;
    }
    if (!AnsiPath(cand, g_agilityA, sizeof(g_agilityA))) {
        Log("Agility: \"%s\" has no ANSI / 8.3 form: OS D3D12 runtime", u8);
        return;
    }
    wcscpy(g_agilityW, cand);
    Log("Agility SDK folder: \"%s\"", u8);
}

// ---- dispatcher -------------------------------------------------------------------------------------------------------
enum { EV_SHUTDOWN_DEVICE = 0x74FF };   // internal: second guarded step of SHUTDOWN
struct EvCtx { int id; void* data; };

// GPU idle, or the device removed (it runs nothing any more)? Otherwise freeing would hand memory back
// that queued work may still read: then everything is kept (leaked for the session; RT is already off after the timeout).
bool g_leaked = false;
bool SafeToFree()
{
    if (g_leaked) return false;
    if (!G().queue || QuiesceGpu()) return true;
    ID3D12Device5* d = G().d12.Get();
    if (!d || FAILED(d->GetDeviceRemovedReason())) return true;
    g_leaked = true;
    Log("release: the GPU did not go idle on a live device: frame, scene and denoiser memory are LEAKED for this session "
        "instead of freed (no use-after-free)");
    return false;
}

void ReleaseAll()
{
    if (!G().d12) return;               // nothing was created
    if (!SafeToFree()) return;
    FrameRelease();
    DenoiserRelease();
    SceneRelease();
    for (bool& b : g_begun) b = false;
    n1::SetSoftStatus(0);
}

void EventBody(void* p)
{
    const EvCtx& e = *static_cast<const EvCtx*>(p);
    const int slot = (int)((intptr_t)e.data & (RT_RING - 1));
    switch (e.id) {
    case RT_EVENT_INIT: {
        if (!g_rtInitOk) { Log("INIT event before a successful RtInit: ignored"); return; }
        if (n1::DevicePresent()) { LogV("INIT event again: ignored"); return; }
        LARGE_INTEGER t0, t1; QueryPerformanceCounter(&t0);
        if (!n1::DeviceCreate(e.data, g_initFlags, g_agilityA)) return;
        if (!FramePipelinesCreate()) { if (Status() < RT_STATUS_FATAL_FIRST) Fail(RT_STATUS_PIPELINE_FAILED, "FramePipelinesCreate failed"); return; }
        if (!DenoiserProbe()) { if (Status() < RT_STATUS_FATAL_FIRST) Fail(RT_STATUS_NO_RR, "no FSR Ray Regeneration provider"); return; }
        CheckDeviceLost();
        if (Status() >= RT_STATUS_FATAL_FIRST) return;
        n1::SetInitDone(true);
        QueryPerformanceCounter(&t1);
        Log("INIT done in %.1f ms", (t1.QuadPart - t0.QuadPart) * g_qpcToMs);
        n1::LogMemorySummary("INIT");
        return;
    }
    case RT_EVENT_BUILD_SCENE: {
        n1::SetSoftStatus(0);
        bool ok = SceneBuild();
        CheckDeviceLost();
        int32_t s = Status();
        if (!ok && s < RT_STATUS_FATAL_FIRST && s != RT_STATUS_SCENE_FAILED)
            Fail(RT_STATUS_SCENE_FAILED, "scene build failed: no ray tracing this raid");
        n1::LogMemorySummary("scene build");
        return;
    }
    case RT_EVENT_PREWARM:
        // FrameEnsureSize(0, 0, 0) = "the size and flags stored by RtPrewarm" (RtPrewarm is exported by Frame.cpp).
        if (!FrameEnsureSize(0, 0, 0)) LogV("PREWARM: FrameEnsureSize(stored RtPrewarm size) returned false");
        CheckDeviceLost();
        n1::LogMemorySummary("prewarm");
        return;
    case RT_EVENT_FRAME_BEGIN: {
        {
            std::lock_guard<std::mutex> l(g_ringMx);
            if (g_seq[slot] == g_used[slot]) {
                g_begun[slot] = false;
                LogV("FRAME_BEGIN slot %d: no RtSubmitFrame since its last use: frame skipped", slot);
                return;
            }
            g_snap[slot] = g_ring[slot];
            g_used[slot] = g_seq[slot];
        }
        if (!g_snap[slot].width || !g_snap[slot].height) { g_begun[slot] = false; LogV("FRAME_BEGIN slot %d: size 0: skipped", slot); return; }
        g_begun[slot] = true;
        FrameBegin(slot);
        return;
    }
    case RT_EVENT_SUN_WAIT:
        if (g_begun[slot]) FrameSunWait(slot);
        return;
    case RT_EVENT_FRAME_END:
        if (!g_begun[slot]) return;
        g_begun[slot] = false;
        FrameEnd(slot);
        CheckDeviceLost();
        g_framesRendered.fetch_add(1);
        g_lastFrameIndex.store(g_snap[slot].gpu.size.w);
        g_lastW.store(g_snap[slot].width);
        g_lastH.store(g_snap[slot].height);
        return;
    case RT_EVENT_VIEW_PREWARM:                     // further views (scope): data = view
        FrameViewPrewarm((int)(intptr_t)e.data);
        CheckDeviceLost();
        n1::LogMemorySummary("scope prewarm");
        return;
    case RT_EVENT_VIEW_BEGIN:                       // data = (view << 8) | slot
        FrameViewBegin((int)(((intptr_t)e.data >> 8) & 0xFF), slot);
        CheckDeviceLost();
        return;
    case RT_EVENT_VIEW_SUN_WAIT:
        FrameViewSunWait((int)(((intptr_t)e.data >> 8) & 0xFF), slot);
        return;
    case RT_EVENT_VIEW_END:
        FrameViewEnd((int)(((intptr_t)e.data >> 8) & 0xFF), slot);
        CheckDeviceLost();
        return;
    case RT_EVENT_AREA_APPLY:                       // after the game's area lights (C#: BeforeForwardAlpha); FRAME_END came first
        FrameAreaApply(slot);
        CheckDeviceLost();
        return;
    case RT_EVENT_CLOUD_PREWARM:                    // 1.4 "cloud-shadows": RT_SHARED_CLOUD at the RtSetCloudCookie size (data null)
        FrameCloudPrewarm();
        CheckDeviceLost();
        n1::LogMemorySummary("cloud prewarm");
        return;
    case RT_EVENT_RELEASE_SCENE:
        // Raid end releases the scene only. The frame resources and the denoiser contexts stay (the host keeps
        // W/H/Ctx/Gen and reports "already prepared" at the next raid; re-created on the loading screen they could land in
        // memory evicted from VRAM and run far slower). They are released at a size / flag change or SHUTDOWN.
        if (!G().d12) return;           // nothing was ever created
        if (SafeToFree()) SceneRelease();
        DenoiserRaidEnd();
        for (bool& b : g_begun) b = false;
        n1::SetSoftStatus(0);
        n1::LogMemorySummary("release (scene only)");
        return;
    case RT_EVENT_SHUTDOWN:
        if (!G().d12) return;           // nothing was ever created
        ReleaseAll();
        n1::LogMemorySummary("shutdown release");
        return;
    case EV_SHUTDOWN_DEVICE:
        if (g_leaked) { Log("SHUTDOWN: memory was leaked after a GPU wait timeout: device kept (process exit frees it)"); return; }
        if (G().d12) FramePipelinesRelease();   // frame objects first, then the device
        n1::DeviceDestroy();
        n1::ResetForReinit();
        Log("SHUTDOWN: device released");
        return;
    default:
        LogV("unknown render event 0x%x ignored", e.id);
        return;
    }
}

void TlMarkBody(void* p) { TlMarkEvent(*static_cast<void**>(p)); }   // timeline mark

// ---- render-thread hitch probe (1.3 hitch investigation; diagnostics only, no behaviour change) ---------------------------
// The C# [hitch] probe sees only main-thread work. This one sees the render thread: every ToastRT render event is timed, and
// the wall time between two frame ticks (FSR_DISPATCH while FSR 4 runs, else FRAME_BEGIN) is compared with ToastRT's own event
// time inside it. Lines: "[rthitch] event X took N ms" (one event >= 20 ms) and "[rthitch] render thread: N ms between two X
// ..." (a tick gap >= 50 ms), with the UTC time to match C# lines. At most 20 lines per 10 s.
const char* EvName(int id)
{
    switch (id) {
    case RT_EVENT_INIT: return "INIT";                 case RT_EVENT_BUILD_SCENE: return "BUILD_SCENE";
    case RT_EVENT_PREWARM: return "PREWARM";           case RT_EVENT_FRAME_BEGIN: return "FRAME_BEGIN";
    case RT_EVENT_SUN_WAIT: return "SUN_WAIT";         case RT_EVENT_FRAME_END: return "FRAME_END";
    case RT_EVENT_RELEASE_SCENE: return "RELEASE_SCENE"; case RT_EVENT_SHUTDOWN: return "SHUTDOWN";
    case RT_EVENT_AREA_APPLY: return "AREA_APPLY";     case RT_EVENT_VIEW_PREWARM: return "VIEW_PREWARM";
    case RT_EVENT_VIEW_BEGIN: return "VIEW_BEGIN";     case RT_EVENT_VIEW_SUN_WAIT: return "VIEW_SUN_WAIT";
    case RT_EVENT_VIEW_END: return "VIEW_END";         case RT_EVENT_FSR_INIT: return "FSR_INIT";
    case RT_EVENT_FSR_PREWARM: return "FSR_PREWARM";   case RT_EVENT_FSR_DISPATCH: return "FSR_DISPATCH";
    case RT_EVENT_FSR_RELEASE: return "FSR_RELEASE";   case RT_EVENT_CLOUD_PREWARM: return "CLOUD_PREWARM";
    case RT_EVENT_FSR_PREWARM_SCOPE: return "FSR_PREWARM_SCOPE"; case RT_EVENT_FSR_DISPATCH_SCOPE: return "FSR_DISPATCH_SCOPE";   // 1.4
    case RT_EVENT_FSR_RELEASE_SCOPE: return "FSR_RELEASE_SCOPE";                                                                // 1.4
    default: return "other";
    }
}
struct HitchProbe {
    LARGE_INTEGER lastTick = {}, lastFsr = {}, winStart = {};
    int lastTickId = 0;
    double ourMs = 0, maxMs = 0;               // ToastRT event time since the last tick, and its largest event
    int maxId = 0, events = 0;
    uint64_t ticks = 0;
    uint32_t lines = 0, dropped = 0;
};
HitchProbe g_hp;
bool HitchLineAllowed(const LARGE_INTEGER& now)
{
    if (!g_hp.winStart.QuadPart || (now.QuadPart - g_hp.winStart.QuadPart) * g_qpcToMs >= 10000.0) {
        if (g_hp.dropped) Log("[rthitch] %u more lines dropped in the last 10 s (limit 20)", g_hp.dropped);
        g_hp.winStart = now; g_hp.lines = 0; g_hp.dropped = 0;
    }
    if (g_hp.lines >= 20) { ++g_hp.dropped; return false; }
    ++g_hp.lines;
    return true;
}
void UtcNow(char* b, size_t n) { SYSTEMTIME t; GetSystemTime(&t); snprintf(b, n, "%02u:%02u:%02u.%03u UTC", t.wHour, t.wMinute, t.wSecond, t.wMilliseconds); }

// At the start of an event: a frame tick closes the interval since the previous tick.
void HitchBefore(int id, const LARGE_INTEGER& t0)
{
    const bool fsr = id == RT_EVENT_FSR_DISPATCH;
    if (fsr) g_hp.lastFsr = t0;
    const bool fsrRecent = g_hp.lastFsr.QuadPart && (t0.QuadPart - g_hp.lastFsr.QuadPart) * g_qpcToMs < 1000.0;
    const bool tick = fsr || (id == RT_EVENT_FRAME_BEGIN && !fsrRecent);
    if (!tick) return;
    if (g_hp.lastTick.QuadPart && g_hp.lastTickId == id) {
        const double gap = (t0.QuadPart - g_hp.lastTick.QuadPart) * g_qpcToMs;
        if (gap >= 50.0 && gap < 5000.0 && HitchLineAllowed(t0)) {
            char utc[32]; UtcNow(utc, sizeof(utc));
            Log("[rthitch] render thread: %.1f ms between two %s events (tick %llu, %s); ToastRT's %d render events in it %.1f ms "
                "(largest: %s %.1f ms) -> %s", gap, EvName(id), (unsigned long long)g_hp.ticks, utc, g_hp.events, g_hp.ourMs,
                g_hp.maxId ? EvName(g_hp.maxId) : "none", g_hp.maxMs,
                g_hp.ourMs >= 0.5 * gap ? "ToastRT's render-thread work"
                                        : "not ToastRT's render-thread work (the game's render thread, Present / frame generation, the driver or a GPU wait elsewhere)");
        }
    }
    g_hp.lastTick = t0; g_hp.lastTickId = id; ++g_hp.ticks;
    g_hp.ourMs = 0; g_hp.maxMs = 0; g_hp.maxId = 0; g_hp.events = 0;
}
void HitchAfter(int id, void* data, const LARGE_INTEGER& t0)
{
    LARGE_INTEGER t1; QueryPerformanceCounter(&t1);
    const double ms = (t1.QuadPart - t0.QuadPart) * g_qpcToMs;
    g_hp.ourMs += ms; ++g_hp.events;
    if (ms > g_hp.maxMs) { g_hp.maxMs = ms; g_hp.maxId = id; }
    // INIT / BUILD_SCENE / PREWARM / SHUTDOWN are long by design (loading screens): only per-frame events are reported.
    const bool lifecycle = id == RT_EVENT_INIT || id == RT_EVENT_BUILD_SCENE || id == RT_EVENT_PREWARM || id == RT_EVENT_SHUTDOWN ||
                           id == RT_EVENT_RELEASE_SCENE || id == RT_EVENT_FSR_INIT || id == RT_EVENT_FSR_PREWARM || id == RT_EVENT_VIEW_PREWARM ||
                           id == RT_EVENT_CLOUD_PREWARM || id == RT_EVENT_FSR_PREWARM_SCOPE;   // 1.4: cloud prewarm, FSR scope prewarm
    if (ms >= 20.0 && !lifecycle && HitchLineAllowed(t1)) {
        char utc[32]; UtcNow(utc, sizeof(utc));
        Log("[rthitch] event %s took %.1f ms on the render thread (data %lld, tick %llu, %s)%s", EvName(id), ms, (long long)(intptr_t)data,
            (unsigned long long)g_hp.ticks, utc, id == RT_EVENT_FSR_DISPATCH ? "; phases in the [fsr] [rthitch] line" : "");
    }
}

void RenderEventBody(int id, void* data);
void RenderEventEntry(int id, void* data)
{
    if (id == RT_EVENT_TL_MARK || !g_qpcToMs) { RenderEventBody(id, data); return; }
    LARGE_INTEGER t0; QueryPerformanceCounter(&t0);
    HitchBefore(id, t0);
    RenderEventBody(id, data);
    HitchAfter(id, data, t0);
}

void RenderEventBody(int id, void* data)
{
    if ((id >= RT_EVENT_FSR_INIT && id <= RT_EVENT_FSR_RELEASE) ||
        (id >= RT_EVENT_FSR_PREWARM_SCOPE && id <= RT_EVENT_FSR_RELEASE_SCOPE)) {   // FSR: outside the RT Healthy() gate, own SEH guard (1.4: also the scope events 0x7424..0x7426)
        FsrOnEvent(id, data);
        return;
    }
    if (id == RT_EVENT_SHUTDOWN) FsrShutdown();    // FSR first (it may use our device), then RT, then the device
    if (id == RT_EVENT_TL_MARK) {                  // timeline mark (one atomic load unless a recording runs)
        if (TlHot() && n1::DevicePresent() && Healthy()) Guarded(TlMarkBody, &data);
        return;
    }
    const bool lifecycle = id == RT_EVENT_RELEASE_SCENE || id == RT_EVENT_SHUTDOWN;
    if (!lifecycle) {
        if (id == RT_EVENT_INIT) { if (Status() >= RT_STATUS_FATAL_FIRST) return; }
        else if (!Healthy()) return;    // unhealthy: everything but RELEASE / SHUTDOWN returns at once
    }
    const bool frameEv = id == RT_EVENT_FRAME_BEGIN || id == RT_EVENT_SUN_WAIT || id == RT_EVENT_FRAME_END;
    const int slot = (int)((intptr_t)data & (RT_RING - 1));
    LARGE_INTEGER t0, t1;
    QueryPerformanceCounter(&t0);
    if (id == RT_EVENT_FRAME_BEGIN) g_evMs[slot] = 0;

    EvCtx c{id, data};
    Guarded(EventBody, &c);
    if (id == RT_EVENT_SHUTDOWN) { EvCtx d{EV_SHUTDOWN_DEVICE, nullptr}; Guarded(EventBody, &d); }

    if (frameEv) {
        QueryPerformanceCounter(&t1);
        g_evMs[slot] += (t1.QuadPart - t0.QuadPart) * g_qpcToMs;
        if (id == RT_EVENT_FRAME_END) g_renderMs.store((float)g_evMs[slot]);
    }
}
} // namespace

const RtFrameParams& FrameSlot(int slot) { return g_snap[slot & (RT_RING - 1)]; }
const wchar_t* PluginDir() { return g_pluginDir; }
const wchar_t* AgilityDir() { return g_agilityW; }
const char* AgilityDirA() { return g_agilityA; }
uint32_t InitFlags() { return g_initFlags; }

} // namespace rt

using namespace rt;

extern "C" RT_API int32_t RtGetAbiVersion(void) { return RT_ABI_VERSION; }

extern "C" RT_API int32_t RtInit(const wchar_t* pluginDir, const wchar_t* agilityDir, uint32_t initFlags)
{
    std::lock_guard<std::mutex> l(g_initMx);
    // FSR-only (RT_INIT_FSR_ONLY) is allowed after a failed ray-tracing RtInit / INIT: FSR does not depend on RT's status.
    const bool fsrOnly = (initFlags & RT_INIT_FSR_ONLY) != 0;
    if (g_rtInitOk) return fsrOnly || Status() < RT_STATUS_FATAL_FIRST ? RT_STATUS_OK : Status();
    if (!fsrOnly && Status() >= RT_STATUS_FATAL_FIRST) return Status();
    LARGE_INTEGER f; QueryPerformanceFrequency(&f);
    g_qpcToMs = f.QuadPart ? 1000.0 / (double)f.QuadPart : 0.0;
    g_initFlags = initFlags;
    if (initFlags & RT_INIT_VERBOSE) n1::SetLogDetail(true);

    if (!pluginDir || !pluginDir[0] || !Normalize(pluginDir, g_pluginDir, false)) {
        Fail(RT_STATUS_FILES_MISSING, "RtInit: no (or too long) plugin folder");
        return fsrOnly ? RT_STATUS_FILES_MISSING : Status();
    }
    char u8[MAX_PATH * 3];
    ToUtf8(g_pluginDir, u8, sizeof(u8));
    // "features:" = capabilities inside API 3 that the C# side checks before using them (direct-shadows = RT_LIGHTF_DIRECT rows,
    // direct-shadows-many = RT_LIGHTF_DIRECT_MANY rows with the lights.w stochastic-tier bits; match-frame = RT_CF_MATCH_FRAME,
    // C# draws ray tracing in the hideout only when the DLL announces it; rain-ripples = RtReflParams.knobs.y is the rain
    // word RT_REFL_RAIN_*, rain; skinned-characters = the RtSkin* exports, RT_INST_SKIN_SLOT rows and RT_LIGHTF_SKIP_LOCAL,
    // ToastRT.h; area-shadows = area-shadow records in reserved0.z bits 16..31 + RT_EVENT_AREA_APPLY; area-lut = RtSetAreaLut, the
    // host hands over the game's area-light lookup tables (no area pass before them); light-shafts = light shafts
    // RT_LIGHTF_SHAFT rows, knobs.w bits 12..31 and RtGetSharedTexture(RT_SHARED_SHAFTS); fsr-upscale = the FSR 4 upscaling path:
    // the RtFsr* exports, RT_EVENT_FSR_* and RT_INIT_FSR_ONLY; sun-shafts = the RT_LIGHTF_SUNSHAFT row after the lamp-shaft rows,
    // lights.w bit 29 and the reserved0.z bits 8..15 word, added into RT_SHARED_SHAFTS; emissive-surfaces = RtSceneSetEmission,
    // glowing surfaces in reflection rays (t22) and RT_LIGHTF_EMIT_ADD / EMIT_4 glow rows in the exact block, debug views 32 / 33; scope-view = the RtView* exports and
    // RT_EVENT_VIEW_* (0x7410..0x7413): the game's optic camera traced as view 1; shaft-cookie = RtSetShaftCookie, the host hands
    // over the game's default spot cookie (no lamp-shaft pass before it; the DLL carries no cookie data).
    // 1.4: frame-ext = RtSubmitFrameExt (export 52), cb b0 944..1023, RtGetSharedTexture 11 / 12 at
    // PREWARM with RT_FF_SKIN_MOTION / RT_FF_STENCIL; cloud-shadows = RtSetCloudCookie (export 54), RT_EVENT_CLOUD_PREWARM, shared
    // texture 10 = t25, RT_EXT_CLOUD_SUN_AT_HIT / _SHAFTS (Clouds.hlsli); stencil-mask = RT_FF_STENCIL, shared texture 12 = t26,
    // RT_EXT_STENCIL_FP_MOTION (Dynamic.hlsli); sun-history-reset = RT_EXT_SUN_HISTORY_RESET (0x20) resets only the RR sun context.
    // 1.5: refl-rough = RT_EXT_REFL_DFG / _SO / _FOG (0x80 / 0x100 / 0x200) and the fog words extFlags.z / .w.
    // NOT announced: gb1-optional (prepare.hlsl reads GB1 for the RR guides every frame, so C# must keep copying it).
    // Words are separated by ", "; ", folder" must stay right after the last word (the C# parser stops there). Logged before any
    // branch, so FSR-only sessions print it too.
    Log("RtInit: ToastRT " TRT_VERSION ", API %d, features: direct-shadows, direct-shadows-many, match-frame, rain-ripples, " RT_FEATURE_SKINNED_CHARACTERS ", area-shadows, " RT_FEATURE_AREA_LUT ", light-shafts, " RT_FEATURE_FSR_UPSCALE ", " RT_FEATURE_SUN_SHAFTS ", " RT_FEATURE_SHAFTS_MERGE ", " RT_FEATURE_EMISSIVE_SURFACES ", " RT_FEATURE_SCOPE_VIEW ", " RT_FEATURE_SHAFT_COOKIE ", " RT_FEATURE_FRAME_EXT ", " RT_FEATURE_CLOUD_SHADOWS ", " RT_FEATURE_STENCIL_MASK ", " RT_FEATURE_SUN_HISTORY_RESET ", " RT_FEATURE_SKIN_MOTION ", " RT_FEATURE_FSR_DYNRES ", " RT_FEATURE_FSR_DEBUG_VIEW ", " RT_FEATURE_FSR_SCOPE ", " RT_FEATURE_FSR_GAME_INPUT ", " RT_FEATURE_MATERIAL_SPEC ", " RT_FEATURE_SHADOW_ONLY_ROWS ", " RT_FEATURE_D3D11_PASS ", " RT_FEATURE_CAMERA_STAGE ", " RT_FEATURE_FIXUP ", " RT_FEATURE_REFL_ROUGH ", " RT_FEATURE_LIGHTING_LOOK ", " RT_FEATURE_SUN_PBR ", folder \"%s\", flags 0x%x",   // 1.4: material-spec, shadow-only-rows   // 1.5: d3d11-pass, camera-stage, gbuffer-fixup, refl-rough, lighting-look, sun-pbr
        RT_ABI_VERSION, u8, initFlags);
    if (!DirExists(g_pluginDir)) {
        Fail(RT_STATUS_FILES_MISSING, "RtInit: folder \"%s\" does not exist", u8);
        return fsrOnly ? RT_STATUS_FILES_MISSING : Status();
    }
    // Opt-in D3D12 debug layer for our device only: a file "debug-layer.txt" in this folder; "gbv" in its first line
    // adds GPU-based validation. Needs D3D12SDKLayers.dll 1.616.0 next to D3D12Core.dll in the Agility folder (dev only).
    {
        wchar_t dl[MAX_PATH];
        FILE* f = swprintf(dl, MAX_PATH, L"%ls\\debug-layer.txt", g_pluginDir) < 0 ? nullptr : _wfopen(dl, L"rb");
        if (f) {
            char line[128] = {};
            if (!fgets(line, sizeof(line), f)) line[0] = 0;
            fclose(f);
            for (char* c = line; *c; ++c) if (*c >= 'A' && *c <= 'Z') *c = (char)(*c - 'A' + 'a');
            const int mode = strstr(line, "gbv") ? 2 : 1;
            n1::SetDebugLayer(mode);
            Log("debug-layer.txt found: D3D12 debug layer requested for our device%s", mode == 2 ? ", with GPU-based validation" : "");
        }
    }
    if (initFlags & RT_INIT_FSR_ONLY) {
        // FSR-only session: no ray tracing (no RR files, no INIT event: it stays ignored and RtGetStatus stays NOT_INIT).
        // RT_EVENT_FSR_INIT makes FSR's own device. A later RtInit without the flag still brings ray tracing up.
        ResolveAgility(agilityDir, initFlags);
        Log("RtInit: FSR-only session (RT_INIT_FSR_ONLY): ray tracing stays off");
        return RT_STATUS_OK;
    }
    wchar_t den[MAX_PATH];
    if (swprintf(den, MAX_PATH, L"%ls\\amd_fidelityfx_denoiser_dx12.dll", g_pluginDir) < 0 || !FileExists(den)) {
        Fail(RT_STATUS_FILES_MISSING, "amd_fidelityfx_denoiser_dx12.dll missing in \"%s\"", u8);
        return Status();
    }
    ResolveAgility(agilityDir, initFlags);
    if (!DenoiserLoad(g_pluginDir)) {
        if (Status() < RT_STATUS_FATAL_FIRST)
            Fail(RT_STATUS_FILES_MISSING, "amd_fidelityfx_loader_dx12.dll missing or incomplete in \"%s\"", u8);
        return Status();
    }
    g_rtInitOk = true;
    return RT_STATUS_OK;     // RtGetStatus stays NOT_INIT until the INIT render event has run
}

extern "C" RT_API void* RtGetRenderEventFunc(void) { return reinterpret_cast<void*>(&RenderEventEntry); }

extern "C" RT_API int32_t RtSubmitFrame(int32_t slot, const RtFrameParams* p)
{
    if (!p || p->structSize != sizeof(RtFrameParams)) {
        Fail(RT_STATUS_BAD_PARAMS, "RtSubmitFrame: structSize %u, expected %u (ToastRT.dll and SPT-Redstone.dll do not match)",
             p ? p->structSize : 0u, (unsigned)sizeof(RtFrameParams));
        return RT_STATUS_BAD_PARAMS;
    }
    const int s = slot & (RT_RING - 1);
    {
        std::lock_guard<std::mutex> l(g_ringMx);
        memcpy(&g_ring[s], p, sizeof(RtFrameParams));
        ++g_seq[s];
    }
    return Status();
}

extern "C" RT_API int32_t RtGetStatus(void) { return Status(); }

extern "C" RT_API int32_t RtGetStatusText(char* buf, int32_t cap) { return n1::StatusText(buf, cap); }

extern "C" RT_API void RtQueryStats(RtStats* out)
{
    if (!out || out->structSize != sizeof(RtStats)) return;
    RtStats s;
    memset(&s, 0, sizeof(s));
    s.structSize = sizeof(RtStats);
    for (int i = 0; i < RT_STAGE_COUNT; ++i) { s.gpuMs[i] = -1.f; s.gpuMsAvg[i] = -1.f; }
    s.framesRendered = g_framesRendered.load();
    s.lastFrameIndex = g_lastFrameIndex.load();
    s.renderThreadMs = g_renderMs.load();
    s.width = g_lastW.load();
    s.height = g_lastH.load();
    double used = 0, budget = 0;
    if (VramQuery(used, budget)) { s.vramUsedMB = (float)used; s.vramBudgetMB = (float)budget; }
    s.sceneMB = TrackedMB("scene");
    s.rrMB = TrackedMB("rr");
    s.texturesMB = TrackedMB("frame");
    n1::FillD11Stats(s);
    FrameFillStats(s);
    SceneFillStats(s);
    DenoiserFillStats(s);
    s.structSize = sizeof(RtStats);
    s.status = Status();
    *out = s;
}

extern "C" RT_API int32_t RtNextLogLine(char* buf, int32_t cap) { return n1::NextLogLine(buf, cap); }

extern "C" RT_API void RtSetLogDetail(int32_t on)
{
    n1::SetLogDetail(on != 0);
    Log("verbose log %s", on ? "on" : "off");
}
