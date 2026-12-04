// Timeline.cpp - GPU timeline recorder, a debug tool that writes a JSON timeline of both devices for offline analysis.
// Records N consecutive frames of: D3D11 timestamps at the host's marks (RT_EVENT_TL_MARK from command buffers) and at our own
// points (E1 / E2 / E3), D3D11 timestamps around every fence Signal / Wait on the Unity side, the CPU time of every D3D12 queue
// Signal / Wait, D3D12 timestamps at the begin / end of lists A / B / C, the per-stage D3D12 timestamps Frame.cpp already takes,
// and the clocks needed to put both on one time axis (D3D12 GetClockCalibration, D3D11 disjoint frequency, a D3D11 timestamp
// probe bracketed by QueryPerformanceCounter). The file is written by a worker thread after the last frame; nothing is analysed
// here.
// Cost: while idle every hook is one relaxed atomic load (TlHot() / TlRec()). While recording: one D3D11 query End per event (about 25
// per frame) and non-blocking GetData polls. Once at the end: a D3D11 probe that waits for the D3D11 queue to drain (bounded
// 100 ms) and the GPU-idle wait for our own query heap (bounded 1 s, else the heap is leaked rather than freed in use).
// Threads: RtDebugTimelineArm / Status / Cancel on any thread (main); everything else on the render thread; the writer thread
// only touches the copied data.
#include "RtInternal.h"
#include "Timeline.h"

#include <atomic>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <deque>
#include <mutex>
#include <string>
#include <thread>
#include <vector>
#include <algorithm>
#include <memory>

namespace rt {
std::atomic<int> g_tlHot{0};
}

namespace {
using namespace rt;

constexpr int kMaxFrames = 2000;          // arm limit (300 is the default of the host)
constexpr int kMaxQueries = 8192;         // D3D11 timestamp queries alive at once (created lazily, reused)
constexpr int kDjRing = 128;              // D3D11 disjoint queries (one per frame in flight)
constexpr int kDrainFramesMax = 240;      // DRAINING gives up waiting for late results after this many frame ends
constexpr int kListsPerFrame = 3;         // A, B, C
constexpr int kStageQ = 28;               // Frame.cpp kQueriesPerSlot (pairs 12 / 13: sun-shaft sub-times, "ran" bit 16)

enum State { ST_IDLE = 0, ST_ARMED = 1, ST_RECORDING = 2, ST_DRAINING = 3, ST_WRITING = 4, ST_DONE = 5, ST_FAILED = 6, ST_CANCELLED = 7 };

struct Ev {
    int32_t  frame;
    int32_t  kind;
    int32_t  id;
    int32_t  q;          // D3D11 query pool index while pending, -1 otherwise
    uint64_t value;      // fence value (fence events)
    int64_t  cpu;        // QPC when recorded (render thread)
    uint64_t ts;         // D3D11 GPU tick
    int32_t  ok;         // 1 = ts valid
};
struct ListRec { uint64_t b = 0, e = 0; int64_t submitQpc = 0; uint64_t signal = 0; int used = 0; };
struct FrameRec {
    int slot = -1;
    int dj = -1;              // disjoint ring index while pending
    int djState = 0;          // 0 none, 1 pending, 2 resolved
    uint64_t freq11 = 0; int disjoint = -1;
    ListRec lists[kListsPerFrame];
    uint64_t stages[kStageQ] = {}; uint32_t ranStages = 0, listsMask = 0; int stagesOk = 0;
};
struct Probe { int64_t qpc0, qpc1; uint64_t ts, freq; int ok; };

struct Rec {                               // everything the writer needs (moved to the writer thread)
    std::wstring path; std::string meta;
    int requested = 0, recorded = 0;
    std::vector<FrameRec> frames;
    std::vector<Ev> events;
    uint64_t qpcFreq = 0, freq12 = 0;
    uint64_t cal12[2][2] = {{0, 0}, {0, 0}}; int cal12n = 0;
    std::vector<Probe> probes;
    uint32_t lost = 0, dupLists = 0;
    std::string why;                       // partial / failure reason
    std::string adapter;
};

// ---- shared state -----------------------------------------------------------------------------------------------
std::atomic<int> g_state{ST_IDLE};
std::atomic<int> g_err{0};
std::atomic<int> g_framesRec{0};
std::atomic<uint32_t> g_events{0}, g_lost{0};
std::atomic<bool> g_cancel{false};
std::mutex g_armMu;                        // g_armPath / g_armMeta / g_armN (main thread writes before ARMED)
std::wstring g_armPath; std::string g_armMeta; int g_armN = 0;
std::thread g_writer;

// ---- render-thread state ----------------------------------------------------------------------------------------
std::unique_ptr<Rec> g_rec;
int g_frame = 0;                           // current recorded frame
int g_drain = 0;
std::vector<ComPtr<ID3D11Query>> g_q;      // timestamp pool
std::vector<int> g_free;
std::deque<int> g_pending;                 // event indices with a pending query, in issue order
ComPtr<ID3D11Query> g_dj[kDjRing]; int g_djOwner[kDjRing];
ComPtr<ID3D12QueryHeap> g_heap;
ComPtr<ID3D12Resource> g_rb;
const uint64_t* g_rbPtr = nullptr;
int g_open[kListsPerFrame] = {-1, -1, -1};
int g_slotFrame[RT_RING];
uint64_t g_lastSig = 0;

LONGLONG Now() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }

