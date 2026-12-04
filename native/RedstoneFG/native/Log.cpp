// Log.cpp - RedstoneFG log (RedstoneFG.log next to the FFX DLLs, plus a line queue the C# side drains with RfgNextLogLine), SEH guard and the
// AMD Anti-Lag 2 helpers.
#include "RfgInternal.h"
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>

extern "C" int SehGuardCall(void (*fn)(int), int arg);   // seh_guard_x64.S (assembly SEH guard, linked in by the build)

namespace rfg {

Global g;

namespace {
std::mutex s_logMx;
FILE* s_file = nullptr;
std::deque<std::string> s_ring;
LARGE_INTEGER s_freq{}, s_t0{};
}

int64_t Qpc() { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }
double QpcToMs(int64_t ticks)
{
    if (!s_freq.QuadPart) QueryPerformanceFrequency(&s_freq);
    return (double)ticks * 1000.0 / (double)s_freq.QuadPart;
}
double ClockMs()
{
    if (!s_freq.QuadPart) { QueryPerformanceFrequency(&s_freq); QueryPerformanceCounter(&s_t0); }
    return QpcToMs(Qpc() - s_t0.QuadPart);
}

std::string U8(const wchar_t* w)
{
    if (!w) return std::string();
    int n = WideCharToMultiByte(CP_UTF8, 0, w, -1, nullptr, 0, nullptr, nullptr);
    std::string s(n > 0 ? n - 1 : 0, '\0');
    if (n > 1) WideCharToMultiByte(CP_UTF8, 0, w, -1, &s[0], n, nullptr, nullptr);
    return s;
}

void LogInit(const std::wstring& dir)
{
    std::lock_guard<std::mutex> lk(s_logMx);
    ClockMs();
    if (s_file) return;
    std::wstring p = dir;
    if (!p.empty() && p.back() != L'\\' && p.back() != L'/') p += L'\\';
    p += L"RedstoneFG.log";
    s_file = _wfopen(p.c_str(), L"w");
}

static void Emit(const char* fmt, va_list ap)
{
    char buf[1024];
    int n = snprintf(buf, sizeof(buf), "[%9.3f] ", ClockMs() / 1000.0);
    vsnprintf(buf + n, sizeof(buf) - n, fmt, ap);
    std::lock_guard<std::mutex> lk(s_logMx);
    if (s_file) { fputs(buf, s_file); fputc('\n', s_file); fflush(s_file); }
    s_ring.emplace_back(buf);
    while (s_ring.size() > 256) s_ring.pop_front();
}

void Log(const char* fmt, ...) { va_list ap; va_start(ap, fmt); Emit(fmt, ap); va_end(ap); }

void Fail(const char* fmt, ...)
{
    char msg[256];
    va_list ap; va_start(ap, fmt); vsnprintf(msg, sizeof(msg), fmt, ap); va_end(ap);
    Log("FAIL: %s", msg);
    std::lock_guard<std::mutex> lk(g.statsMx);
    snprintf(g.stats.lastError, sizeof(g.stats.lastError), "%s", msg);
    g.stats.status = RFG_STATUS_FAILED;
}

void SetStatus(int32_t s)
{
    std::lock_guard<std::mutex> lk(g.statsMx);
    if (g.stats.status != RFG_STATUS_FAILED || s == RFG_STATUS_ACTIVE) g.stats.status = s;
}

int NextLogLine(char* dst, int dstSize)
{
    // Take the oldest line out under the lock, copy it outside. -1: nothing queued (or no room to write into, in which
    // case the line stays queued); otherwise the number of bytes written, without the terminating zero (cut to dstSize - 1).
    if (dst == nullptr || dstSize < 1) return -1;
    std::string line;
    {
        std::lock_guard<std::mutex> lk(s_logMx);
        if (s_ring.size() == 0) return -1;
        line.swap(s_ring.front());
        s_ring.pop_front();
    }
    const size_t len = line.size() < (size_t)dstSize ? line.size() : (size_t)dstSize - 1;
    memcpy(dst, line.data(), len);
    dst[len] = '\0';
    return (int)len;
}

// ---- SEH guard (same scheme as ToastRT's Seh.cpp: the (fn, ctx) pair travels through a thread-local frame) ----
namespace {
struct GuardFrame { GuardedFn fn; void* ctx; bool cxx; };
thread_local GuardFrame* t_frame = nullptr;
void Trampoline(int)
{
    GuardFrame* f = t_frame;
    if (!f || !f->fn) return;
    try { f->fn(f->ctx); } catch (...) { f->cxx = true; }
}
}
bool Guarded(GuardedFn fn, void* ctx)
{
    GuardFrame frame{fn, ctx, false};
    GuardFrame* prev = t_frame;
    t_frame = &frame;
    int caught = SehGuardCall(Trampoline, 0);
    t_frame = prev;
    return !caught && !frame.cxx;
}

// ---- exception logger: a vectored handler sees every exception first, so a Guarded() failure can name it ----
namespace {
struct LastEx { DWORD code = 0; void* addr = nullptr; };
thread_local LastEx t_lastEx;
LONG CALLBACK VehLogger(EXCEPTION_POINTERS* e)
{
    if (e && e->ExceptionRecord) { t_lastEx.code = e->ExceptionRecord->ExceptionCode; t_lastEx.addr = e->ExceptionRecord->ExceptionAddress; }
    return EXCEPTION_CONTINUE_SEARCH;
}
}
void InstallExceptionLogger() { static bool done = false; if (!done) { done = true; AddVectoredExceptionHandler(0, VehLogger); } }
std::string LastExceptionText()
{
    char mod[MAX_PATH] = "?"; HMODULE m = nullptr;
    if (t_lastEx.addr && GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)t_lastEx.addr, &m) && m) {
        GetModuleFileNameA(m, mod, sizeof(mod));
    }
    const char* base = strrchr(mod, '\\'); base = base ? base + 1 : mod;
    char b[400];
    snprintf(b, sizeof(b), "exception 0x%08lx at %s+0x%llx", (unsigned long)t_lastEx.code, base,
             (unsigned long long)((uintptr_t)t_lastEx.addr - (uintptr_t)m));
    return b;
}

