// Proxy.cpp - the proxy IDXGISwapChain4 handed to the D3D11 game, our D3D12 device, AMD's FG swap chain and FG context.
//
// Per Present (game's render thread):
//   D3D11: Signal(shared fence, v) + Flush
//   D3D12 (our direct queue = AMD's "game queue"): Wait(v); copy shared back buffer -> AMD swap chain back buffer; copy the
//   shared depth / motion / HUD-less into private textures; ffxConfigure(FG); ffxDispatch(PrepareV2); Execute; Signal(v+1)
//   D3D11: Wait(v+1) (the game may render into the shared back buffer again only after our copy)
//   Anti-Lag 2: MarkEndOfFrameRendering + the private data AMD's swap chain reads to tag generated frames
//   AMD swap chain Present: it calls our frame generation callback (ffxDispatch FG) and paces real + generated frames.
// Call order per frame (required by FG 4.0.2): Configure -> PrepareV2 -> FG dispatch (callback). frameID grows by 1 per frame.
#include "RfgInternal.h"
#include <d3d12sdklayers.h>   // ID3D12Debug / ID3D12InfoQueue1 (opt-in debug layer)
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <thread>
#include <vector>

namespace rfg {

namespace {

const GUID IID_RfgProxy = {0x5bde1a3c, 0x7f0e, 0x4d1b, {0x9a, 0x61, 0x2c, 0x0e, 0x55, 0x8a, 0x41, 0x07}};   // ours: "is this our proxy?"
const GUID IID_IFfxAntiLag2Data = {0x5083ae5b, 0x8070, 0x4fca, {0x8e, 0xe5, 0x35, 0x82, 0xdd, 0x36, 0x7d, 0x13}};

DXGI_FORMAT Typeless(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R8G8B8A8_UNORM: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: return DXGI_FORMAT_R8G8B8A8_TYPELESS;
    case DXGI_FORMAT_B8G8R8A8_UNORM: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB: return DXGI_FORMAT_B8G8R8A8_TYPELESS;
    case DXGI_FORMAT_R10G10B10A2_UNORM: return DXGI_FORMAT_R10G10B10A2_TYPELESS;
    case DXGI_FORMAT_R16G16B16A16_FLOAT: return DXGI_FORMAT_R16G16B16A16_TYPELESS;
    default: return f;
    }
}
// The numeric member of a back-buffer TYPELESS group (the group RFG_INSTALL_TYPELESS_BB creates); any other format as is.
DXGI_FORMAT ConcreteFormat(DXGI_FORMAT f)
{
    switch (f) {
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: return DXGI_FORMAT_B8G8R8A8_UNORM;
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: return DXGI_FORMAT_R10G10B10A2_UNORM;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
    default: return f;
    }
}
DXGI_FORMAT NoSrgb(DXGI_FORMAT f)
{
    if (f == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB) return DXGI_FORMAT_R8G8B8A8_UNORM;
    if (f == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB) return DXGI_FORMAT_B8G8R8A8_UNORM;
    return f;
}

void Barrier(ID3D12GraphicsCommandList* l, ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES b)
{
    if (a == b) return;
    D3D12_RESOURCE_BARRIER br = {};
    br.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    br.Transition.pResource = r; br.Transition.StateBefore = a; br.Transition.StateAfter = b;
    br.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
    l->ResourceBarrier(1, &br);
}

struct InteropTexture {
    ComPtr<ID3D12Resource> r12;
    ComPtr<ID3D11Texture2D> t11;
    UINT w = 0, h = 0; DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN;
    void Reset() { t11.Reset(); r12.Reset(); w = h = 0; fmt = DXGI_FORMAT_UNKNOWN; }
};
struct PrivTex {
    ComPtr<ID3D12Resource> r;
    D3D12_RESOURCE_STATES state = D3D12_RESOURCE_STATE_COMMON;
    UINT w = 0, h = 0; DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN;
    void Reset() { r.Reset(); w = h = 0; fmt = DXGI_FORMAT_UNKNOWN; state = D3D12_RESOURCE_STATE_COMMON; }
};

typedef HRESULT(WINAPI* PFN_CF2)(UINT, REFIID, void**);
typedef HRESULT(WINAPI* PFN_D3D12GetInterface)(REFCLSID, REFIID, void**);

void FfxMessage(uint32_t type, const wchar_t* msg) { Log("ffx %s: %s", type == 0 ? "ERROR" : "warning", U8(msg).c_str()); }

// D3D12 debug layer messages (any thread). Per message id: the first 8, then every 200th (with the count).
std::mutex s_msgMx; struct MsgCount { int id; uint32_t n; }; MsgCount s_msgCounts[64]; int s_msgUsed = 0;
void __stdcall OnD3D12Message(D3D12_MESSAGE_CATEGORY, D3D12_MESSAGE_SEVERITY sev, D3D12_MESSAGE_ID id, const char* desc, void*)
{
    uint32_t n = 0;
    {
        std::lock_guard<std::mutex> l(s_msgMx);
        MsgCount* m = nullptr;
        for (int i = 0; i < s_msgUsed; ++i) if (s_msgCounts[i].id == (int)id) { m = &s_msgCounts[i]; break; }
        if (!m && s_msgUsed < 64) { m = &s_msgCounts[s_msgUsed++]; m->id = (int)id; m->n = 0; }
        n = m ? ++m->n : 1;
    }
    if (n > 8 && (n % 200) != 0) return;
    const char* s = sev == D3D12_MESSAGE_SEVERITY_CORRUPTION ? "CORRUPTION" : sev == D3D12_MESSAGE_SEVERITY_ERROR ? "ERROR" :
                    sev == D3D12_MESSAGE_SEVERITY_WARNING ? "WARNING" : sev == D3D12_MESSAGE_SEVERITY_INFO ? "INFO" : "MESSAGE";
    if (n > 8) Log("D3D12 %s: [id %d, %u times] %.900s", s, (int)id, n, desc ? desc : "");
    else Log("D3D12 %s: [id %d] %.900s", s, (int)id, desc ? desc : "");
}
// ---- device-loss report: the digest / format block is ToastRT's Interop.h block, copied byte for byte (a ToastRT unit test
// checks it and compares the two copies); the collector below reads DRED.
// ==== loss digest: shared block begin ====
namespace loss {

constexpr int kWalkLimit = 512;      // nodes walked per linked list: a corrupt or cyclic list stops here
constexpr int kMaxLines = 30;        // lines per report: the log queue keeps 256, the lines before the loss must survive
constexpr int kLineCap = 400;        // characters per line, prefix included
constexpr int kRunShown = 6;         // in-progress command lists with a line of their own
constexpr int kIdleShown = 4;        // not-started command lists named
constexpr int kAllocShown = 5;       // allocation nodes shown per list (existing, recently freed)
constexpr int kOpsBefore = 3, kOpsAfter = 2;   // operation window around the stopping operation
constexpr int kCtxShown = 3;         // breadcrumb context strings shown per list
constexpr uint32_t kCtxScan = 4096;  // context entries scanned per list
constexpr int kNameCap = 64, kCtxCap = 48;

// D3D12_AUTO_BREADCRUMB_OP, indexed by value (d3d12.h).
inline const char* OpName(uint32_t op)
{
    static const char* const k[] = {
        "SETMARKER", "BEGINEVENT", "ENDEVENT", "DRAWINSTANCED", "DRAWINDEXEDINSTANCED", "EXECUTEINDIRECT", "DISPATCH",
        "COPYBUFFERREGION", "COPYTEXTUREREGION", "COPYRESOURCE", "COPYTILES", "RESOLVESUBRESOURCE", "CLEARRENDERTARGETVIEW",
        "CLEARUNORDEREDACCESSVIEW", "CLEARDEPTHSTENCILVIEW", "RESOURCEBARRIER", "EXECUTEBUNDLE", "PRESENT", "RESOLVEQUERYDATA",
        "BEGINSUBMISSION", "ENDSUBMISSION", "DECODEFRAME", "PROCESSFRAMES", "ATOMICCOPYBUFFERUINT", "ATOMICCOPYBUFFERUINT64",
        "RESOLVESUBRESOURCEREGION", "WRITEBUFFERIMMEDIATE", "DECODEFRAME1", "SETPROTECTEDRESOURCESESSION", "DECODEFRAME2",
        "PROCESSFRAMES1", "BUILDRAYTRACINGACCELERATIONSTRUCTURE", "EMITRAYTRACINGACCELERATIONSTRUCTUREPOSTBUILDINFO",
        "COPYRAYTRACINGACCELERATIONSTRUCTURE", "DISPATCHRAYS", "INITIALIZEMETACOMMAND", "EXECUTEMETACOMMAND", "ESTIMATEMOTION",
        "RESOLVEMOTIONVECTORHEAP", "SETPIPELINESTATE1", "INITIALIZEEXTENSIONCOMMAND", "EXECUTEEXTENSIONCOMMAND", "DISPATCHMESH",
        "ENCODEFRAME", "RESOLVEENCODEROUTPUTMETADATA"};
    static_assert(sizeof(k) / sizeof(k[0]) == D3D12_AUTO_BREADCRUMB_OP_RESOLVEENCODEROUTPUTMETADATA + 1, "one name per op value");
    return op < sizeof(k) / sizeof(k[0]) ? k[op] : nullptr;
}

// D3D12_DRED_ALLOCATION_TYPE (d3d12.h): values start at 19; null = a value the enum does not use.
inline const char* AllocTypeName(uint32_t t)
{
    static const char* const k[] = {
        "COMMAND_QUEUE", "COMMAND_ALLOCATOR", "PIPELINE_STATE", "COMMAND_LIST", "FENCE", "DESCRIPTOR_HEAP", "HEAP", nullptr,
        "QUERY_HEAP", "COMMAND_SIGNATURE", "PIPELINE_LIBRARY", "VIDEO_DECODER", nullptr, "VIDEO_PROCESSOR", nullptr, "RESOURCE",
        "PASS", "CRYPTOSESSION", "CRYPTOSESSIONPOLICY", "PROTECTEDRESOURCESESSION", "VIDEO_DECODER_HEAP", "COMMAND_POOL",
        "COMMAND_RECORDER", "STATE_OBJECT", "METACOMMAND", "SCHEDULINGGROUP", "VIDEO_MOTION_ESTIMATOR", "VIDEO_MOTION_VECTOR_HEAP",
        "VIDEO_EXTENSION_COMMAND", "VIDEO_ENCODER", "VIDEO_ENCODER_HEAP"};
    static_assert(sizeof(k) / sizeof(k[0]) == D3D12_DRED_ALLOCATION_TYPE_VIDEO_ENCODER_HEAP - D3D12_DRED_ALLOCATION_TYPE_COMMAND_QUEUE + 1,
                  "one slot per allocation type value");
    const uint32_t first = D3D12_DRED_ALLOCATION_TYPE_COMMAND_QUEUE;
    return t >= first && t - first < sizeof(k) / sizeof(k[0]) ? k[t - first] : nullptr;
}

inline const char* ReasonName(HRESULT hr)
{
    switch (hr) {
    case DXGI_ERROR_DEVICE_HUNG: return "DEVICE_HUNG";
    case DXGI_ERROR_DEVICE_REMOVED: return "DEVICE_REMOVED";
    case DXGI_ERROR_DEVICE_RESET: return "DEVICE_RESET";
    case DXGI_ERROR_DRIVER_INTERNAL_ERROR: return "DRIVER_INTERNAL_ERROR";
    case DXGI_ERROR_INVALID_CALL: return "INVALID_CALL";
    case E_OUTOFMEMORY: return "E_OUTOFMEMORY";
    default: return nullptr;
    }
}

inline const char* StateName(int s)
{
    switch (s) {
    case D3D12_DRED_DEVICE_STATE_HUNG: return "HUNG";
    case D3D12_DRED_DEVICE_STATE_FAULT: return "FAULT";
    case D3D12_DRED_DEVICE_STATE_PAGEFAULT: return "PAGEFAULT";
    default: return "UNKNOWN";
    }
}

// A debug name: the wide one first, then the narrow one, then "(unnamed)". Bounded reads, always terminated.
inline void NameOf(const wchar_t* w, const char* a, char* out, int cap)
{
    out[0] = 0;
    if (w && w[0]) {
        wchar_t tmp[kNameCap];
        const size_t n = wcsnlen(w, kNameCap - 1);
        memcpy(tmp, w, n * sizeof(wchar_t));
        tmp[n] = 0;
        char wide[kNameCap * 3];
        if (WideCharToMultiByte(CP_UTF8, 0, tmp, -1, wide, (int)sizeof(wide), nullptr, nullptr) > 0) {
            snprintf(out, (size_t)cap, "%s", wide);
            if (out[0]) return;
        }
    }
    if (a && a[0]) { snprintf(out, (size_t)cap, "%.*s", cap - 1, a); return; }
    snprintf(out, (size_t)cap, "(unnamed)");
}

struct CrumbList {                    // one command list that stopped part-way
    char list[kNameCap], queue[kNameCap];
    uint32_t count = 0, done = 0;     // operations recorded / completed (the stopping operation is at index done)
    uint32_t winFirst = 0, winCount = 0;
    uint32_t ops[kOpsBefore + 1 + kOpsAfter] = {};
    bool haveOps = false;
    uint32_t ctxShown = 0;
    uint32_t ctxIndex[kCtxShown] = {};
    char ctxText[kCtxShown][kCtxCap];
};
struct Alloc {                        // one allocation node
    char name[kNameCap];
    uint32_t type = 0;
    bool haveRange = false;           // base / size known (existing resources with a GPU VA only)
    uint64_t base = 0, size = 0;
};
struct Digest {
    HRESULT reason = S_OK;            // GetDeviceRemovedReason
    int level = -1;                   // DRED interface read: 2, 1, 0; -1 = none
    int state = -1;                   // D3D12_DRED_DEVICE_STATE (level 2), -1 = not read
    HRESULT crumbsHr = E_NOTIMPL;     // result of the breadcrumb output call (E_NOTIMPL = not called)
    HRESULT faultHr = E_NOTIMPL;      // result of the page-fault output call
    uint32_t lists = 0, completed = 0, running = 0, idle = 0;
    bool crumbsCut = false;
    CrumbList run[kRunShown];
    uint32_t runShown = 0;
    char idleName[kIdleShown][kNameCap];
    uint32_t idleShown = 0;
    uint64_t faultVa = 0;
    bool haveFaultFlags = false;
    uint32_t faultFlags = 0;
    Alloc live[kAllocShown], freed[kAllocShown];
    uint32_t liveShown = 0, liveTotal = 0, freedShown = 0, freedTotal = 0;
    bool liveCut = false, freedCut = false;
};

// Breadcrumb context strings (output 1 nodes only) whose operation index lies inside the list's window.
template <class Node> inline void Contexts(const Node&, CrumbList&) {}
inline void Contexts(const D3D12_AUTO_BREADCRUMB_NODE1& n, CrumbList& c)
{
    if (!n.pBreadcrumbContexts) return;
    const uint32_t m = n.BreadcrumbContextsCount < kCtxScan ? n.BreadcrumbContextsCount : kCtxScan;
    for (uint32_t i = 0; i < m && c.ctxShown < (uint32_t)kCtxShown; ++i) {
        const D3D12_DRED_BREADCRUMB_CONTEXT& x = n.pBreadcrumbContexts[i];
        if (x.BreadcrumbIndex < c.winFirst || x.BreadcrumbIndex >= c.winFirst + c.winCount) continue;
        c.ctxIndex[c.ctxShown] = x.BreadcrumbIndex;
        NameOf(x.pContextString, nullptr, c.ctxText[c.ctxShown], kCtxCap);
        ++c.ctxShown;
    }
}

// Walks a breadcrumb list (D3D12_AUTO_BREADCRUMB_NODE or ..._NODE1) into d. At most kWalkLimit nodes.
template <class Node> inline void WalkCrumbs(const Node* head, Digest& d)
{
    int walked = 0;
    for (const Node* n = head; n; n = n->pNext) {
        if (walked == kWalkLimit) { d.crumbsCut = true; break; }
        ++walked;
        ++d.lists;
        const uint32_t count = n->BreadcrumbCount;
        const uint32_t last = n->pLastBreadcrumbValue ? *n->pLastBreadcrumbValue : 0u;
        if (last >= count) { ++d.completed; continue; }
        if (last == 0) {
            ++d.idle;
            if (d.idleShown < (uint32_t)kIdleShown) NameOf(n->pCommandListDebugNameW, n->pCommandListDebugNameA, d.idleName[d.idleShown++], kNameCap);
            continue;
        }
        ++d.running;
        if (d.runShown >= (uint32_t)kRunShown) continue;
        CrumbList& c = d.run[d.runShown++];
        NameOf(n->pCommandListDebugNameW, n->pCommandListDebugNameA, c.list, kNameCap);
        NameOf(n->pCommandQueueDebugNameW, n->pCommandQueueDebugNameA, c.queue, kNameCap);
        c.count = count;
        c.done = last;
        c.winFirst = last > (uint32_t)kOpsBefore ? last - (uint32_t)kOpsBefore : 0u;
        const uint32_t end = last + (uint32_t)kOpsAfter + 1u < count ? last + (uint32_t)kOpsAfter + 1u : count;
        c.winCount = end - c.winFirst;
        c.haveOps = n->pCommandHistory != nullptr;
        for (uint32_t i = 0; c.haveOps && i < c.winCount; ++i) c.ops[i] = (uint32_t)n->pCommandHistory[c.winFirst + i];
        Contexts(*n, c);
    }
}

// Range of a live object (base, size); false = unknown. Called only for existing nodes of output 1/2.
typedef bool (*ResolveFn)(const IUnknown* object, uint64_t& base, uint64_t& size, void* user);
template <class Node> inline const IUnknown* ObjectOf(const Node&) { return nullptr; }
inline const IUnknown* ObjectOf(const D3D12_DRED_ALLOCATION_NODE1& n) { return n.pObject; }

// Walks an allocation list (D3D12_DRED_ALLOCATION_NODE or ..._NODE1). At most kWalkLimit nodes.
template <class Node> inline void WalkAllocs(const Node* head, Alloc* out, uint32_t& shown, uint32_t& total, bool& cut,
                                             ResolveFn resolve, void* user)
{
    int walked = 0;
    for (const Node* n = head; n; n = n->pNext) {
        if (walked == kWalkLimit) { cut = true; break; }
        ++walked;
        ++total;
        if (shown >= (uint32_t)kAllocShown) continue;
        Alloc& a = out[shown++];
        NameOf(n->ObjectNameW, n->ObjectNameA, a.name, kNameCap);
        a.type = (uint32_t)n->AllocationType;
        a.haveRange = false; a.base = a.size = 0;
        const IUnknown* o = ObjectOf(*n);
        if (resolve && o) a.haveRange = resolve(o, a.base, a.size, user);
    }
}

// One output line at a time: "device loss (<who>): " + text, at most kLineCap characters ("..." marks a cut), at most
// kMaxLines lines per report.
typedef void (*LineFn)(const char* line, void* user);
struct LineWriter {
    LineFn emit; void* user; const char* who;
    int lines = 0, len = 0;
    char buf[kLineCap + 1];
    LineWriter(LineFn e, void* u, const char* w) : emit(e), user(u), who(w ? w : "?") { buf[0] = 0; }
    void Begin() { len = 0; buf[0] = 0; Add("device loss (%.*s): ", kNameCap, who); }   // a long label cannot crowd out the text
    void Add(const char* fmt, ...)
    {
        if (len >= kLineCap) return;
        va_list ap; va_start(ap, fmt);
        const int r = vsnprintf(buf + len, (size_t)(kLineCap + 1 - len), fmt, ap);
        va_end(ap);
        if (r < 0) return;
        if (len + r > kLineCap) { len = kLineCap; memcpy(buf + kLineCap - 3, "...", 3); buf[kLineCap] = 0; }
        else len += r;
    }
    void End() { if (lines < kMaxLines) { emit(buf, user); ++lines; } }
};

inline void AllocLine(LineWriter& w, const char* kind, const Alloc& a, uint64_t faultVa)
{
    w.Begin();
    const char* t = AllocTypeName(a.type);
    w.Add("%s allocation \"%s\" ", kind, a.name);
    if (t) w.Add("%s", t); else w.Add("type %u", a.type);
    if (a.haveRange) {
        w.Add(", GPU VA 0x%llx-0x%llx", (unsigned long long)a.base, (unsigned long long)(a.base + a.size));
        if (faultVa >= a.base && faultVa - a.base < a.size) w.Add(", fault at +0x%llx", (unsigned long long)(faultVa - a.base));
    }
    w.End();
}

// Turns a digest into lines (at most kMaxLines, each at most kLineCap characters). Returns the number of lines.
inline int Format(const Digest& d, const char* who, LineFn emit, void* user)
{
    LineWriter w(emit, user, who);
    const bool crumbs = SUCCEEDED(d.crumbsHr), fault = SUCCEEDED(d.faultHr);

    // 1. summary
    w.Begin();
    const char* rn = ReasonName(d.reason);
    if (d.reason == S_OK) w.Add("not removed (reason S_OK)");
    else if (rn) w.Add("removed reason 0x%08lx (%s)", (unsigned long)d.reason, rn);
    else w.Add("removed reason 0x%08lx", (unsigned long)d.reason);
    if (d.level < 0) w.Add("; no DRED interface");
    else {
        w.Add("; DRED level %d", d.level);
        if (d.level == 2) w.Add(", device state %s", StateName(d.state));
    }
    if (crumbs) w.Add("; command lists: %u completed, %u in progress, %u not started", d.completed, d.running, d.idle);
    else if (d.level >= 0) w.Add("; breadcrumbs not available (0x%08lx)", (unsigned long)d.crumbsHr);
    if (fault) { if (d.faultVa) w.Add("; page fault"); else w.Add("; no page fault"); }
    else if (d.level >= 0) w.Add("; page-fault data not available (0x%08lx)", (unsigned long)d.faultHr);
    w.End();

    // 2. why there is nothing more to show
    if (d.level < 0) {
        w.Begin(); w.Add("the device offers no DRED interface (DRED off for this device, or the runtime lacks it): no breadcrumbs"); w.End();
    } else if (d.reason == S_OK) {
        w.Begin(); w.Add("the device is not removed: dry run (DRED fills its outputs only after a removal)"); w.End();
    } else if (!crumbs && !fault) {
        w.Begin(); w.Add("DRED was not enabled for this device (RT_INIT_DRED / install flag off): no breadcrumbs or page-fault data"); w.End();
    }

    // 3. command lists that stopped part-way
    for (uint32_t i = 0; crumbs && i < d.runShown; ++i) {
        const CrumbList& c = d.run[i];
        w.Begin();
        w.Add("in progress: list \"%s\" on queue \"%s\": %u / %u", c.list, c.queue, c.done, c.count);
        if (c.haveOps && c.done >= c.winFirst && c.done - c.winFirst < c.winCount) {
            const uint32_t op = c.ops[c.done - c.winFirst];
            const char* on = OpName(op);
            if (on) w.Add(", stopped at %s", on); else w.Add(", stopped at op %u", op);
            w.Add("; ops %u-%u:", c.winFirst, c.winFirst + c.winCount - 1);
            for (uint32_t k = 0; k < c.winCount; ++k) {
                const char* nm = OpName(c.ops[k]);
                const bool stop = c.winFirst + k == c.done;
                if (nm) w.Add(stop ? " [%s]" : " %s", nm); else w.Add(stop ? " [op %u]" : " op %u", c.ops[k]);
            }
        } else if (!c.haveOps) {
            w.Add(", no command history");
        }
        for (uint32_t k = 0; k < c.ctxShown; ++k) w.Add("; context at %u \"%s\"", c.ctxIndex[k], c.ctxText[k]);
        w.End();
    }
    if (crumbs && d.running > d.runShown) { w.Begin(); w.Add("+%u more in progress", d.running - d.runShown); w.End(); }

    // 4. command lists that never started
    if (crumbs && d.idle) {
        w.Begin();
        w.Add("not started (%u):", d.idle);             // the count first: long names cannot cut it off
        for (uint32_t i = 0; i < d.idleShown; ++i) w.Add("%s \"%s\"", i ? "," : "", d.idleName[i]);
        if (d.idle > d.idleShown) w.Add(" +%u more", d.idle - d.idleShown);
        w.End();
    }
    if (crumbs && d.crumbsCut) { w.Begin(); w.Add("breadcrumb list walk cut at %d nodes (corrupt or cyclic list)", kWalkLimit); w.End(); }

    // 5. page fault
    if (fault && d.faultVa) {
        w.Begin();
        w.Add("page fault at GPU VA 0x%llx", (unsigned long long)d.faultVa);
        if (d.haveFaultFlags) w.Add(", flags 0x%x", d.faultFlags);
        w.Add("; allocations at that address: %u existing, %u recently freed", d.liveTotal, d.freedTotal);
        w.End();
        for (uint32_t i = 0; i < d.liveShown; ++i) AllocLine(w, "existing", d.live[i], d.faultVa);
        if (d.liveTotal > d.liveShown) { w.Begin(); w.Add("+%u more existing", d.liveTotal - d.liveShown); w.End(); }
        if (d.liveCut) { w.Begin(); w.Add("existing-allocation list walk cut at %d nodes (corrupt or cyclic list)", kWalkLimit); w.End(); }
        for (uint32_t i = 0; i < d.freedShown; ++i) AllocLine(w, "recently freed", d.freed[i], d.faultVa);
        if (d.freedTotal > d.freedShown) { w.Begin(); w.Add("+%u more recently freed", d.freedTotal - d.freedShown); w.End(); }
        if (d.freedCut) { w.Begin(); w.Add("freed-allocation list walk cut at %d nodes (corrupt or cyclic list)", kWalkLimit); w.End(); }
    }
    return w.lines;
}

} // namespace loss
// ==== loss digest: shared block end ====

// GPU VA range of a live allocation node's object, under our SEH guard (a fault only drops this range).
struct RangeCall { ID3D12Device* dev; const IUnknown* obj; uint64_t base, size; bool ok; };
void RangeBody(void* p)
{
    RangeCall* c = static_cast<RangeCall*>(p);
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
    if (!obj || !Guarded(RangeBody, &c) || !c.ok) return false;
    base = c.base; size = c.size;
    return true;
}
void EmitLossLine(const char* line, void*) { Log("%s", line); }

// Newest DRED interface first (2, 1, 0); every output is read only when its call succeeds. One summary line always.
void DeviceLossReport(ID3D12Device* dev, const char* who)
{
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

} // namespace

class Proxy;
static Proxy* s_active = nullptr;     // the one live proxy (guarded by s_activeMx)
static std::mutex s_activeMx;

class Proxy final : public IDXGISwapChain4 {
public:
    std::atomic<ULONG> ref{1};
    std::recursive_mutex mx;
    // game side
    ComPtr<ID3D11Device> d11; ComPtr<ID3D11Device1> d11_1; ComPtr<ID3D11Device5> d11_5;
    ComPtr<ID3D11DeviceContext> ctx; ComPtr<ID3D11DeviceContext4> ctx4;
    HWND hwnd = nullptr;
    DXGI_SWAP_CHAIN_DESC1 desc = {};
    DXGI_SWAP_CHAIN_FULLSCREEN_DESC fsDesc = {}; bool hasFs = false;
    // our side
    ComPtr<ID3D12Device> d12;
    ComPtr<ID3D12CommandQueue> queue;
    // two one-writer fences (one shared fence written by both sides could go backwards and deadlock a later wait):
    //   fence / fence11: written only by our queue (D3D11 + CPU wait on it); fenceIn / fenceIn11: written only by D3D11
    ComPtr<ID3D12Fence> fence, fenceIn; ComPtr<ID3D11Fence> fence11, fenceIn11; UINT64 fenceVal = 0, inVal = 0; HANDLE fenceEvt = nullptr;
    ComPtr<ID3D12CommandAllocator> alloc[3]; UINT64 allocatorDone[3] = {}; UINT allocIdx = 0;
    ComPtr<ID3D12GraphicsCommandList> list;
    // diagnostics (install flags RFG_INSTALL_DRED / RFG_INSTALL_D3D12_DEBUG) + device-removed watch
    bool debugLayer = false, dred = false; ComPtr<ID3D12InfoQueue1> infoQ;
    bool removed = false; HRESULT removedHr = S_OK;
    // AMD
    ffxContext scCtx = nullptr, fgCtx = nullptr;
    ComPtr<IDXGISwapChain4> sc;
    ffxCreateContextDescFrameGenerationSwapChainForHwndDX12 scDesc{};       // must stay alive while scCtx lives
    ffxCreateContextDescFrameGenerationSwapChainVersionDX12 scVer{};
    DXGI_SWAP_CHAIN_DESC1 scDesc1 = {}; DXGI_SWAP_CHAIN_FULLSCREEN_DESC scFs = {};
    // FG context + its create descs (ffx: "pointers passed in desc must remain live until ffxDestroyContext")
    struct FgHold { ffxContext ctx = nullptr; ffxCreateContextDescFrameGeneration d{}; ffxCreateBackendDX12Desc b{};
                    ffxCreateContextDescFrameGenerationVersion v{}; uint32_t flags = 0; UINT w = 0, h = 0; double ms = 0; ffxReturnCode_t r = 0; };
    FgHold* fg = nullptr;
    uint32_t fgCtxFlags = 0; UINT fgW = 0, fgH = 0; bool fgCreateFailed = false;
    // The first FG context of a process takes seconds to create (about 6 s on an RX 9070 XT: the ML model loads). It is created
    // on a background thread when the proxy starts (while the game starts); frames go out without generation until it is ready.
    std::thread warm; std::atomic<int> warmState{0};   // 0 none, 1 running, 2 done
    FgHold* warmHold = nullptr;
    // shared + private textures
    InteropTexture bb, sDepth, sMotion, sHudless, sUi;
    PrivTex pDepth, pMotion, pHudless[2], pUi;
    bool uiRegistered = false;
    // frame state
    RfgFrameParams slots[8] = {}; std::atomic<uint32_t> slotNext{0};
    RfgFrameParams pending = {}; bool pendingValid = false; bool hudlessCaptured = false;
    uint64_t frameId = 0; bool lastFgOn = false; uint64_t presents = 0;
    double copyMsAvg = 0;
    // Anti-Lag 2
    al2::Context al2{}; int al2State = -1;   // -1 not tried, 0 unavailable, 1 ok
    struct Al2Data { al2::Context* context; bool enabled; };
    // capture (test)
    std::mutex capMx; uint64_t capIndex = 0; bool capArmed = false, capRecorded = false; UINT64 capFence = 0;
    ComPtr<ID3D12Resource> rbGen, rbReal; D3D12_PLACED_SUBRESOURCE_FOOTPRINT capFp = {}; UINT capW = 0, capH = 0; UINT64 capTotal = 0;
    // GPU timestamps: input -> frame rendered (our queue reaches the copy only after D3D11 finished the frame)
    ComPtr<ID3D12QueryHeap> tsHeap; ComPtr<ID3D12Resource> tsRb; UINT64 tsFreq = 0; UINT64 calGpu = 0, calCpu = 0; int calAge = 1000;
    struct TsSlot { UINT64 fence = 0; int64_t input = 0; bool valid = false; } tsSlot[64]; UINT tsNext = 0;
    // present stamps (test)
    std::mutex stampMx; std::vector<RfgPresentStamp> stamps; std::vector<int64_t> inputQpcByFrame = std::vector<int64_t>(64, 0);