void ReleaseD3D(bool gpuMayUseHeap)
{
    g_pending.clear(); g_free.clear(); g_q.clear();
    for (auto& d : g_dj) d.Reset();
    if (g_heap || g_rb) {
        bool idle = true;
        if (gpuMayUseHeap && g_lastSig && G().fence12) {
            // Our lists that write into the heap must be done before it is freed (bounded: leak instead of a use-after-free).
            ID3D12Fence* f = G().fence12.Get();
            HANDLE ev = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            const LONGLONG t0 = Now(); LARGE_INTEGER fq; QueryPerformanceFrequency(&fq);
            while (f->GetCompletedValue() < g_lastSig) {
                if (f->GetCompletedValue() == UINT64_MAX) break;   // removed device: nothing runs any more
                if ((Now() - t0) * 1000 / std::max<LONGLONG>(1, fq.QuadPart) > 1000 || !ev) { idle = false; break; }
                if (FAILED(f->SetEventOnCompletion(g_lastSig, ev))) { idle = false; break; }
                WaitForSingleObject(ev, 50);
            }
            if (ev) CloseHandle(ev);
        }
        if (idle) { if (g_rb) g_rb->Unmap(0, nullptr); g_heap.Reset(); g_rb.Reset(); }
        else { Log("timeline: GPU not idle after 1 s: its 2 small query objects are leaked for the session"); g_heap.Detach(); g_rb.Detach(); }
        g_rbPtr = nullptr;
    }
    for (int& o : g_open) o = -1;
    for (int& s : g_slotFrame) s = -1;
    g_lastSig = 0;
}

void Stop(int state, int err, const char* why)
{
    if (g_rec && why) g_rec->why = why;
    ReleaseD3D(true);
    g_rec.reset();
    g_err.store(err);
    g_tlHot.fetch_and(~kTlHotRec);            // the post-chain timer bit stays
    g_state.store(state);
    if (why) Log("timeline: %s", why);
}

bool CreateRec()
{
    std::lock_guard<std::mutex> lk(g_armMu);
    std::unique_ptr<Rec> r(new Rec());
    r->path = g_armPath; r->meta = g_armMeta; r->requested = g_armN;
    r->frames.resize((size_t)g_armN);
    r->events.reserve((size_t)g_armN * 40);
    LARGE_INTEGER f; QueryPerformanceFrequency(&f); r->qpcFreq = (uint64_t)f.QuadPart;
    r->freq12 = G().timestampFreq;
    r->adapter = G().adapterName;
    // D3D12: lists A/B/C begin/end of every frame + one READBACK buffer (persistently mapped, read after the fence).
    D3D12_QUERY_HEAP_DESC qd = {}; qd.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qd.Count = (UINT)g_armN * kListsPerFrame * 2;
    if (FAILED(G().d12->CreateQueryHeap(&qd, IID_PPV_ARGS(&g_heap)))) return false;
    D3D12_HEAP_PROPERTIES hp = {}; hp.Type = D3D12_HEAP_TYPE_READBACK;
    D3D12_RESOURCE_DESC bd = {}; bd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER; bd.Width = (UINT64)qd.Count * 8; bd.Height = 1;
    bd.DepthOrArraySize = 1; bd.MipLevels = 1; bd.SampleDesc.Count = 1; bd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    if (FAILED(G().d12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &bd, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&g_rb)))) { g_heap.Reset(); return false; }
    void* m = nullptr;
    if (FAILED(g_rb->Map(0, nullptr, &m)) || !m) { g_rb.Reset(); g_heap.Reset(); return false; }
    g_rbPtr = (const uint64_t*)m;
    memset(m, 0, (size_t)bd.Width);                    // never-written entries read 0 (= invalid)
    g_q.clear(); g_q.reserve(1024); g_free.clear(); g_pending.clear();
    for (int i = 0; i < kDjRing; ++i) { g_dj[i].Reset(); g_djOwner[i] = -1; }
    for (int& o : g_open) o = -1;
    for (int& s : g_slotFrame) s = -1;
    g_lastSig = 0;
    g_rec = std::move(r);
    return true;
}

void Calib12(int i)
{
    if (!g_rec || i > 1 || !G().queue) return;
    UINT64 gpu = 0, cpu = 0;
    if (SUCCEEDED(G().queue->GetClockCalibration(&gpu, &cpu))) { g_rec->cal12[i][0] = gpu; g_rec->cal12[i][1] = cpu; g_rec->cal12n = i + 1; }
}

