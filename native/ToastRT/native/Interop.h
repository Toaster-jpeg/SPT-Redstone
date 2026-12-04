// Interop.h - D3D12 textures that Unity's D3D11 device opens, and the device-loss report. Defined in Device.cpp, used by
// Device.cpp (ray tracing's device) and Fsr.cpp (FSR's own or shared device).
#pragma once
#include "RtInternal.h"
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <cwchar>

namespace rt {

// One texture request: a single-mip, single-sample 2D texture created by d12 and opened by d11.
struct InteropRequest {
    ID3D12Device*  d12 = nullptr;
    ID3D11Device*  d11 = nullptr;
    uint32_t       w = 0, h = 0;
    DXGI_FORMAT    fmt = DXGI_FORMAT_UNKNOWN;   // created exactly as given (typed or typeless)
    bool           uav = false;                 // D3D12 side also gets unordered access
    const char*    name = nullptr;              // debug name of the D3D12 resource and the log label
};
struct InteropPair {
    ComPtr<ID3D12Resource>  r12;
    ComPtr<ID3D11Texture2D> t11;
    uint32_t    w = 0, h = 0;
    DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN;
    uint64_t    bytes = 0;                      // D3D12 allocation size (0 when unknown)
};
// true = out holds both views. false = out is empty and one log line names the step that failed.
bool InteropPairCreate(const InteropRequest& req, InteropPair& out);

// The numeric format a texture of format f is created with when f is TYPELESS; any other f is returned as is.
DXGI_FORMAT ConcreteFormat(DXGI_FORMAT f);

// Log what the D3D12 runtime recorded about the removal of dev. who = the log label of that device.
// Safe on a healthy device, on a device without DRED, and on null.
void DeviceLossReport(ID3D12Device* dev, const char* who);

// ---------------------------------------------------------------------------------------------------------------------
// The device-independent half of the report: walking DRED's node lists into a bounded digest, and turning a
// digest into log lines. Device.cpp collects (it owns the DRED interfaces); the unit test calls these with hand-made lists.
// RedstoneFG's Proxy.cpp carries a byte-identical copy of the block between the two marker lines (the unit test compares
// them), because it is a separate DLL with its own build.
// ---------------------------------------------------------------------------------------------------------------------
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

} // namespace rt