// ---- Anti-Lag 2 (logic = AMD ffx_antilag2_dx12.h v2.0.0a, MIT) ----
namespace al2 {
static const GUID IID_AntiLagApi = {0x44085fbe, 0xe839, 0x40c5, {0xbf, 0x38, 0x0e, 0xbc, 0x5a, 0xb4, 0xd0, 0xa6}};
struct APIData_v1 { unsigned int uiSize, uiVersion, eMode; const char* sControlStr; unsigned int uiControlStrLength, maxFPS; };
static_assert(sizeof(APIData_v1) == 32, "AL2 v1 layout");
struct APIData_v2 {
    unsigned int uiSize, uiVersion;
    struct Flags { unsigned int unused0 : 1, unused1 : 1, signalFgFrameType : 1, isInterpolatedFrame : 1,
                   signalGetUserInputIdx : 1, signalEndOfFrameIdx : 1, reserved : 26; } flags;
    unsigned long long iiFrameIdx;
    unsigned long long uiiReserved[19];
};
static_assert(sizeof(APIData_v2) == 176, "AL2 v2 layout");

HRESULT Initialize(Context* c, ID3D12Device* dev)
{
    if (!c || !dev || c->m_pAntiLagAPI) return E_INVALIDARG;
    HMODULE m = GetModuleHandleA("amdxc64.dll");
    if (!m) return E_HANDLE;
    typedef HRESULT(__cdecl * PFN)(IUnknown*, REFIID, void**);
    PFN create = (PFN)(void*)GetProcAddress(m, "AmdExtD3DCreateInterface");
    if (!create) return E_NOINTERFACE;
    HRESULT hr = create(dev, IID_AntiLagApi, (void**)&c->m_pAntiLagAPI);
    if (hr == S_OK && c->m_pAntiLagAPI) {
        APIData_v1 d = {}; d.uiSize = sizeof(d); d.uiVersion = 1; d.eMode = 2;
        hr = c->m_pAntiLagAPI->UpdateAntiLagState(&d);
    }
    if (hr != S_OK) DeInitialize(c);
    return hr;
}
ULONG DeInitialize(Context* c)
{
    ULONG r = 0;
    if (c && c->m_pAntiLagAPI) { r = c->m_pAntiLagAPI->Release(); c->m_pAntiLagAPI = nullptr; }
    if (c) c->m_enabled = false;
    return r;
}
HRESULT Update(Context* c, bool enabled, unsigned int maxFPS)
{
    if (!c || !c->m_pAntiLagAPI) return E_NOINTERFACE;
    if (c->m_enabled != enabled || c->m_maxFPS != maxFPS) {
        c->m_enabled = enabled; c->m_maxFPS = maxFPS;
        APIData_v1 d = {}; d.uiSize = sizeof(d); d.uiVersion = 1; d.eMode = enabled ? 1 : 2; d.maxFPS = maxFPS;
        c->m_pAntiLagAPI->UpdateAntiLagState(&d);
    }
    HRESULT hr = c->m_pAntiLagAPI->UpdateAntiLagState(nullptr);
    return (hr == S_OK || hr == S_FALSE) ? S_OK : hr;
}
HRESULT MarkEndOfFrameRendering(Context* c)
{
    if (!c || !c->m_pAntiLagAPI) return E_NOINTERFACE;
    APIData_v2 d = {}; d.uiSize = sizeof(d); d.uiVersion = 2; d.flags.signalEndOfFrameIdx = 1;
    return c->m_pAntiLagAPI->UpdateAntiLagState(&d);
}
} // namespace al2