int TakeQuery()
{
    if (!g_free.empty()) { int i = g_free.back(); g_free.pop_back(); return i; }
    if ((int)g_q.size() >= kMaxQueries) return -1;
    D3D11_QUERY_DESC d = {D3D11_QUERY_TIMESTAMP, 0};
    ComPtr<ID3D11Query> q;
    if (FAILED(G().d11->CreateQuery(&d, &q))) return -1;
    g_q.push_back(q);
    return (int)g_q.size() - 1;
}

void BeginDj(int frame)
{
    FrameRec& f = g_rec->frames[(size_t)frame];
    for (int k = 0; k < kDjRing; ++k) {
        int i = (frame + k) % kDjRing;
        if (g_djOwner[i] >= 0) continue;
        if (!g_dj[i]) {
            D3D11_QUERY_DESC d = {D3D11_QUERY_TIMESTAMP_DISJOINT, 0};
            if (FAILED(G().d11->CreateQuery(&d, &g_dj[i]))) return;
        }
        G().ctx11->Begin(g_dj[i].Get());
        g_djOwner[i] = frame; f.dj = i; f.djState = 1;
        return;
    }
}
void EndDj(int frame)
{
    FrameRec& f = g_rec->frames[(size_t)frame];
    if (f.djState == 1 && f.dj >= 0) G().ctx11->End(g_dj[f.dj].Get());
}

// D3D11 event: GPU timestamp at this point of Unity's immediate context.
void RecordD11(int kind, int id, uint64_t v)
{
    Rec& r = *g_rec;
    Ev e = {}; e.frame = g_frame; e.kind = kind; e.id = id; e.value = v; e.cpu = Now(); e.q = -1;
    const int qi = TakeQuery();
    if (qi >= 0) { G().ctx11->End(g_q[(size_t)qi].Get()); e.q = qi; g_pending.push_back((int)r.events.size()); }
    else { ++r.lost; g_lost.fetch_add(1); }
    r.events.push_back(e);
    g_events.store((uint32_t)r.events.size());
}

void Harvest()
{
    Rec& r = *g_rec;
    ID3D11DeviceContext* c = G().ctx11.Get();
    while (!g_pending.empty()) {
        Ev& e = r.events[(size_t)g_pending.front()];
        UINT64 t = 0;
        HRESULT hr = c->GetData(g_q[(size_t)e.q].Get(), &t, sizeof(t), D3D11_ASYNC_GETDATA_DONOTFLUSH);
        if (hr == S_FALSE) break;                       // in order: later ones are not ready either
        if (hr == S_OK) { e.ts = t; e.ok = 1; } else { ++r.lost; g_lost.fetch_add(1); }
        g_free.push_back(e.q); e.q = -1;
        g_pending.pop_front();
    }
    for (int i = 0; i < kDjRing; ++i) {
        const int fr = g_djOwner[i];
        if (fr < 0) continue;
        FrameRec& f = r.frames[(size_t)fr];
        if (fr == g_frame && g_state.load() == ST_RECORDING) continue;   // still open
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT d = {};
        HRESULT hr = c->GetData(g_dj[i].Get(), &d, sizeof(d), D3D11_ASYNC_GETDATA_DONOTFLUSH);
        if (hr == S_FALSE) continue;
        if (hr == S_OK) { f.freq11 = d.Frequency; f.disjoint = d.Disjoint ? 1 : 0; }
        f.djState = 2; f.dj = -1; g_djOwner[i] = -1;
    }
}

bool DrainDone()
{
    Rec& r = *g_rec;
    if (!g_pending.empty()) return false;
    for (int i = 0; i < kDjRing; ++i) if (g_djOwner[i] >= 0) return false;
    if (g_lastSig && G().fence12 && G().fence12->GetCompletedValue() < g_lastSig) return false;
    for (int i = 0; i < r.recorded; ++i) if (r.frames[(size_t)i].slot >= 0 && !r.frames[(size_t)i].stagesOk) return false;
    return true;
}