    // ------------------------------------------------------------------ setup
    HRESULT Init(IDXGIFactory2* factory, ID3D11Device* dev, HWND h, const DXGI_SWAP_CHAIN_DESC1& d, const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs)
    {
        d11 = dev; hwnd = h; desc = d;
        if (fs) { fsDesc = *fs; hasFs = true; }
        if (desc.Width == 0 || desc.Height == 0) {
            RECT rc{}; GetClientRect(hwnd, &rc);
            if (!desc.Width) desc.Width = (UINT)std::max<LONG>(1, rc.right - rc.left);
            if (!desc.Height) desc.Height = (UINT)std::max<LONG>(1, rc.bottom - rc.top);
        }
        if (FAILED(d11.As(&d11_1)) || FAILED(d11.As(&d11_5))) { Fail("proxy: the D3D11 device has no ID3D11Device5 (shared fences need Windows 10+)"); return E_NOINTERFACE; }
        d11->GetImmediateContext(&ctx);
        if (FAILED(ctx.As(&ctx4))) { Fail("proxy: no ID3D11DeviceContext4"); return E_NOINTERFACE; }
        if (desc.SampleDesc.Count > 1) { Fail("proxy: MSAA back buffer (%u samples) is not supported", desc.SampleDesc.Count); return E_INVALIDARG; }
        HRESULT hr = CreateDevice12();
        if (FAILED(hr)) return hr;
        hr = CreateAmdSwapChain(factory);
        if (FAILED(hr)) return hr;
        hr = CreateBackBuffer();
        if (FAILED(hr)) return hr;
        if (g.opts.load() & RFG_OPT_ANTILAG2) TryAntiLag();
        StartWarmup();
        Log("proxy: ready: %ux%u fmt %d, our D3D12 queue presents through AMD's FG swap chain", desc.Width, desc.Height, (int)desc.Format);
        return S_OK;
    }