// ---- Anti-Lag 2 for D3D11 (logic = AMD ffx_antilag2_dx11.h v2.0.0a, MIT) ----
namespace al2x {
static_assert(sizeof(APIData_v1) == 32, "AL2 DX11 v1 layout");
HRESULT Initialize(Context* c)
{
    if (!c || c->m_pAntiLagAPI) return E_INVALIDARG;
    HMODULE m = GetModuleHandleA("amdxx64.dll");   // AMD's D3D11 driver extension, loaded with the D3D11 device
    if (!m) return E_HANDLE;
    typedef HRESULT(__cdecl * PFN)(ID3D11Device*, IApi**);
    PFN create = (PFN)(void*)GetProcAddress(m, "AmdDxExtCreate11");
    if (!create) return E_NOINTERFACE;
    *(long long*)&c->m_pAntiLagAPI = 0xbf380ebc5ab4d0a6LL;   // the request identifier, as in AMD's header
    HRESULT hr = create(nullptr, &c->m_pAntiLagAPI);
    if (hr == S_OK && c->m_pAntiLagAPI) {
        APIData_v1 d = {}; d.uiSize = sizeof(d); d.uiVersion = 1; d.eMode = 2;
        hr = c->m_pAntiLagAPI->UpdateAntiLagStateDx11(&d);
    } else if (hr == S_OK) hr = E_FAIL;
    if (hr != S_OK) { if (hr != E_FAIL) DeInitialize(c); else c->m_pAntiLagAPI = nullptr; }
    return hr;
}
ULONG DeInitialize(Context* c)
{
    ULONG r = 0;
    if (c && c->m_pAntiLagAPI && (long long)c->m_pAntiLagAPI != (long long)0xbf380ebc5ab4d0a6LL) r = c->m_pAntiLagAPI->Release();
    if (c) { c->m_pAntiLagAPI = nullptr; c->m_enabled = false; }
    return r;
}
HRESULT Update(Context* c, bool enabled, unsigned int maxFPS)
{
    if (!c || !c->m_pAntiLagAPI) return E_NOINTERFACE;
    if (c->m_enabled != enabled || c->m_maxFPS != maxFPS) {
        c->m_enabled = enabled; c->m_maxFPS = maxFPS;
        static const char params[] = "delag_next_osd_supported_in_dxxp = 1";
        APIData_v1 d = {}; d.uiSize = sizeof(d); d.uiVersion = 1; d.eMode = enabled ? 1 : 2; d.maxFPS = maxFPS;
        d.sControlStr = params; d.uiControlStrLength = sizeof(params) - 1;
        c->m_pAntiLagAPI->UpdateAntiLagStateDx11(&d);
    }
    HRESULT hr = c->m_pAntiLagAPI->UpdateAntiLagStateDx11(nullptr);
    return (hr == S_OK || hr == S_FALSE) ? S_OK : hr;
}
} // namespace al2x

} // namespace rfg