// D3D11 clock probe: drain the D3D11 queue, then a timestamp bracketed by QPC before End and after GetData returns it.
void ProbeD11()
{
    Rec& r = *g_rec;
    ID3D11DeviceContext* c = G().ctx11.Get();
    D3D11_QUERY_DESC ed = {D3D11_QUERY_EVENT, 0}, dd = {D3D11_QUERY_TIMESTAMP_DISJOINT, 0}, td = {D3D11_QUERY_TIMESTAMP, 0};
    ComPtr<ID3D11Query> evq, dj, ts;
    if (FAILED(G().d11->CreateQuery(&ed, &evq)) || FAILED(G().d11->CreateQuery(&dd, &dj)) || FAILED(G().d11->CreateQuery(&td, &ts))) return;
    LARGE_INTEGER fq; QueryPerformanceFrequency(&fq);
    auto ms = [&](LONGLONG a) { return (double)(Now() - a) * 1000.0 / (double)fq.QuadPart; };
    const LONGLONG all = Now();
    for (int k = 0; k < 5 && ms(all) < 200.0; ++k) {   // bounded: at most about 0.2 s of render-thread time, once per recording
        c->End(evq.Get());
        c->Flush();
        LONGLONG t0 = Now(); BOOL done = FALSE;
        while (c->GetData(evq.Get(), &done, sizeof(done), 0) == S_FALSE && ms(t0) < 100.0) {}
        Probe p = {}; p.ok = 0;
        c->Begin(dj.Get());
        p.qpc0 = Now();
        c->End(ts.Get());
        c->End(dj.Get());
        c->Flush();
        UINT64 t = 0; HRESULT hr;
        t0 = Now();
        while ((hr = c->GetData(ts.Get(), &t, sizeof(t), 0)) == S_FALSE && ms(t0) < 50.0) {}
        p.qpc1 = Now();
        if (hr == S_OK) {
            D3D11_QUERY_DATA_TIMESTAMP_DISJOINT d = {};
            LONGLONG t1 = Now();
            HRESULT h2;
            while ((h2 = c->GetData(dj.Get(), &d, sizeof(d), 0)) == S_FALSE && ms(t1) < 50.0) {}
            if (h2 == S_OK && !d.Disjoint) { p.ts = t; p.freq = d.Frequency; p.ok = 1; }
        }
        r.probes.push_back(p);
    }
}

void WriteFile(Rec* rp);

void Finish(const char* why)
{
    Rec& r = *g_rec;
    if (why) r.why = why;
    Harvest();
    ProbeD11();
    Calib12(1);
    // D3D12 list stamps (the fence passed, or the drain gave up: entries of lists that did not finish stay as read)
    const bool d12done = !g_lastSig || (G().fence12 && G().fence12->GetCompletedValue() >= g_lastSig);
    for (int i = 0; i < r.recorded && g_rbPtr; ++i)
        for (int li = 0; li < kListsPerFrame; ++li) {
            ListRec& l = r.frames[(size_t)i].lists[li];
            if (!l.used || !l.signal || !d12done) continue;
            const size_t qi = ((size_t)i * kListsPerFrame + (size_t)li) * 2;
            l.b = g_rbPtr[qi]; l.e = g_rbPtr[qi + 1];
        }
    // events still pending: dropped (counted)
    for (int ix : g_pending) { r.events[(size_t)ix].q = -1; ++r.lost; }
    g_pending.clear();
    if (!d12done && r.why.empty()) r.why = "D3D12 lists not finished at the end of the drain: their stamps are missing";
    std::unique_ptr<Rec> mine = std::move(g_rec);
    ReleaseD3D(true);
    g_tlHot.fetch_and(~kTlHotRec);
    g_state.store(ST_WRITING);
    if (g_writer.joinable()) g_writer.join();
    Rec* raw = mine.release();
    try { g_writer = std::thread([raw] { std::unique_ptr<Rec> own(raw); WriteFile(own.get()); }); }
    catch (...) { delete raw; g_err.store(RT_CAPERR_IO); g_state.store(ST_FAILED); Log("timeline: could not start the writer thread"); }
}

void Step()                                // every timeline hook on the render thread while hot
{
    if (g_cancel.load()) { g_cancel.store(false); Stop(ST_CANCELLED, RT_CAPERR_ABORTED, "cancelled"); return; }
    if (g_rec && (g_state.load() == ST_RECORDING || g_state.load() == ST_DRAINING)) Harvest();
}

void OnFrameEnd()                          // host FRAME_END mark (id 1)
{
    const int st = g_state.load();
    if (st == ST_ARMED) {
        if (!G().d11 || !G().ctx11 || !G().d12 || !G().queue) { Stop(ST_FAILED, RT_CAPERR_NOT_INIT, "no device"); return; }
        if (!CreateRec()) { Stop(ST_FAILED, RT_CAPERR_NO_MEMORY, "could not create the query objects"); return; }
        int exp = ST_ARMED;
        if (!g_state.compare_exchange_strong(exp, ST_RECORDING)) {   // cancelled on the main thread meanwhile: nothing ran on the GPU
            ReleaseD3D(false); g_rec.reset(); g_tlHot.fetch_and(~kTlHotRec); return;
        }
        Calib12(0);
        g_frame = 0; g_drain = 0;
        g_rec->recorded = 0;
        g_framesRec.store(0);
        BeginDj(0);
        RecordD11(TLK_MARK, 0, 0);           // id 0 = frame start (the previous frame's end)
        Log("timeline: recording %d frames", g_rec->requested);
        return;
    }
    if (st == ST_RECORDING) {
        RecordD11(TLK_MARK, 1, 0);
        EndDj(g_frame);
        ++g_frame;
        g_rec->recorded = g_frame;
        g_framesRec.store(g_frame);
        if (g_frame >= g_rec->requested) { g_state.store(ST_DRAINING); Harvest(); return; }
        BeginDj(g_frame);
        return;
    }
    if (st == ST_DRAINING) {
        Harvest();
        ++g_drain;
        if (DrainDone()) Finish(nullptr);
        else if (g_drain >= kDrainFramesMax) Finish("drain timed out: some results missing (counted as lost)");
    }
}