    HRESULT CreateDevice12()
    {
        ComPtr<IDXGIDevice> dxgiDev; ComPtr<IDXGIAdapter> ad;
        if (FAILED(d11.As(&dxgiDev)) || FAILED(dxgiDev->GetAdapter(&ad))) { Fail("proxy: no adapter behind the D3D11 device"); return E_FAIL; }
        DXGI_ADAPTER_DESC ad1 = {}; ad->GetDesc(&ad1);
        if (ad1.VendorId != 0x1002) { Fail("proxy: not an AMD GPU (vendor 0x%04x): FSR Frame Generation 4 needs a Radeon RX 9000", ad1.VendorId); return E_FAIL; }
        ComPtr<IDXGIAdapter1> byLuid;
        HMODULE dxgi = GetModuleHandleW(L"dxgi.dll");
        PFN_CF2 cf2 = dxgi ? (PFN_CF2)(void*)GetProcAddress(dxgi, "CreateDXGIFactory2") : nullptr;
        ComPtr<IDXGIFactory4> f4;
        if (cf2 && SUCCEEDED(cf2(0, IID_PPV_ARGS(&f4)))) f4->EnumAdapterByLuid(ad1.AdapterLuid, IID_PPV_ARGS(&byLuid));
        IUnknown* target = byLuid ? (IUnknown*)byLuid.Get() : (IUnknown*)ad.Get();
        HMODULE d3d12 = LoadLibraryW(L"d3d12.dll");
        if (!d3d12) { Fail("proxy: d3d12.dll not found"); return E_FAIL; }
        bool agility = false;
        if (!(g.installFlags & RFG_INSTALL_NO_AGILITY) && !g.agilityDir.empty()) {
            auto getIf = (PFN_D3D12GetInterface)(void*)GetProcAddress(d3d12, "D3D12GetInterface");
            ComPtr<ID3D12SDKConfiguration1> cfg; ComPtr<ID3D12DeviceFactory> fac;
            std::string dir = U8(g.agilityDir.c_str());
            if (!dir.empty() && dir.back() != '\\') dir += '\\';
            HRESULT hr = getIf ? getIf(CLSID_D3D12SDKConfiguration, IID_PPV_ARGS(&cfg)) : E_NOINTERFACE;
            if (SUCCEEDED(hr)) hr = cfg->CreateDeviceFactory(616, dir.c_str(), IID_PPV_ARGS(&fac));
            if (SUCCEEDED(hr)) DebugSetup(fac.Get(), dir);   // opt-in DRED / debug layer (install flags), this factory only
            if (SUCCEEDED(hr)) hr = fac->CreateDevice(target, D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&d12));
            if (FAILED(hr) && debugLayer) {          // the layer DLL refused: try once more without it
                Log("D3D12 debug layer: CreateDevice with the layer failed 0x%08lx: without it", (unsigned long)hr); debugLayer = false; fac.Reset();
                hr = cfg->CreateDeviceFactory(616, dir.c_str(), IID_PPV_ARGS(&fac));
                if (SUCCEEDED(hr)) hr = fac->CreateDevice(target, D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&d12));
            }
            if (SUCCEEDED(hr)) agility = true;
            else Log("proxy: Agility 616 device from \"%s\" failed 0x%08lx: OS D3D12 runtime instead", dir.c_str(), (unsigned long)hr);
        }
        if (!d12) {
            typedef HRESULT(WINAPI * PFN_Create)(IUnknown*, D3D_FEATURE_LEVEL, REFIID, void**);
            auto create = (PFN_Create)(void*)GetProcAddress(d3d12, "D3D12CreateDevice");
            HRESULT hr = create ? create(target, D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&d12)) : E_FAIL;
            if (FAILED(hr)) { Fail("proxy: D3D12CreateDevice failed 0x%08lx", (unsigned long)hr); return hr; }
        }
        if (debugLayer) {   // every debug-layer message goes to our log
            ComPtr<ID3D12InfoQueue1> iq; DWORD cookie = 0;
            HRESULT ih = d12.As(&iq);
            if (SUCCEEDED(ih)) ih = iq->RegisterMessageCallback(OnD3D12Message, D3D12_MESSAGE_CALLBACK_FLAG_NONE, nullptr, &cookie);
            if (SUCCEEDED(ih)) { infoQ = iq; Log("D3D12 debug layer: messages go to this log (per id: first 8, then every 200th)"); }
            else Log("D3D12 debug layer: no ID3D12InfoQueue1 callback (0x%08lx)", (unsigned long)ih);
        }
        LUID l = d12->GetAdapterLuid();
        if (l.LowPart != ad1.AdapterLuid.LowPart || l.HighPart != ad1.AdapterLuid.HighPart) { Fail("proxy: D3D12 device on another adapter"); return E_FAIL; }
        D3D12_FEATURE_DATA_SHADER_MODEL sm = {D3D_SHADER_MODEL_6_6};
        if (FAILED(d12->CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, &sm, sizeof(sm)))) sm.HighestShaderModel = (D3D_SHADER_MODEL)0;
        { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.agility = agility ? 1 : 0; }
        char name[128]; WideCharToMultiByte(CP_UTF8, 0, ad1.Description, -1, name, sizeof(name), nullptr, nullptr);
        Log("proxy: D3D12 device (%s) on \"%s\" (LUID %08lx:%08lx), shader model %d.%d", agility ? "Agility 616" : "OS runtime", name,
            (unsigned long)l.HighPart, (unsigned long)l.LowPart, (int)sm.HighestShaderModel >> 4, (int)sm.HighestShaderModel & 15);
        D3D12_COMMAND_QUEUE_DESC qd = {}; qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
        HRESULT hr = d12->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue));
        if (SUCCEEDED(hr)) queue->SetName(L"RedstoneFG game queue");
        if (SUCCEEDED(hr)) hr = d12->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&fence));
        if (SUCCEEDED(hr)) hr = d12->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&fenceIn));
        HANDLE fh = nullptr;
        if (SUCCEEDED(hr)) hr = d12->CreateSharedHandle(fence.Get(), nullptr, GENERIC_ALL, nullptr, &fh);
        if (SUCCEEDED(hr)) { hr = d11_5->OpenSharedFence(fh, IID_PPV_ARGS(&fence11)); CloseHandle(fh); fh = nullptr; }
        if (SUCCEEDED(hr)) hr = d12->CreateSharedHandle(fenceIn.Get(), nullptr, GENERIC_ALL, nullptr, &fh);
        if (SUCCEEDED(hr)) { hr = d11_5->OpenSharedFence(fh, IID_PPV_ARGS(&fenceIn11)); CloseHandle(fh); }
        for (int i = 0; SUCCEEDED(hr) && i < 3; ++i) hr = d12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&alloc[i]));
        if (SUCCEEDED(hr)) hr = d12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, alloc[0].Get(), nullptr, IID_PPV_ARGS(&list));
        if (SUCCEEDED(hr)) { list->SetName(L"RedstoneFG present list"); hr = list->Close(); }
        if (FAILED(hr)) { Fail("proxy: D3D12 queue / shared fence / command list failed 0x%08lx", (unsigned long)hr); return hr; }
        fenceEvt = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        D3D12_QUERY_HEAP_DESC qh = {}; qh.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qh.Count = 64;
        D3D12_HEAP_PROPERTIES rp = {}; rp.Type = D3D12_HEAP_TYPE_READBACK;
        D3D12_RESOURCE_DESC rbd = {}; rbd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; rbd.Width = 64 * 8; rbd.Height = 1; rbd.DepthOrArraySize = 1;
        rbd.MipLevels = 1; rbd.SampleDesc.Count = 1; rbd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        if (FAILED(d12->CreateQueryHeap(&qh, IID_PPV_ARGS(&tsHeap))) ||
            FAILED(d12->CreateCommittedResource(&rp, D3D12_HEAP_FLAG_NONE, &rbd, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&tsRb))) ||
            FAILED(queue->GetTimestampFrequency(&tsFreq))) { tsHeap.Reset(); tsRb.Reset(); tsFreq = 0; }
        return S_OK;
    }

    HRESULT CreateAmdSwapChain(IDXGIFactory2* factory)
    {
        scDesc1 = desc;
        scDesc1.Format = NoSrgb(desc.Format);
        scDesc1.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        scDesc1.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;       // D3D12 requires a flip model
        if (scDesc1.BufferCount < 2) scDesc1.BufferCount = 2;
        if (scDesc1.BufferCount > 3) scDesc1.BufferCount = 3;
        scDesc1.Scaling = DXGI_SCALING_STRETCH;
        scDesc1.SampleDesc.Count = 1; scDesc1.SampleDesc.Quality = 0;
        // tearing: keep whatever the game asked for, and ask for it if the system supports it (AMD's pacing uses it with vsync off)
        ComPtr<IDXGIFactory5> f5; BOOL tearing = FALSE;
        if (SUCCEEDED(factory->QueryInterface(IID_PPV_ARGS(&f5)))) f5->CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING, &tearing, sizeof(tearing));
        if (tearing) scDesc1.Flags |= DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING;
        if (hasFs) scFs = fsDesc; else { scFs = {}; scFs.Windowed = TRUE; }
        scVer = {}; scVer.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATIONSWAPCHAIN_VERSION_DX12;
        scVer.version = FFX_FRAMEGENERATION_SWAPCHAIN_DX12_VERSION;
        scDesc = {}; scDesc.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATIONSWAPCHAIN_FOR_HWND_DX12;
        scDesc.header.pNext = &scVer.header;
        IDXGISwapChain4* out = nullptr;
        scDesc.swapchain = &out; scDesc.hwnd = hwnd; scDesc.desc = &scDesc1; scDesc.fullscreenDesc = &scFs;
        scDesc.dxgiFactory = factory; scDesc.gameQueue = queue.Get();
        ffxReturnCode_t r = g.ffx.CreateContext(&scCtx, &scDesc.header, nullptr);
        if (r != FFX_API_RETURN_OK || !out) {
            Fail("proxy: AMD FG swap chain creation failed: %u %s (hwnd %p, %ux%u)", (unsigned)r, FfxCode(r), (void*)hwnd, scDesc1.Width, scDesc1.Height);
            scCtx = nullptr; return E_FAIL;
        }
        sc.Attach(out);
        ffxQueryGetProviderVersion pv{}; pv.header.type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
        g.ffx.Query(&scCtx, &pv.header);
        Log("proxy: AMD swap chain: provider \"%s\" (id 0x%llx), %u buffers, flags 0x%x, tearing %s", pv.versionName ? pv.versionName : "?",
            (unsigned long long)pv.versionId, scDesc1.BufferCount, scDesc1.Flags, tearing ? "yes" : "no");
        return S_OK;
    }

    // A D3D12 texture that the game's D3D11 device opens: one documented path, no retries.
    // Committed, DEFAULT heap + D3D12_HEAP_FLAG_SHARED, RENDER_TARGET | SIMULTANEOUS_ACCESS, state COMMON, an NT handle opened by
    // OpenSharedResource1 and closed right away. Fails with the failing HRESULT (Fail names the step); a removed device goes to
    // CheckRemoved.
    HRESULT InteropTextureCreate(InteropTexture& t, UINT w, UINT h, DXGI_FORMAT fmt, const char* what)
    {
        t.Reset();
        const char* step = "format";
        HRESULT hr = S_OK;
        ComPtr<ID3D12Resource> r12;
        ComPtr<ID3D11Texture2D> t11;
        D3D12_RESOURCE_DESC rd = {};
        rd.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; rd.Width = w; rd.Height = h; rd.DepthOrArraySize = 1; rd.MipLevels = 1;
        rd.Format = fmt; rd.SampleDesc.Count = 1; rd.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
        rd.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS;
        do {
            if (!d12 || !d11_1 || !w || !h) { step = "create"; hr = E_INVALIDARG; break; }
            // 1. the group's numeric member must be a render target (a TYPELESS format may then carry ALLOW_RENDER_TARGET)
            D3D12_FEATURE_DATA_FORMAT_SUPPORT fs = {};
            fs.Format = ConcreteFormat(fmt);
            hr = d12->CheckFeatureSupport(D3D12_FEATURE_FORMAT_SUPPORT, &fs, sizeof(fs));
            if (SUCCEEDED(hr) && !(fs.Support1 & D3D12_FORMAT_SUPPORT1_RENDER_TARGET)) hr = DXGI_ERROR_UNSUPPORTED;
            if (FAILED(hr)) break;
            // 2. create
            step = "create";
            D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
            hr = d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_SHARED, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r12));
            if (FAILED(hr)) break;
            char name[96];
            snprintf(name, sizeof(name), "RedstoneFG %s", what);
            wchar_t wname[96];
            if (MultiByteToWideChar(CP_UTF8, 0, name, -1, wname, 96) > 0) { wname[95] = 0; r12->SetName(wname); }
            // 3. NT handle, 4. open in D3D11 (the opened texture keeps its own reference: the handle is closed either way)
            step = "handle";
            HANDLE sh = nullptr;
            hr = d12->CreateSharedHandle(r12.Get(), nullptr, GENERIC_ALL, nullptr, &sh);
            if (SUCCEEDED(hr) && !sh) hr = E_HANDLE;
            if (FAILED(hr)) break;
            step = "open";
            hr = d11_1->OpenSharedResource1(sh, IID_PPV_ARGS(&t11));
            CloseHandle(sh);
            if (SUCCEEDED(hr) && !t11) hr = E_NOINTERFACE;
        } while (false);
        if (FAILED(hr)) {
            Fail("proxy: cross-API texture %s %ux%u fmt %d: %s failed 0x%08lx", what, w, h, (int)fmt, step, (unsigned long)hr);
            if (hr == DXGI_ERROR_DEVICE_REMOVED || hr == DXGI_ERROR_DEVICE_RESET || hr == DXGI_ERROR_DEVICE_HUNG) CheckRemoved("creating a texture");
            return hr;
        }
        const D3D12_RESOURCE_ALLOCATION_INFO ai = d12->GetResourceAllocationInfo(0, 1, &rd);
        t.r12 = r12; t.t11 = t11; t.w = w; t.h = h; t.fmt = fmt;
        Log("proxy: cross-API texture %s %ux%u fmt %d: %.1f MB", what, w, h, (int)fmt,
            ai.SizeInBytes == UINT64_MAX ? 0.0 : (double)ai.SizeInBytes / 1048576.0);
        return S_OK;
    }
    HRESULT EnsurePriv(PrivTex& t, UINT w, UINT h, DXGI_FORMAT fmt, const wchar_t* name = L"RedstoneFG private")
    {
        if (t.r && t.w == w && t.h == h && t.fmt == fmt) return S_OK;
        t.Reset();
        D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_DEFAULT;
        D3D12_RESOURCE_DESC rd = {};
        rd.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; rd.Width = w; rd.Height = h; rd.DepthOrArraySize = 1; rd.MipLevels = 1;
        rd.Format = fmt; rd.SampleDesc.Count = 1;
        HRESULT hr = d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &rd, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&t.r));
        if (FAILED(hr)) { Fail("proxy: private texture %ux%u fmt %d failed 0x%08lx", w, h, (int)fmt, (unsigned long)hr); return hr; }
        t.r->SetName(name);
        t.w = w; t.h = h; t.fmt = fmt; t.state = D3D12_RESOURCE_STATE_COPY_DEST;
        return S_OK;
    }

    HRESULT CreateBackBuffer()
    {
        DXGI_FORMAT f = NoSrgb(desc.Format);
        if (g.installFlags & RFG_INSTALL_TYPELESS_BB) f = Typeless(f);
        HRESULT hr = InteropTextureCreate(bb, desc.Width, desc.Height, f, "back buffer");
        if (SUCCEEDED(hr)) Log("proxy: shared back buffer %ux%u fmt %d", desc.Width, desc.Height, (int)f);
        return hr;
    }

    void TryAntiLag()
    {
        if (al2State != -1) return;
        HRESULT hr = al2::Initialize(&al2, d12.Get());
        al2State = hr == S_OK ? 1 : 0;
        Log("Anti-Lag 2 (DX12, our device): %s (0x%08lx)", al2State ? "available" : "not available", (unsigned long)hr);
        std::lock_guard<std::mutex> lk(g.statsMx); g.stats.antiLag2 = al2State;
    }

    // ------------------------------------------------------------------ diagnostics
    void DebugSetup(ID3D12DeviceFactory* fac, const std::string& dir)
    {
        if (g.installFlags & RFG_INSTALL_DRED) {
            ComPtr<ID3D12DeviceRemovedExtendedDataSettings> ds;
            if (SUCCEEDED(fac->GetConfigurationInterface(CLSID_D3D12DeviceRemovedExtendedData, IID_PPV_ARGS(&ds)))) {
                ds->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
                ds->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
                ComPtr<ID3D12DeviceRemovedExtendedDataSettings1> ds1;
                const bool contexts = SUCCEEDED(ds.As(&ds1)) && ds1;
                if (contexts) ds1->SetBreadcrumbContextEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
                dred = true;
                Log("DRED: breadcrumbs + page faults on, breadcrumb contexts %s (our device factory only)", contexts ? "on" : "not offered by this runtime");
            } else Log("DRED: the device factory has no DRED settings interface");
        }
        if (g.installFlags & RFG_INSTALL_D3D12_DEBUG) {
            std::string path = dir + "D3D12SDKLayers.dll";
            DWORD a = GetFileAttributesA(path.c_str());
            ComPtr<ID3D12Debug> dbg;
            if (a == INVALID_FILE_ATTRIBUTES) Log("D3D12 debug layer requested, but %s is missing: without it", path.c_str());
            else if (HRESULT dh = fac->GetConfigurationInterface(CLSID_D3D12Debug, IID_PPV_ARGS(&dbg)); FAILED(dh) || !dbg)
                Log("D3D12 debug layer: no debug interface on the factory (0x%08lx)", (unsigned long)dh);
            else { dbg->EnableDebugLayer(); debugLayer = true; Log("D3D12 debug layer: on (our device factory only)"); }
        }
    }
    // What the runtime recorded about the removal of our device; called once, by CheckRemoved.
    void LossReport() { DeviceLossReport(d12.Get(), "RedstoneFG device"); }
    // Once per Present: a removed D3D12 device is reported once (with DRED) and then everything on it is skipped; AMD's DLL
    // crashes with an access violation when it is called on a removed device.
    bool CheckRemoved(const char* where)
    {
        if (removed) return true;
        HRESULT r = d12 ? d12->GetDeviceRemovedReason() : S_OK;
        if (r == S_OK) return false;
        removed = true; removedHr = r; g.fgEnabled = 0;
        // D3D11 may be queued to wait for our (now dead) queue's fence: satisfy every such wait from the D3D11 side, or the game's
        // D3D11 queue stalls for a long time
        if (ctx4 && fence11) { ctx4->Signal(fence11.Get(), UINT64_MAX - 1); ctx->Flush(); }
        Fail("proxy: our D3D12 device was removed (reason 0x%08lx), seen %s at present %llu, frame id %llu, options 0x%x, FG context flags 0x%x: "
             "frame generation stops; restart the game", (unsigned long)r, where, (unsigned long long)presents, (unsigned long long)frameId, g.opts.load(), fgCtxFlags);
        LossReport();
        return true;
    }

    // ------------------------------------------------------------------ GPU sync helpers
    UINT64 SignalQueue() { UINT64 v = ++fenceVal; queue->Signal(fence.Get(), v); return v; }
    void WaitCpu(UINT64 v, DWORD ms = 5000)
    {
        if (fence->GetCompletedValue() >= v) return;
        fence->SetEventOnCompletion(v, fenceEvt);
        WaitForSingleObject(fenceEvt, ms);
    }
    void QuiesceGpu()
    {
        if (!queue || !fence || !fenceIn || !fenceIn11 || !ctx4) return;
        UINT64 v = ++inVal;                      // D3D11 done -> our queue waits -> our queue done -> CPU waits
        ctx4->Signal(fenceIn11.Get(), v); ctx->Flush();
        queue->Wait(fenceIn.Get(), v);
        WaitCpu(SignalQueue());
    }
    ID3D12GraphicsCommandList* BeginList()
    {
        allocIdx = (allocIdx + 1) % 3;
        WaitCpu(allocatorDone[allocIdx]);
        alloc[allocIdx]->Reset();
        list->Reset(alloc[allocIdx].Get(), nullptr);
        return list.Get();
    }

    // ------------------------------------------------------------------ FG context
    uint32_t WantFlags(uint32_t pflags) const
    {
        uint32_t want = 0;
        if (pflags & RFG_F_DEPTH_INVERTED) want |= FFX_FRAMEGENERATION_ENABLE_DEPTH_INVERTED;
        if (pflags & RFG_F_DEPTH_INFINITE) want |= FFX_FRAMEGENERATION_ENABLE_DEPTH_INFINITE;
        if (g.opts.load() & RFG_OPT_ASYNC) want |= FFX_FRAMEGENERATION_ENABLE_ASYNC_WORKLOAD_SUPPORT;
        if (g.installFlags & RFG_INSTALL_DEBUG_CHECKING) want |= FFX_FRAMEGENERATION_ENABLE_DEBUG_CHECKING;
        return want;
    }
    FgHold* CreateFgHold(uint32_t want, UINT w, UINT h)   // thread-safe: touches only its own FgHold + the device
    {
        FgHold* x = new FgHold();
        x->v.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION_VERSION; x->v.version = FFX_FRAMEGENERATION_VERSION;
        x->b.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_BACKEND_DX12; x->b.device = d12.Get(); x->b.header.pNext = &x->v.header;
        x->d.header.type = FFX_API_CREATE_CONTEXT_DESC_TYPE_FRAMEGENERATION; x->d.header.pNext = &x->b.header;
        x->d.flags = want; x->d.displaySize = {w, h}; x->d.maxRenderSize = {w, h};
        x->d.backBufferFormat = ffxApiGetSurfaceFormatDX12(NoSrgb(desc.Format));
        x->flags = want; x->w = w; x->h = h;
        double t0 = ClockMs();
        x->r = g.ffx.CreateContext(&x->ctx, &x->d.header, nullptr);
        x->ms = ClockMs() - t0;
        if (x->r != FFX_API_RETURN_OK) x->ctx = nullptr;
        return x;
    }
    void StartWarmup()
    {
        uint32_t pf = RFG_F_DEPTH_INVERTED | ((g.installFlags & RFG_INSTALL_HINT_DEPTH_INFINITE) ? RFG_F_DEPTH_INFINITE : 0);
        uint32_t want = WantFlags(pf); UINT w = desc.Width, h = desc.Height;
        warmState = 1;
        warm = std::thread([this, want, w, h]() {
            FgHold* x = CreateFgHold(want, w, h);
            Log("FG: background context creation took %.0f ms (%u %s, flags 0x%x, %ux%u)", x->ms, (unsigned)x->r, FfxCode(x->r), want, w, h);
            warmHold = x;
            warmState = 2;
        });
    }
    void JoinWarmup(bool adopt)   // under mx
    {
        if (warm.joinable()) warm.join();
        if (warmState != 2 || !warmHold) return;
        FgHold* x = warmHold; warmHold = nullptr; warmState = 0;
        if (adopt && !fg && x->ctx && x->w == desc.Width && x->h == desc.Height) { AdoptFg(x); return; }
        if (x->ctx) g.ffx.DestroyContext(&x->ctx, nullptr);
        delete x;
    }
    void AdoptFg(FgHold* x)
    {
        fg = x; fgCtx = x->ctx; fgCtxFlags = x->flags; fgW = x->w; fgH = x->h; fgCreateFailed = false;
        ffxQueryGetProviderVersion pv{}; pv.header.type = FFX_API_QUERY_DESC_TYPE_GET_PROVIDER_VERSION;
        g.ffx.Query(&fgCtx, &pv.header);
        FfxApiEffectMemoryUsage mem{}; ffxQueryDescFrameGenerationGetGPUMemoryUsage mq{};
        mq.header.type = FFX_API_QUERY_DESC_TYPE_FRAMEGENERATION_GPU_MEMORY_USAGE; mq.gpuMemoryUsageFrameGeneration = &mem;
        g.ffx.Query(&fgCtx, &mq.header);
        Log("FG: context in use: provider \"%s\" (id 0x%llx), %ux%u, flags 0x%x, VRAM %.0f MB (created in %.0f ms)", pv.versionName ? pv.versionName : "?",
            (unsigned long long)pv.versionId, fgW, fgH, fgCtxFlags, (double)mem.totalUsageInBytes / 1048576.0, x->ms);
        if (g.installFlags & RFG_INSTALL_DEBUG_CHECKING) {
            ffxConfigureDescGlobalDebug dbg{}; dbg.header.type = FFX_API_CONFIGURE_DESC_TYPE_GLOBALDEBUG;
            dbg.fpMessage = FfxMessage; dbg.debugLevel = FFX_API_CONFIGURE_GLOBALDEBUG_LEVEL_WARNINGS;
            g.ffx.Configure(&fgCtx, &dbg.header);
        }
        frameId += 10;   // a jump in frameID resets the FG history
    }
    void DestroyFg()
    {
        if (!fgCtx) return;
        if (removed) { fgCtx = nullptr; fg = nullptr; lastFgOn = false; Log("FG: context abandoned (device removed)"); return; }   // AMD's DLL crashes on a removed device
        ffxConfigureDescFrameGeneration c{}; c.header.type = FFX_API_CONFIGURE_DESC_TYPE_FRAMEGENERATION;
        c.swapChain = sc.Get(); c.frameGenerationEnabled = false; c.frameID = frameId;
        g.ffx.Configure(&fgCtx, &c.header);     // waits for AMD's swap chain to finish work on FG resources
        g.ffx.DestroyContext(&fgCtx, nullptr);
        fgCtx = nullptr; lastFgOn = false;
        delete fg; fg = nullptr;
        Log("FG: context destroyed");
    }
    bool EnsureFg(uint32_t pflags)
    {
        uint32_t want = WantFlags(pflags);
        if (fgCtx && fgCtxFlags == want && fgW == desc.Width && fgH == desc.Height) return true;
        if (warmState == 1) return false;              // still loading in the background: this frame without generation
        if (warmState == 2) {
            JoinWarmup(true);
            if (fgCtx && fgCtxFlags == want && fgW == desc.Width && fgH == desc.Height) return true;
        }
        if (fgCreateFailed && fgCtxFlags == want && fgW == desc.Width && fgH == desc.Height) return false;
        DestroyFg();
        FgHold* x = CreateFgHold(want, desc.Width, desc.Height);
        fgCtxFlags = want; fgW = desc.Width; fgH = desc.Height;
        if (!x->ctx) {
            fgCreateFailed = true;
            Fail("FG: context creation failed: %u %s (%ux%u, flags 0x%x)", (unsigned)x->r, FfxCode(x->r), desc.Width, desc.Height, want);
            delete x;
            return false;
        }
        AdoptFg(x);
        return true;
    }

    // frame generation callback: AMD's swap chain calls it inside Present (game thread)
    static ffxReturnCode_t FgCallback(ffxDispatchDescFrameGeneration* p, void* user)
    {
        Proxy* self = (Proxy*)user;
        ffxReturnCode_t r = g.ffx.Dispatch(&self->fgCtx, &p->header);
        { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.generated++; }
        std::lock_guard<std::mutex> lk(self->capMx);
        if (self->capArmed && self->presents == self->capIndex && r == FFX_API_RETURN_OK) {
            auto* l = (ID3D12GraphicsCommandList*)p->commandList;
            self->RecordReadback(l, (ID3D12Resource*)p->outputs[0].resource, FfxToD3D12State(p->outputs[0].state), self->rbGen.Get());
            self->RecordReadback(l, (ID3D12Resource*)p->presentColor.resource, FfxToD3D12State(p->presentColor.state), self->rbReal.Get());
            self->capRecorded = true;
        }
        return r;
    }
    // present callback (optional, RFG_OPT_PRESENT_CALLBACK): plain copy of the frame into the real swap chain buffer + timing
    static ffxReturnCode_t PresentCallback(ffxCallbackDescFrameGenerationPresent* p, void* user)
    {
        Proxy* self = (Proxy*)user;
        auto* l = (ID3D12GraphicsCommandList*)p->commandList;
        auto* src = (ID3D12Resource*)p->currentBackBuffer.resource;
        auto* dst = (ID3D12Resource*)p->outputSwapChainBuffer.resource;
        D3D12_RESOURCE_STATES ss = FfxToD3D12State(p->currentBackBuffer.state), ds = FfxToD3D12State(p->outputSwapChainBuffer.state);
        Barrier(l, src, ss, D3D12_RESOURCE_STATE_COPY_SOURCE);
        Barrier(l, dst, ds, D3D12_RESOURCE_STATE_COPY_DEST);
        l->CopyResource(dst, src);
        Barrier(l, src, D3D12_RESOURCE_STATE_COPY_SOURCE, ss);
        Barrier(l, dst, D3D12_RESOURCE_STATE_COPY_DEST, ds);
        int64_t now = Qpc();
        {
            std::lock_guard<std::mutex> lk(self->stampMx);
            int32_t latUs = 0;
            if (!p->isGeneratedFrame) {
                int64_t in = self->inputQpcByFrame[p->frameID % 64];
                if (in) { double ms = QpcToMs(now - in); latUs = (int32_t)(ms * 1000.0); std::lock_guard<std::mutex> lk2(g.statsMx); g.stats.lastLatencyMs = ms; }
            }
            if (self->stamps.size() < 100000) self->stamps.push_back({now, p->frameID, p->isGeneratedFrame ? 1 : 0, latUs});
        }
        std::lock_guard<std::mutex> lk(g.statsMx);
        if (p->isGeneratedFrame) g.stats.cbGenerated++; else g.stats.cbReal++;
        return FFX_API_RETURN_OK;
    }

    void RecordReadback(ID3D12GraphicsCommandList* l, ID3D12Resource* src, D3D12_RESOURCE_STATES st, ID3D12Resource* rb)
    {
        if (!src || !rb) return;
        D3D12_TEXTURE_COPY_LOCATION s = {}; s.pResource = src; s.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        D3D12_TEXTURE_COPY_LOCATION d = {}; d.pResource = rb; d.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT; d.PlacedFootprint = capFp;
        D3D12_RESOURCE_DESC sd = src->GetDesc();
        d.PlacedFootprint.Footprint.Format = sd.Format;
        Barrier(l, src, st, D3D12_RESOURCE_STATE_COPY_SOURCE);
        l->CopyTextureRegion(&d, 0, 0, 0, &s, nullptr);
        Barrier(l, src, D3D12_RESOURCE_STATE_COPY_SOURCE, st);
    }

    // ------------------------------------------------------------------ inputs
    HRESULT EnsureInputs(UINT rw, UINT rh)
    {
        HRESULT hr = S_OK;
        if (sDepth.w != rw || sDepth.h != rh) {
            QuiesceGpu();
            hr = InteropTextureCreate(sDepth, rw, rh, DXGI_FORMAT_R32_FLOAT, "depth");
            if (SUCCEEDED(hr)) hr = InteropTextureCreate(sMotion, rw, rh, DXGI_FORMAT_R16G16_FLOAT, "motion");
            if (SUCCEEDED(hr)) Log("inputs: shared depth R32F + motion RG16F at %ux%u", rw, rh);
        }
        if (SUCCEEDED(hr) && (sHudless.w != desc.Width || sHudless.h != desc.Height)) {
            QuiesceGpu();
            hr = InteropTextureCreate(sHudless, desc.Width, desc.Height, NoSrgb(desc.Format), "HUD-less");
            if (SUCCEEDED(hr)) hr = InteropTextureCreate(sUi, desc.Width, desc.Height, DXGI_FORMAT_R8G8B8A8_UNORM, "UI");
        }
        return hr;
    }

    int SubmitFrame(const RfgFrameParams* p)
    {
        if (!p || p->size < sizeof(RfgFrameParams)) return -1;
        uint32_t s = slotNext.fetch_add(1) & 7;
        slots[s] = *p;
        if (!slots[s].inputQpc) slots[s].inputQpc = Qpc();
        return (int)s;
    }

    void RenderEvent(int ev)
    {
        std::lock_guard<std::recursive_mutex> lk(mx);
        if (ev == RFG_EVENT_HUDLESS_CAPTURE) {
            if (sHudless.t11 && bb.t11) { ctx->CopyResource(sHudless.t11.Get(), bb.t11.Get()); hudlessCaptured = true; }
            return;
        }
        if (ev < 0 || ev > 7) return;
        RfgFrameParams p = slots[ev];
        if (!p.renderWidth || !p.renderHeight) return;
        if (FAILED(EnsureInputs(p.renderWidth, p.renderHeight))) return;
        if (p.depth) ctx->CopyResource(sDepth.t11.Get(), (ID3D11Resource*)p.depth);
        if (p.motionVectors) ctx->CopyResource(sMotion.t11.Get(), (ID3D11Resource*)p.motionVectors);
        pending = p; pendingValid = true;
    }

    void HarvestTimestamps()
    {
        if (!tsHeap || !tsFreq) return;
        if (++calAge > 120) { queue->GetClockCalibration(&calGpu, &calCpu); calAge = 0; }
        UINT64 done = fence->GetCompletedValue();
        LARGE_INTEGER qf; QueryPerformanceFrequency(&qf);
        void* m = nullptr; D3D12_RANGE rr = {0, 64 * 8};
        bool mapped = false;
        for (UINT i = 0; i < 64; ++i) {
            TsSlot& s = tsSlot[i];
            if (!s.valid || s.fence > done) continue;
            if (!mapped) { if (FAILED(tsRb->Map(0, &rr, &m))) return; mapped = true; }
            UINT64 ts = ((UINT64*)m)[i];
            double qpc = (double)calCpu + ((double)ts - (double)calGpu) * (double)qf.QuadPart / (double)tsFreq;
            double ms = (qpc - (double)s.input) * 1000.0 / (double)qf.QuadPart;
            s.valid = false;
            if (ms > 0 && ms < 2000) { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.readyLatencyMs = ms; g.stats.readySumMs += ms; g.stats.readyCount++; }
        }
        if (mapped) { D3D12_RANGE wr = {0, 0}; tsRb->Unmap(0, &wr); }
    }

    // ------------------------------------------------------------------ Present
    HRESULT DoPresent(UINT sync, UINT flags)
    {
        std::lock_guard<std::recursive_mutex> lk(mx);
        if (flags & DXGI_PRESENT_TEST) return removed ? S_OK : sc->Present(sync, flags);
        if (CheckRemoved("before present")) return S_OK;   // nothing more on a removed device (the game keeps running, nothing is shown)
        int64_t t0 = Qpc();
        ++presents;
        HarvestTimestamps();
        const uint32_t opts = g.opts.load();
        const uint32_t hud = opts & RFG_OPT_HUD_MASK;
        RfgFrameParams p = pending; bool have = pendingValid; pendingValid = false;
        bool hudlessOk = hudlessCaptured || (have && (p.flags & RFG_F_HUDLESS_VALID)); hudlessCaptured = false;
        bool fgOn = have && g.fgEnabled.load() && !(p.flags & RFG_F_NO_FG) && sDepth.r12;
        if (fgOn && !EnsureFg(p.flags)) fgOn = false;
        bool reset = !lastFgOn || g.resetReq.exchange(0) || (have && (p.flags & RFG_F_RESET));

        // 1. hand the frame from D3D11 to our queue
        UINT64 v = ++inVal;
        ctx4->Signal(fenceIn11.Get(), v);
        ctx->Flush();
        queue->Wait(fenceIn.Get(), v);

        ID3D12GraphicsCommandList* l = BeginList();
        ComPtr<ID3D12Resource> target;
        UINT idx = sc->GetCurrentBackBufferIndex();
        sc->GetBuffer(idx, IID_PPV_ARGS(&target));
        // AMD's application-facing back buffers are in PRESENT (= COMMON) between frames (its passthrough path assumes that)
        Barrier(l, target.Get(), D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST);
        l->CopyResource(target.Get(), bb.r12.Get());      // shared simultaneous-access source: implicit promotion from COMMON
        Barrier(l, target.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_PRESENT);

        FfxApiResource hudless{};
        if (fgOn) {
            EnsurePriv(pDepth, sDepth.w, sDepth.h, DXGI_FORMAT_R32_FLOAT, L"RedstoneFG depth");
            EnsurePriv(pMotion, sMotion.w, sMotion.h, DXGI_FORMAT_R16G16_FLOAT, L"RedstoneFG motion");
            PrivTex* copies[3] = {&pDepth, &pMotion, nullptr}; InteropTexture* srcs[3] = {&sDepth, &sMotion, nullptr};   // [2]: HUD-less
            int n = 2;
            PrivTex* hl = &pHudless[frameId & 1];
            if (hud == RFG_OPT_HUD_HUDLESS && hudlessOk) { EnsurePriv(*hl, sHudless.w, sHudless.h, sHudless.fmt, (frameId & 1) ? L"RedstoneFG HUD-less 1" : L"RedstoneFG HUD-less 0"); copies[n] = hl; srcs[n] = &sHudless; ++n; }
            for (int i = 0; i < n; ++i) {
                Barrier(l, copies[i]->r.Get(), copies[i]->state, D3D12_RESOURCE_STATE_COPY_DEST);
                l->CopyResource(copies[i]->r.Get(), srcs[i]->r12.Get());
                // NON_PIXEL_SHADER_RESOURCE only (= FFX COMPUTE_READ, as AMD's sample does). With async workloads AMD reads the
                // HUD-less texture on its compute queue; a state containing PIXEL_SHADER_RESOURCE is illegal in a compute-list barrier, so
                // the runtime would reject AMD's list and remove the device (removal reason DXGI_ERROR_INVALID_CALL on the first HUD-less frame).
                copies[i]->state = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
                Barrier(l, copies[i]->r.Get(), D3D12_RESOURCE_STATE_COPY_DEST, copies[i]->state);
            }
            if (n == 3) hudless = ffxApiGetResourceDX12(hl->r.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
        }
        if (hud == RFG_OPT_HUD_UITEX && sUi.r12) {
            EnsurePriv(pUi, sUi.w, sUi.h, sUi.fmt, L"RedstoneFG UI");
            Barrier(l, pUi.r.Get(), pUi.state, D3D12_RESOURCE_STATE_COPY_DEST);
            l->CopyResource(pUi.r.Get(), sUi.r12.Get());
            pUi.state = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;   // compute-legal state (see the HUD-less copy above)
            Barrier(l, pUi.r.Get(), D3D12_RESOURCE_STATE_COPY_DEST, pUi.state);
        }
        RegisterUi(hud == RFG_OPT_HUD_UITEX);

        // 2. FG configure (every frame, also with generation off) + prepare
        ++frameId;
        if (fgCtx) {
            ffxConfigureDescFrameGeneration c{}; c.header.type = FFX_API_CONFIGURE_DESC_TYPE_FRAMEGENERATION;
            c.swapChain = sc.Get();
            c.frameGenerationCallback = &Proxy::FgCallback; c.frameGenerationCallbackUserContext = this;
            const bool cb = (opts & RFG_OPT_PRESENT_CALLBACK) && hud != RFG_OPT_HUD_UITEX;
            c.presentCallback = cb ? &Proxy::PresentCallback : nullptr; c.presentCallbackUserContext = cb ? this : nullptr;
            c.frameGenerationEnabled = fgOn;
            c.allowAsyncWorkloads = (opts & RFG_OPT_ASYNC) && (fgCtxFlags & FFX_FRAMEGENERATION_ENABLE_ASYNC_WORKLOAD_SUPPORT);
            c.HUDLessColor = hudless;
            c.flags = ((opts & RFG_OPT_DEBUG_TEAR_LINES) ? FFX_FRAMEGENERATION_FLAG_DRAW_DEBUG_TEAR_LINES : 0) |
                      ((opts & RFG_OPT_DEBUG_RESET) ? FFX_FRAMEGENERATION_FLAG_DRAW_DEBUG_RESET_INDICATORS : 0) |
                      ((opts & RFG_OPT_DEBUG_PACING) ? FFX_FRAMEGENERATION_FLAG_DRAW_DEBUG_PACING_LINES : 0);
            c.onlyPresentGenerated = false;
            c.generationRect = {0, 0, (int)desc.Width, (int)desc.Height};
            c.frameID = frameId;
            ffxReturnCode_t r = g.ffx.Configure(&fgCtx, &c.header);
            if (r != FFX_API_RETURN_OK) { Log("FG: configure failed %u %s: generation off this frame", (unsigned)r, FfxCode(r)); fgOn = false; }
            if (fgOn) {
                ffxDispatchDescFrameGenerationPrepareV2 d{}; d.header.type = FFX_API_DISPATCH_DESC_TYPE_FRAMEGENERATION_PREPARE_V2;
                d.frameID = frameId; d.flags = c.flags; d.commandList = l;
                // RfgFrameParams carries AMD's PrepareV2 names: the fields map one to one (reserved0 is not read).
                d.renderSize = {p.renderWidth, p.renderHeight};
                d.jitterOffset = {p.jitterOffsetX, p.jitterOffsetY};
                d.motionVectorScale = {p.motionVectorScaleX, p.motionVectorScaleY};
                d.frameTimeDelta = p.frameTimeDelta; d.reset = reset;
                d.cameraNear = p.cameraNear; d.cameraFar = p.cameraFar; d.cameraFovAngleVertical = p.cameraFovAngleVertical;
                d.viewSpaceToMetersFactor = p.viewSpaceToMetersFactor > 0 ? p.viewSpaceToMetersFactor : 1.0f;
                d.depth = ffxApiGetResourceDX12(pDepth.r.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
                d.motionVectors = ffxApiGetResourceDX12(pMotion.r.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
                memcpy(d.cameraPosition, p.cameraPosition, 12); memcpy(d.cameraUp, p.cameraUp, 12);
                memcpy(d.cameraRight, p.cameraRight, 12); memcpy(d.cameraForward, p.cameraForward, 12);
                r = g.ffx.Dispatch(&fgCtx, &d.header);
                if (r != FFX_API_RETURN_OK) Log("FG: prepare failed %u %s", (unsigned)r, FfxCode(r));
                if (reset) { std::lock_guard<std::mutex> lk2(g.statsMx); g.stats.resets++; }
            }
        }
        { std::lock_guard<std::mutex> lk2(stampMx); inputQpcByFrame[frameId % 64] = have ? p.inputQpc : 0; }

        // capture arming (test): readback buffers sized to the display
        { std::lock_guard<std::mutex> lk2(capMx); if (capArmed && presents == capIndex) EnsureReadback(); }

        UINT tsi = 64;
        if (tsHeap && have && p.inputQpc) {
            tsi = tsNext++ & 63;
            if (tsSlot[tsi].valid) tsi = 64;   // ring full (GPU far behind): skip this sample
            else { l->EndQuery(tsHeap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, tsi); l->ResolveQueryData(tsHeap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, tsi, 1, tsRb.Get(), tsi * 8); }
        }
        list->Close();
        ID3D12CommandList* lists[] = {list.Get()};
        queue->ExecuteCommandLists(1, lists);
        allocatorDone[allocIdx] = SignalQueue();
        if (tsi < 64) { tsSlot[tsi].fence = allocatorDone[allocIdx]; tsSlot[tsi].input = p.inputQpc; tsSlot[tsi].valid = true; }
        ctx4->Wait(fence11.Get(), allocatorDone[allocIdx]);   // D3D11 may touch the shared back buffer again after our copy

        // 3. Anti-Lag 2 bookkeeping, then AMD's Present
        if (al2State == 1) {
            bool on = (opts & RFG_OPT_ANTILAG2) != 0;
            if (on) al2::MarkEndOfFrameRendering(&al2);
            Al2Data data{&al2, on};
            sc->SetPrivateData(IID_IFfxAntiLag2Data, sizeof(data), &data);
        }
        double ours = QpcToMs(Qpc() - t0);
        copyMsAvg = copyMsAvg * 0.95 + ours * 0.05;
        HRESULT hr = sc->Present(sync, flags);
        lastFgOn = fgOn;
        if (FAILED(hr)) { static int n = 0; if (n++ < 5) Log("proxy: AMD Present returned 0x%08lx", (unsigned long)hr); }
        CheckRemoved("after present");
        {
            std::lock_guard<std::mutex> lk2(capMx);
            if (capArmed && presents == capIndex) { capFence = SignalQueue(); capArmed = false; }
        }
        std::lock_guard<std::mutex> lk2(g.statsMx);
        g.stats.presents = presents; if (fgOn) g.stats.fgFrames++;
        g.stats.displayWidth = desc.Width; g.stats.displayHeight = desc.Height;
        g.stats.renderWidth = have ? p.renderWidth : g.stats.renderWidth; g.stats.renderHeight = have ? p.renderHeight : g.stats.renderHeight;
        g.stats.avgCopyMs = copyMsAvg;
        g.stats.status = fgOn ? RFG_STATUS_FG_RUNNING : RFG_STATUS_ACTIVE;
        return hr;
    }

    void RegisterUi(bool on)
    {
        if (on == uiRegistered || !scCtx) return;
        ffxConfigureDescFrameGenerationSwapChainRegisterUiResourceDX12 u{};
        u.header.type = FFX_API_CONFIGURE_DESC_TYPE_FRAMEGENERATIONSWAPCHAIN_REGISTERUIRESOURCE_DX12;
        if (on && pUi.r) {
            u.uiResource = ffxApiGetResourceDX12(pUi.r.Get(), FFX_API_RESOURCE_STATE_COMPUTE_READ);
            u.flags = FFX_FRAMEGENERATION_UI_COMPOSITION_FLAG_USE_PREMUL_ALPHA | FFX_FRAMEGENERATION_UI_COMPOSITION_FLAG_ENABLE_INTERNAL_UI_DOUBLE_BUFFERING;
        } else if (on) return;
        ffxReturnCode_t r = g.ffx.Configure(&scCtx, &u.header);
        uiRegistered = on && r == FFX_API_RETURN_OK;
        Log("UI texture %s: %u %s", on ? "registered" : "unregistered", (unsigned)r, FfxCode(r));
    }

    void EnsureReadback()
    {
        if (rbGen && capW == desc.Width && capH == desc.Height) return;
        D3D12_RESOURCE_DESC td = {};
        td.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D; td.Width = desc.Width; td.Height = desc.Height; td.DepthOrArraySize = 1;
        td.MipLevels = 1; td.Format = NoSrgb(desc.Format); td.SampleDesc.Count = 1;
        UINT64 total = 0;
        d12->GetCopyableFootprints(&td, 0, 1, 0, &capFp, nullptr, nullptr, &total);
        capTotal = total;
        D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_READBACK;
        D3D12_RESOURCE_DESC bd = {}; bd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; bd.Width = total; bd.Height = 1;
        bd.DepthOrArraySize = 1; bd.MipLevels = 1; bd.SampleDesc.Count = 1; bd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        rbGen.Reset(); rbReal.Reset();
        d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&rbGen));
        d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&rbReal));
        capW = desc.Width; capH = desc.Height;
    }

    int ReadCapture(void* gen, void* real, uint32_t w, uint32_t h, uint32_t timeoutMs)
    {
        double t0 = ClockMs();
        for (;;) {
            { std::lock_guard<std::mutex> lk(capMx); if (!capArmed && capFence) break; }
            if (ClockMs() - t0 > timeoutMs) return -1;
            Sleep(2);
        }
        std::lock_guard<std::mutex> lk(capMx);
        if (!capRecorded) { capFence = 0; return -2; }     // that frame was presented without generation
        WaitCpu(capFence, timeoutMs);
        if (fence->GetCompletedValue() < capFence) return -3;
        // Test only: with async workloads the readback copies run on AMD's compute queue, which our queue's fence does not
        // cover; FG work takes 1-2 ms, so a short wait before mapping is enough
        if (fgCtxFlags & FFX_FRAMEGENERATION_ENABLE_ASYNC_WORKLOAD_SUPPORT) Sleep(40);
        if (w != capW || h != capH) return -4;
        ID3D12Resource* rbs[2] = {rbGen.Get(), rbReal.Get()}; void* outs[2] = {gen, real};
        for (int i = 0; i < 2; ++i) {
            if (!outs[i]) continue;
            void* m = nullptr; D3D12_RANGE rr = {0, (SIZE_T)capTotal};   // the last row is not padded to RowPitch
            if (FAILED(rbs[i]->Map(0, &rr, &m))) return -5;
            for (uint32_t y = 0; y < h; ++y) memcpy((uint8_t*)outs[i] + (size_t)y * w * 4, (uint8_t*)m + capFp.Offset + (size_t)y * capFp.Footprint.RowPitch, (size_t)w * 4);
            D3D12_RANGE wr = {0, 0}; rbs[i]->Unmap(0, &wr);
        }
        capFence = 0; capRecorded = false;
        return 1;
    }

    // ------------------------------------------------------------------ teardown
    void Shutdown()
    {
        std::lock_guard<std::recursive_mutex> lk(mx);
        Log("proxy: shutdown after %llu presents", (unsigned long long)presents);
        if (queue) QuiesceGpu();
        JoinWarmup(false);
        DestroyFg();
        if (uiRegistered && !removed) RegisterUi(false);
        if (al2State == 1) { al2::Update(&al2, false, 0); al2::DeInitialize(&al2); al2State = 0; }
        if (scCtx && !removed) { g.ffx.DestroyContext(&scCtx, nullptr); scCtx = nullptr; }
        if (sc && removed) { sc.Detach(); Log("proxy: AMD swap chain abandoned (device removed)"); }
        if (sc) { ULONG rc = sc.Get()->Release(); sc.Detach(); Log("proxy: AMD swap chain released (refcount %lu)", (unsigned long)rc); }
        bb.Reset(); sDepth.Reset(); sMotion.Reset(); sHudless.Reset(); sUi.Reset();
        if (fenceEvt) { CloseHandle(fenceEvt); fenceEvt = nullptr; }
    }

    // ------------------------------------------------------------------ IUnknown / IDXGIObject
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** object) override
    {
        if (!object) return E_POINTER;
        if (iid == __uuidof(IUnknown) || iid == __uuidof(IDXGIObject) || iid == __uuidof(IDXGIDeviceSubObject) ||
            iid == __uuidof(IDXGISwapChain) || iid == __uuidof(IDXGISwapChain1) || iid == __uuidof(IDXGISwapChain2) ||
            iid == __uuidof(IDXGISwapChain3) || iid == __uuidof(IDXGISwapChain4) || iid == IID_RfgProxy) {
            *object = static_cast<IDXGISwapChain4*>(this); AddRef(); return S_OK;
        }
        *object = nullptr; return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++ref; }
    ULONG STDMETHODCALLTYPE Release() override
    {
        ULONG r = --ref;
        if (r == 0) {
            { std::lock_guard<std::mutex> lk(s_activeMx); if (s_active == this) s_active = nullptr; }
            Shutdown();
            SetStatus(RFG_STATUS_INSTALLED);
            delete this;
        }
        return r;
    }
    HRESULT STDMETHODCALLTYPE SetPrivateData(REFGUID guid, UINT size, const void* data) override { return sc->SetPrivateData(guid, size, data); }
    HRESULT STDMETHODCALLTYPE SetPrivateDataInterface(REFGUID guid, const IUnknown* object) override { return sc->SetPrivateDataInterface(guid, object); }
    HRESULT STDMETHODCALLTYPE GetPrivateData(REFGUID guid, UINT* size, void* data) override { return sc->GetPrivateData(guid, size, data); }
    HRESULT STDMETHODCALLTYPE GetParent(REFIID iid, void** parent) override { return sc->GetParent(iid, parent); }
    HRESULT STDMETHODCALLTYPE GetDevice(REFIID iid, void** device) override { return d11->QueryInterface(iid, device); }

    // ------------------------------------------------------------------ IDXGISwapChain
    HRESULT STDMETHODCALLTYPE Present(UINT syncInterval, UINT flags) override
    {
        struct PresentCall { Proxy* self; UINT syncInterval, flags; HRESULT hr; } call{this, syncInterval, flags, E_FAIL};
        if (!Guarded([](void* arg) { PresentCall* c = (PresentCall*)arg; c->hr = c->self->DoPresent(c->syncInterval, c->flags); }, &call)) {
            Fail("Present crashed (%s): generation switched off", LastExceptionText().c_str());
            g.fgEnabled = 0;
            return S_OK;
        }
        return call.hr;
    }
    HRESULT STDMETHODCALLTYPE GetBuffer(UINT, REFIID iid, void** surface) override
    {
        std::lock_guard<std::recursive_mutex> lk(mx);
        if (!bb.t11) return DXGI_ERROR_INVALID_CALL;
        return bb.t11->QueryInterface(iid, surface);
    }
    HRESULT STDMETHODCALLTYPE SetFullscreenState(BOOL fullscreen, IDXGIOutput* target) override
    {
        std::lock_guard<std::recursive_mutex> lk(mx);
        Log("proxy: SetFullscreenState(%d)", (int)fullscreen);
        QuiesceGpu();
        HRESULT hr = sc->SetFullscreenState(fullscreen, target);
        Log("proxy: SetFullscreenState -> 0x%08lx", (unsigned long)hr);
        return hr;
    }
    HRESULT STDMETHODCALLTYPE GetFullscreenState(BOOL* fullscreen, IDXGIOutput** target) override { return sc->GetFullscreenState(fullscreen, target); }
    HRESULT STDMETHODCALLTYPE GetDesc(DXGI_SWAP_CHAIN_DESC* out) override
    {
        if (!out) return E_POINTER;
        *out = {};
        out->BufferDesc.Width = desc.Width; out->BufferDesc.Height = desc.Height; out->BufferDesc.Format = desc.Format;
        if (hasFs) { out->BufferDesc.RefreshRate = fsDesc.RefreshRate; out->BufferDesc.ScanlineOrdering = fsDesc.ScanlineOrdering; out->BufferDesc.Scaling = fsDesc.Scaling; }
        out->SampleDesc = desc.SampleDesc; out->BufferUsage = desc.BufferUsage; out->BufferCount = desc.BufferCount;
        out->OutputWindow = hwnd; out->SwapEffect = desc.SwapEffect; out->Flags = desc.Flags;
        BOOL fullscreen = FALSE; sc->GetFullscreenState(&fullscreen, nullptr); out->Windowed = !fullscreen;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE ResizeBuffers(UINT bufferCount, UINT width, UINT height, DXGI_FORMAT format, UINT flags) override
    {
        struct ResizeCall { Proxy* self; UINT bufferCount, width, height; DXGI_FORMAT format; UINT flags; HRESULT hr; }
            call{this, bufferCount, width, height, format, flags, E_FAIL};
        if (!Guarded([](void* arg) { ResizeCall* c = (ResizeCall*)arg; c->hr = c->self->DoResize(c->bufferCount, c->width, c->height, c->format, c->flags); }, &call)) {
            Fail("ResizeBuffers crashed (%s)", LastExceptionText().c_str());
            return DXGI_ERROR_DEVICE_RESET;
        }
        return call.hr;
    }
    HRESULT DoResize(UINT count, UINT w, UINT h, DXGI_FORMAT fmt, UINT flags)
    {
        std::lock_guard<std::recursive_mutex> lk(mx);
        if (bb.t11) {   // DXGI rule: every outside reference to the back buffer must be gone
            bb.t11->AddRef(); ULONG rc = bb.t11->Release();
            if (rc > 1) { Log("proxy: ResizeBuffers refused: the game still holds %lu back buffer reference(s)", (unsigned long)(rc - 1)); return DXGI_ERROR_INVALID_CALL; }
        }
        if (w == 0 || h == 0) { RECT rc{}; GetClientRect(hwnd, &rc); if (!w) w = (UINT)std::max<LONG>(1, rc.right - rc.left); if (!h) h = (UINT)std::max<LONG>(1, rc.bottom - rc.top); }
        if (fmt == DXGI_FORMAT_UNKNOWN) fmt = desc.Format;
        Log("proxy: ResizeBuffers(%u, %ux%u, fmt %d, flags 0x%x) from %ux%u", count, w, h, (int)fmt, flags, desc.Width, desc.Height);
        if (CheckRemoved("in ResizeBuffers")) return DXGI_ERROR_DEVICE_REMOVED;
        QuiesceGpu();
        if (w != desc.Width || h != desc.Height || NoSrgb(fmt) != NoSrgb(desc.Format)) DestroyFg();
        bb.Reset(); sHudless.Reset(); sUi.Reset(); pHudless[0].Reset(); pHudless[1].Reset(); pUi.Reset();
        if (uiRegistered) RegisterUi(false);
        UINT scFlags = scDesc1.Flags;   // AMD's real swap chain keeps its own flags (tearing etc.); waitable must match creation
        HRESULT hr = sc->ResizeBuffers(0, w, h, NoSrgb(fmt), scFlags);
        if (FAILED(hr)) { Log("proxy: AMD ResizeBuffers failed 0x%08lx", (unsigned long)hr); }
        desc.Width = w; desc.Height = h; desc.Format = fmt; if (count) desc.BufferCount = count;
        (void)flags;
        HRESULT hb = CreateBackBuffer();
        { std::lock_guard<std::mutex> lk2(g.statsMx); g.stats.resizes++; }
        frameId += 10;
        return FAILED(hr) ? hr : hb;
    }
    HRESULT STDMETHODCALLTYPE ResizeTarget(const DXGI_MODE_DESC* mode) override { return sc->ResizeTarget(mode); }
    HRESULT STDMETHODCALLTYPE GetContainingOutput(IDXGIOutput** output) override { return sc->GetContainingOutput(output); }
    HRESULT STDMETHODCALLTYPE GetFrameStatistics(DXGI_FRAME_STATISTICS* stats) override { return sc->GetFrameStatistics(stats); }
    HRESULT STDMETHODCALLTYPE GetLastPresentCount(UINT* count) override { return sc->GetLastPresentCount(count); }
    // IDXGISwapChain1
    HRESULT STDMETHODCALLTYPE GetDesc1(DXGI_SWAP_CHAIN_DESC1* out) override { if (!out) return E_POINTER; *out = desc; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetFullscreenDesc(DXGI_SWAP_CHAIN_FULLSCREEN_DESC* out) override
    {
        if (!out) return E_POINTER;
        return sc->GetFullscreenDesc(out);
    }
    HRESULT STDMETHODCALLTYPE GetHwnd(HWND* window) override { if (!window) return E_POINTER; *window = hwnd; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetCoreWindow(REFIID, void** window) override { if (window) *window = nullptr; return DXGI_ERROR_INVALID_CALL; }
    HRESULT STDMETHODCALLTYPE Present1(UINT syncInterval, UINT flags, const DXGI_PRESENT_PARAMETERS*) override { return Present(syncInterval, flags); }
    BOOL STDMETHODCALLTYPE IsTemporaryMonoSupported() override { return FALSE; }
    HRESULT STDMETHODCALLTYPE GetRestrictToOutput(IDXGIOutput** output) override { return sc->GetRestrictToOutput(output); }
    HRESULT STDMETHODCALLTYPE SetBackgroundColor(const DXGI_RGBA* color) override { return sc->SetBackgroundColor(color); }
    HRESULT STDMETHODCALLTYPE GetBackgroundColor(DXGI_RGBA* color) override { return sc->GetBackgroundColor(color); }
    HRESULT STDMETHODCALLTYPE SetRotation(DXGI_MODE_ROTATION rotation) override { return sc->SetRotation(rotation); }
    HRESULT STDMETHODCALLTYPE GetRotation(DXGI_MODE_ROTATION* rotation) override { return sc->GetRotation(rotation); }
    // IDXGISwapChain2
    HRESULT STDMETHODCALLTYPE SetSourceSize(UINT width, UINT height) override { return sc->SetSourceSize(width, height); }
    HRESULT STDMETHODCALLTYPE GetSourceSize(UINT* width, UINT* height) override { return sc->GetSourceSize(width, height); }
    HRESULT STDMETHODCALLTYPE SetMaximumFrameLatency(UINT frames) override { return sc->SetMaximumFrameLatency(frames); }
    HRESULT STDMETHODCALLTYPE GetMaximumFrameLatency(UINT* frames) override { return sc->GetMaximumFrameLatency(frames); }
    HANDLE STDMETHODCALLTYPE GetFrameLatencyWaitableObject() override { return sc->GetFrameLatencyWaitableObject(); }
    HRESULT STDMETHODCALLTYPE SetMatrixTransform(const DXGI_MATRIX_3X2_F* matrix) override { return sc->SetMatrixTransform(matrix); }
    HRESULT STDMETHODCALLTYPE GetMatrixTransform(DXGI_MATRIX_3X2_F* matrix) override { return sc->GetMatrixTransform(matrix); }
    // IDXGISwapChain3
    UINT STDMETHODCALLTYPE GetCurrentBackBufferIndex() override { return 0; }
    HRESULT STDMETHODCALLTYPE CheckColorSpaceSupport(DXGI_COLOR_SPACE_TYPE space, UINT* support) override { return sc->CheckColorSpaceSupport(space, support); }
    HRESULT STDMETHODCALLTYPE SetColorSpace1(DXGI_COLOR_SPACE_TYPE space) override { return sc->SetColorSpace1(space); }
    HRESULT STDMETHODCALLTYPE ResizeBuffers1(UINT bufferCount, UINT width, UINT height, DXGI_FORMAT format, UINT flags, const UINT*,
                                             IUnknown* const*) override
    { return ResizeBuffers(bufferCount, width, height, format, flags); }
    // IDXGISwapChain4
    HRESULT STDMETHODCALLTYPE SetHDRMetaData(DXGI_HDR_METADATA_TYPE type, UINT size, void* metadata) override { return sc->SetHDRMetaData(type, size, metadata); }
};

HRESULT CreateProxy(IDXGIFactory2* factory, ID3D11Device* dev11, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1& desc,
                    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* restrictOut, IDXGISwapChain1** out)
{
    *out = nullptr;
    if (!g.ffx.CreateContext) { Fail("proxy: AMD ffx loader not loaded"); return E_FAIL; }
    if (restrictOut) Log("proxy: restrict-to-output ignored");
    {
        std::lock_guard<std::mutex> lk(s_activeMx);
        if (s_active) { Log("proxy: a proxy already exists (one per process): the new swap chain is the game's own"); return E_FAIL; }
    }
    Proxy* p = new Proxy();
    HRESULT hr = p->Init(factory, dev11, hwnd, desc, fs);
    if (FAILED(hr)) { p->Release(); return hr; }
    { std::lock_guard<std::mutex> lk(s_activeMx); s_active = p; }
    { std::lock_guard<std::mutex> lk(g.statsMx); g.stats.proxies++; g.stats.status = RFG_STATUS_ACTIVE; g.stats.lastError[0] = 0; }
    *out = p;
    return S_OK;
}

// the exports reach the proxy through s_active; a reference is held across the call
static Proxy* Acquire()
{
    std::lock_guard<std::mutex> lk(s_activeMx);
    if (s_active) s_active->AddRef();
    return s_active;
}

int ProxySubmitFrame(const RfgFrameParams* p) { Proxy* x = Acquire(); if (!x) return -1; int r = x->SubmitFrame(p); x->Release(); return r; }
void ProxyRenderEvent(int ev)
{
    Proxy* x = Acquire(); if (!x) return;
    struct C { Proxy* p; int e; } c{x, ev};
    if (!Guarded([](void* v) { C* c = (C*)v; c->p->RenderEvent(c->e); }, &c)) Fail("render event crashed (%s)", LastExceptionText().c_str());
    x->Release();
}
void ProxyAntiLagUpdate()
{
    Proxy* x = Acquire(); if (!x) return;
    if (x->al2State == -1 && (g.opts.load() & RFG_OPT_ANTILAG2)) x->TryAntiLag();
    if (x->al2State == 1) al2::Update(&x->al2, (g.opts.load() & RFG_OPT_ANTILAG2) != 0, 0);
    x->Release();
}
int ProxySharedInputs(uint32_t rw, uint32_t rh, void** depth, void** motion, void** hudless, void** ui)
{
    Proxy* x = Acquire(); if (!x) return 0;
    int ok = 0;
    {
        std::lock_guard<std::recursive_mutex> lk(x->mx);
        if (SUCCEEDED(x->EnsureInputs(rw, rh))) {
            if (depth) *depth = x->sDepth.t11.Get();
            if (motion) *motion = x->sMotion.t11.Get();
            if (hudless) *hudless = x->sHudless.t11.Get();
            if (ui) *ui = x->sUi.t11.Get();
            ok = 1;
        }
    }
    x->Release();
    return ok;
}
int ProxyRequestCapture(uint64_t idx)
{
    Proxy* x = Acquire(); if (!x) return 0;
    { std::lock_guard<std::mutex> lk(x->capMx); x->capIndex = idx; x->capArmed = true; x->capRecorded = false; x->capFence = 0; }
    x->Release();
    return 1;
}
int ProxyReadCapture(void* gen, void* real, uint32_t w, uint32_t h, uint32_t timeoutMs)
{
    Proxy* x = Acquire(); if (!x) return 0;
    int r = x->ReadCapture(gen, real, w, h, timeoutMs);
    x->Release();
    return r;
}
int ProxyPopStamps(RfgPresentStamp* out, int cap)
{
    Proxy* x = Acquire(); if (!x) return 0;
    int n = 0;
    {
        std::lock_guard<std::mutex> lk(x->stampMx);
        n = (int)std::min<size_t>(x->stamps.size(), (size_t)cap);
        if (out && n) memcpy(out, x->stamps.data(), sizeof(RfgPresentStamp) * n);
        x->stamps.erase(x->stamps.begin(), x->stamps.begin() + n);
    }
    x->Release();
    return n;
}

} // namespace rfg