// ---- JSON writer -------------------------------------------------------------------------------------------------
void JStr(FILE* f, const std::string& s)
{
    fputc('"', f);
    for (unsigned char c : s) {
        if (c == '"' || c == '\\') { fputc('\\', f); fputc(c, f); }
        else if (c < 0x20) fprintf(f, "\\u%04x", c);
        else fputc(c, f);
    }
    fputc('"', f);
}
bool LooksLikeObject(const std::string& s)
{
    size_t a = s.find_first_not_of(" \t\r\n"), b = s.find_last_not_of(" \t\r\n");
    return a != std::string::npos && s[a] == '{' && s[b] == '}';
}

void WriteFile(Rec* rp)
{
    Rec& r = *rp;
    std::wstring tmp = r.path + L".part";
    FILE* f = _wfopen(tmp.c_str(), L"wb");
    if (!f) { g_err.store(RT_CAPERR_IO); g_state.store(ST_FAILED); Log("timeline: cannot write the file"); return; }
    SYSTEMTIME st; GetSystemTime(&st);
    fprintf(f, "{\"format\":\"toast-rt-timeline/1\",\"created_utc\":\"%04d-%02d-%02dT%02d:%02d:%02dZ\",\n",
            st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    fprintf(f, "\"native\":{\"api\":%d,\"d3d12_queue\":\"direct\",\"adapter\":", RT_ABI_VERSION); JStr(f, r.adapter); fprintf(f, "},\n");
    fprintf(f, "\"meta\":%s,\n", LooksLikeObject(r.meta) ? r.meta.c_str() : "{}");
    fprintf(f, "\"frames_requested\":%d,\"frames_recorded\":%d,\"events_lost\":%u,\"duplicate_lists\":%u,\"note\":", r.requested, r.recorded, r.lost, r.dupLists);
    JStr(f, r.why); fprintf(f, ",\n");
    fprintf(f, "\"clock\":{\"qpc_freq\":%llu,\"d3d12_freq\":%llu,\"d3d12_calib\":[", (unsigned long long)r.qpcFreq, (unsigned long long)r.freq12);
    for (int i = 0; i < r.cal12n; ++i) fprintf(f, "%s[%llu,%llu]", i ? "," : "", (unsigned long long)r.cal12[i][0], (unsigned long long)r.cal12[i][1]);
    fprintf(f, "],\"d3d11_probe\":[");
    bool first = true;
    for (const Probe& p : r.probes) {
        if (!p.ok) continue;
        fprintf(f, "%s[%lld,%llu,%lld,%llu]", first ? "" : ",", (long long)p.qpc0, (unsigned long long)p.ts, (long long)p.qpc1, (unsigned long long)p.freq);
        first = false;
    }
    fprintf(f, "]},\n\"kinds\":[\"mark\",\"sig11\",\"wait11_begin\",\"wait11_end\",\"sig12\",\"wait12\"],\n");
    fprintf(f, "\"lists\":[\"A\",\"B\",\"C\"],\n\"frames\":[\n");
    for (int i = 0; i < r.recorded; ++i) {
        const FrameRec& fr = r.frames[(size_t)i];
        fprintf(f, "%s{\"i\":%d,\"slot\":%d,\"d3d11_freq\":%llu,\"disjoint\":%d,\"lists\":[", i ? ",\n" : "", i, fr.slot,
                (unsigned long long)fr.freq11, fr.disjoint);
        for (int li = 0; li < kListsPerFrame; ++li) {
            const ListRec& l = fr.lists[li];
            if (l.used && l.signal && l.e >= l.b && l.b) fprintf(f, "%s[%llu,%llu,%lld,%llu]", li ? "," : "", (unsigned long long)l.b, (unsigned long long)l.e, (long long)l.submitQpc, (unsigned long long)l.signal);
            else fprintf(f, "%snull", li ? "," : "");
        }
        fprintf(f, "],\"stages\":");
        if (fr.stagesOk) {
            fprintf(f, "{\"ran\":%u,\"lists\":%u,\"q\":[", fr.ranStages, fr.listsMask);
            for (int k = 0; k < kStageQ; ++k) fprintf(f, "%s%llu", k ? "," : "", (unsigned long long)fr.stages[k]);
            fprintf(f, "]}}");
        } else fprintf(f, "null}");
    }
    fprintf(f, "\n],\n\"events\":[\n");
    for (size_t i = 0; i < r.events.size(); ++i) {
        const Ev& e = r.events[i];
        fprintf(f, "%s[%d,%d,%d,%llu,%lld,", i ? ",\n" : "", e.frame, e.kind, e.id, (unsigned long long)e.value, (long long)e.cpu);
        if (e.ok) fprintf(f, "%llu]", (unsigned long long)e.ts); else fprintf(f, "null]");
    }
    fprintf(f, "\n]}\n");
    const bool bad = ferror(f) != 0;
    fclose(f);
    if (bad || !MoveFileExW(tmp.c_str(), r.path.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        g_err.store(RT_CAPERR_IO); g_state.store(ST_FAILED); Log("timeline: writing the file failed"); return;
    }
    Log("timeline: %d frames, %zu events written (%u lost)", r.recorded, r.events.size(), r.lost);
    g_state.store(ST_DONE);
}

bool Recording() { return g_rec && g_state.load() == ST_RECORDING && g_frame < g_rec->requested; }

// ---- post-chain timer ----------------------------------------------------------------------------------------------
// Continuous D3D11 timestamps at the host's post marks (Timeline.h TlPostMark; ToastRT.h RtPostTimes): a ring of kPostRing frames,
// each with one timestamp query per mark index and one disjoint query. A frame opens at the first post mark after the previous
// one closed (the opaque TOD_Scattering marks come before the camera's AfterForwardAlpha mark 20) and closes at mark 21
// (AfterImageEffects), or when a mark index repeats (an end mark never came: the old frame is closed as it is). Results are read
// with GetData(DONOTFLUSH) in issue order when the next frame opens; a ring slot still in flight drops the new frame instead
// of waiting. Render thread only, except the accumulators (g_postMu; RtDebugPostTimes reads them on the main thread).
constexpr int kPostRing = 8;
constexpr int kPostQ = 24;                 // mark index: id - 20 for 20..41 (0..21), FSR 10 -> 22, 11 -> 23
struct PostSlot {
    ComPtr<ID3D11Query> dj, q[kPostQ];
    uint32_t mask = 0;                     // indices with a timestamp issued
    int state = 0;                         // 0 free, 1 open, 2 in flight
};
PostSlot g_post[kPostRing];
int g_postOpen = -1;                       // slot of the open frame, -1 none, -2 skipping until the end mark (ring full)
int g_postNext = 0;                        // next slot to open (ring order = issue order)
std::atomic<int> g_postReset{0};           // set by RtDebugPostTimes(1) when the timer is switched on: drop the ring first
std::mutex g_postMu;
RtPostTimes g_postAcc = {};                // cumulative (frames, dropped, marks, sums, counts); .on mirrors kTlHotPost

int PostIndex(int id)
{
    if (id >= TLP_FIRST && id <= TLP_LAST) return id - TLP_FIRST;
    if (id == TLP_FSR_BEGIN) return 22;
    if (id == TLP_FSR_END) return 23;
    return -1;
}
// stage -> (begin index, end index)
void PostPair(int stage, int& b, int& e)
{
    if (stage == 0) { b = 0; e = 1; return; }
    if (stage == 1) { b = 22; e = 23; return; }
    b = 2 + 2 * (stage - 2); e = b + 1;
}

void PostFreeAll()
{
    for (PostSlot& p : g_post) { p.dj.Reset(); for (auto& q : p.q) q.Reset(); p.mask = 0; p.state = 0; }
    g_postOpen = -1; g_postNext = 0;
}

// Read every finished frame in flight (oldest first; stop at the first one not ready).
void PostHarvest()
{
    ID3D11DeviceContext* c = G().ctx11.Get();
    for (int k = 0; k < kPostRing; ++k) {
        const int i = (g_postNext + k) % kPostRing;          // oldest first: the slot after the newest opened one
        PostSlot& p = g_post[i];
        if (p.state != 2) continue;
        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT d = {};
        const HRESULT hr = c->GetData(p.dj.Get(), &d, sizeof(d), D3D11_ASYNC_GETDATA_DONOTFLUSH);
        if (hr == S_FALSE) break;                             // in order: later ones are not ready either
        uint64_t ts[kPostQ] = {};
        uint32_t have = 0;
        bool later = false;
        if (hr == S_OK && !d.Disjoint && d.Frequency) {
            for (int q = 0; q < kPostQ; ++q) {
                if (!(p.mask & (1u << q)) || !p.q[q]) continue;
                UINT64 t = 0;
                const HRESULT h2 = c->GetData(p.q[q].Get(), &t, sizeof(t), D3D11_ASYNC_GETDATA_DONOTFLUSH);
                if (h2 == S_FALSE) { later = true; break; }          // the disjoint result can come before a timestamp: retry later
                if (h2 == S_OK) { ts[q] = t; have |= 1u << q; }
            }
        }
        if (later) break;
        {
            std::lock_guard<std::mutex> lk(g_postMu);
            if (hr == S_OK && d.Disjoint) ++g_postAcc.disjoint;      // GPU clock changed inside the frame: its times are unusable
            else if (!(have & 1u) || !(have & 2u)) ++g_postAcc.dropped;
            else ++g_postAcc.frames;
            for (int s = 0; s < RT_POST_STAGES; ++s) {
                int b, e; PostPair(s, b, e);
                if ((have & (1u << b)) && (have & (1u << e)) && ts[e] >= ts[b]) {
                    g_postAcc.sumMs[s] += (double)(ts[e] - ts[b]) * 1000.0 / (double)d.Frequency;
                    ++g_postAcc.count[s];
                }
            }
        }
        p.mask = 0; p.state = 0;
    }
}

void PostClose()
{
    if (g_postOpen < 0) { g_postOpen = -1; return; }
    PostSlot& p = g_post[g_postOpen];
    G().ctx11->End(p.dj.Get());
    p.state = 2;
    g_postOpen = -1;
}

bool PostOpen()
{
    PostHarvest();
    PostSlot& p = g_post[g_postNext];
    if (p.state != 0) { std::lock_guard<std::mutex> lk(g_postMu); ++g_postAcc.dropped; g_postOpen = -2; return false; }   // ring full: skip this frame
    if (!p.dj) {
        D3D11_QUERY_DESC d = {D3D11_QUERY_TIMESTAMP_DISJOINT, 0};
        if (FAILED(G().d11->CreateQuery(&d, &p.dj))) { g_postOpen = -2; return false; }
    }
    G().ctx11->Begin(p.dj.Get());
    p.mask = 0; p.state = 1;
    g_postOpen = g_postNext;
    g_postNext = (g_postNext + 1) % kPostRing;
    return true;
}

void PostMark(int id)
{
    const int qi = PostIndex(id);
    if (qi < 0) return;
    if (g_postReset.exchange(0)) PostFreeAll();
    { std::lock_guard<std::mutex> lk(g_postMu); ++g_postAcc.marks; }
    if (g_postOpen == -2) { if (qi == 1) g_postOpen = -1; return; }        // skipping this frame until its end mark
    if (g_postOpen >= 0 && (g_post[g_postOpen].mask & (1u << qi))) PostClose();   // index repeats: the end never came
    if (g_postOpen < 0 && !PostOpen()) { if (qi == 1) g_postOpen = -1; return; }
    PostSlot& p = g_post[g_postOpen];
    if (!p.q[qi]) {
        D3D11_QUERY_DESC d = {D3D11_QUERY_TIMESTAMP, 0};
        if (FAILED(G().d11->CreateQuery(&d, &p.q[qi]))) return;
    }
    G().ctx11->End(p.q[qi].Get());
    p.mask |= 1u << qi;
    if (qi == 1) PostClose();                                              // post_end closes the frame
}

} // namespace

namespace rt {

void TlMarkEvent(void* data)
{
    if (!TlHot() || !G().ctx11) return;
    const int id = (int)(intptr_t)data;
    if (g_tlHot.load(std::memory_order_relaxed) & kTlHotPost) PostMark(id);   // post-chain timer
    if (!TlRec()) return;
    Step();
    if (!TlRec()) return;
    if (id == 1) { OnFrameEnd(); return; }
    if (Recording() && id > 0 && id < 200) RecordD11(TLK_MARK, id, 0);
}

void TlMark(int id)
{
    if (!TlRec()) return;
    Step();
    if (Recording()) RecordD11(TLK_MARK, id, 0);
}

void TlD11Fence(int kind, uint64_t v)
{
    if (!TlRec() || !Recording()) return;
    RecordD11(kind, 0, v);
}

void TlD12Fence(int kind, uint64_t v)
{
    if (!TlRec() || !Recording()) return;
    Ev e = {}; e.frame = g_frame; e.kind = kind; e.value = v; e.cpu = Now(); e.q = -1;
    g_rec->events.push_back(e);
}

void TlListBegin(ID3D12GraphicsCommandList* cl, int li)
{
    if (!TlRec() || li < 0 || li >= kListsPerFrame) return;
    g_open[li] = -1;
    if (!Recording() || !cl || !g_heap) return;
    ListRec& l = g_rec->frames[(size_t)g_frame].lists[li];
    if (l.used) { ++g_rec->dupLists; return; }       // a second list of this kind in one frame: not recorded
    l.used = 1;
    g_open[li] = g_frame;
    cl->EndQuery(g_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, (UINT)(((size_t)g_frame * kListsPerFrame + (size_t)li) * 2));
}

void TlListEnd(ID3D12GraphicsCommandList* cl, int li)
{
    if (!TlRec() || li < 0 || li >= kListsPerFrame || g_open[li] < 0 || !g_heap || !g_rb || !cl) return;
    const UINT q0 = (UINT)(((size_t)g_open[li] * kListsPerFrame + (size_t)li) * 2);
    cl->EndQuery(g_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, q0 + 1);
    cl->ResolveQueryData(g_heap.Get(), D3D12_QUERY_TYPE_TIMESTAMP, q0, 2, g_rb.Get(), (UINT64)q0 * 8);
}

void TlListSubmitted(int li, uint64_t v)
{
    if (!TlRec() || li < 0 || li >= kListsPerFrame) return;
    const int fr = g_open[li];
    g_open[li] = -1;
    if (fr < 0 || !g_rec) return;
    ListRec& l = g_rec->frames[(size_t)fr].lists[li];
    l.submitQpc = Now(); l.signal = v;
    if (v > g_lastSig) g_lastSig = v;
}

void TlFrameSlot(int slot)
{
    if (!TlRec() || !Recording()) return;
    slot &= RT_RING - 1;
    g_rec->frames[(size_t)g_frame].slot = slot;
    g_slotFrame[slot] = g_frame;
}

void TlSlotStages(int slot, const uint64_t* q, int nq, uint32_t ranStages, uint32_t lists)
{
    if (!TlRec() || !g_rec || !q) return;
    slot &= RT_RING - 1;
    const int fr = g_slotFrame[slot];
    if (fr < 0 || fr >= (int)g_rec->frames.size()) return;
    FrameRec& f = g_rec->frames[(size_t)fr];
    for (int k = 0; k < kStageQ && k < nq; ++k) f.stages[k] = q[k];
    f.ranStages = ranStages; f.listsMask = lists; f.stagesOk = 1;
    g_slotFrame[slot] = -1;
}

void TlShutdown()
{
    if (TlRec()) Stop(ST_FAILED, RT_CAPERR_ABORTED, "device shut down while recording");
    if (g_writer.joinable()) g_writer.join();
    PostFreeAll();                                    // the timer's queries go with the device (it stays on)
}

} // namespace rt

// =================================================================================================================
extern "C" {

RT_API int32_t RtDebugTimelineArm(const wchar_t* path, int32_t frames, const char* metaJson)
{
    if (!path || !*path || wcslen(path) > 1000) return RT_CAPERR_BAD_PARAMS;
    if (!G().d12 || !G().d11) return RT_CAPERR_NOT_INIT;
    const int st = g_state.load();
    if (st == ST_ARMED || st == ST_RECORDING || st == ST_DRAINING || st == ST_WRITING) return RT_CAPERR_BUSY;
    const int n = frames <= 0 ? 300 : std::min(frames, kMaxFrames);
    {
        std::lock_guard<std::mutex> lk(g_armMu);
        g_armPath = path; g_armMeta = metaJson ? metaJson : ""; g_armN = n;
        if (g_armMeta.size() > (1u << 20)) g_armMeta.clear();
    }
    g_err.store(0); g_framesRec.store(0); g_events.store(0); g_lost.store(0); g_cancel.store(false);
    g_state.store(ST_ARMED);
    g_tlHot.fetch_or(kTlHotRec);            // recording starts at the next host FRAME_END mark (render thread)
    return n;
}

RT_API int32_t RtDebugTimelineStatus(RtTimelineStatus* out)
{
    if (!out || out->structSize != sizeof(RtTimelineStatus)) return RT_CAPERR_BAD_PARAMS;
    RtTimelineStatus s; memset(&s, 0, sizeof(s));
    s.structSize = sizeof(s);
    s.state = g_state.load(); s.error = g_err.load();
    { std::lock_guard<std::mutex> lk(g_armMu); s.framesRequested = (uint32_t)g_armN; }
    s.framesRecorded = (uint32_t)g_framesRec.load(); s.events = g_events.load(); s.eventsLost = g_lost.load();
    *out = s;
    return s.state;
}

RT_API int32_t RtDebugTimelineCancel(void)
{
    int st = ST_ARMED;
    if (g_state.compare_exchange_strong(st, ST_CANCELLED)) { g_tlHot.fetch_and(~kTlHotRec); g_err.store(RT_CAPERR_ABORTED); return ST_ARMED; }   // nothing created yet
    if (st == ST_RECORDING || st == ST_DRAINING) g_cancel.store(true);   // the render thread stops at its next timeline hook
    return st;
}

// Post-chain timer switch + cumulative sums (ToastRT.h RtPostTimes).
RT_API int32_t RtDebugPostTimes(int32_t enable, RtPostTimes* out)
{
    if (out && out->structSize != sizeof(RtPostTimes)) return RT_CAPERR_BAD_PARAMS;
    if (enable > 0) {
        if (!(g_tlHot.fetch_or(kTlHotPost) & kTlHotPost)) { g_postReset.store(1); Log("post timer: on (D3D11 timestamps at the post-chain marks)"); }
    } else if (enable == 0) {
        if (g_tlHot.fetch_and(~kTlHotPost) & kTlHotPost) Log("post timer: off");
    }
    const int on = (g_tlHot.load() & kTlHotPost) ? 1 : 0;
    if (out) {
        std::lock_guard<std::mutex> lk(g_postMu);
        *out = g_postAcc;
        out->structSize = sizeof(RtPostTimes);
        out->on = (uint32_t)on;
    }
    return on;
}

} // extern "C"
