// Exports.cpp - RedstoneFG C ABI (include/RedstoneFG.h).
#include "RfgInternal.h"

using namespace rfg;

extern "C" {

__declspec(dllexport) int RfgGetAbiVersion(void) { return RFG_ABI_VERSION; }

// ffxDir: folder with amd_fidelityfx_loader_dx12.dll + amd_fidelityfx_framegeneration_dx12.dll (and where RedstoneFG.log goes)
// agilityDir: folder holding D3D12Core.dll 1.616 (may be NULL: OS runtime)
__declspec(dllexport) int RfgInstall(const wchar_t* ffxDir, const wchar_t* agilityDir, uint32_t installFlags)
{
    if (g.installed.load()) { Log("RfgInstall: already installed"); return 1; }
    g.ffxDir = ffxDir ? ffxDir : L"";
    g.agilityDir = agilityDir ? agilityDir : L"";
    g.installFlags = installFlags;
    LogInit(g.ffxDir);
    InstallExceptionLogger();
    // Proof of timing: Unity loads d3d11.dll dynamically when it creates its device. Not loaded yet = we are early enough.
    g.hookedBeforeD3D11 = GetModuleHandleW(L"d3d11.dll") ? 0 : 1;
    {
        std::lock_guard<std::mutex> lk(g.statsMx);
        g.stats.size = sizeof(RfgStats); g.stats.antiLag2 = -1; g.stats.hookedBeforeD3D11 = g.hookedBeforeD3D11;
        g.stats.agility = -1; g.stats.fgVersion = FFX_FRAMEGENERATION_VERSION;
    }
    Log("RedstoneFG " RFG_VERSION ", ABI %d, FG API %u.%u.%u, swap chain API %u.%u.%u; d3d11.dll %s loaded at install; flags 0x%x",
        RFG_ABI_VERSION, FFX_FRAMEGENERATION_VERSION_MAJOR, FFX_FRAMEGENERATION_VERSION_MINOR, FFX_FRAMEGENERATION_VERSION_PATCH,
        FFX_FRAMEGENERATION_SWAPCHAIN_DX12_VERSION_MAJOR, FFX_FRAMEGENERATION_SWAPCHAIN_DX12_VERSION_MINOR,
        FFX_FRAMEGENERATION_SWAPCHAIN_DX12_VERSION_PATCH, g.hookedBeforeD3D11 ? "not yet" : "already", installFlags);
    if (!AnyAdapterSupported()) return 0;   // unsupported card: no hooks, the game's swap chain is untouched
    std::wstring loader = g.ffxDir;
    if (!loader.empty() && loader.back() != L'\\' && loader.back() != L'/') loader += L'\\';
    loader += L"amd_fidelityfx_loader_dx12.dll";
    g.ffxLoader = LoadLibraryExW(loader.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!g.ffxLoader) { Fail("LoadLibrary(%s) failed, error %lu", U8(loader.c_str()).c_str(), GetLastError()); return 0; }
    ffxLoadFunctions(&g.ffx, g.ffxLoader);
    if (!g.ffx.CreateContext || !g.ffx.DestroyContext || !g.ffx.Configure || !g.ffx.Query || !g.ffx.Dispatch) {
        Fail("ffx loader lacks an export"); g.ffx = {}; return 0;
    }
    if (!InstallHooks()) return 0;
    g.proxyEnabled = (installFlags & RFG_INSTALL_PROXY) ? 1 : 0;
    g.installed = 1;
    SetStatus(RFG_STATUS_INSTALLED);
    Log("RfgInstall: ok (proxy %s)", g.proxyEnabled.load() ? "on" : "off");
    return 1;
}

__declspec(dllexport) void RfgSetProxyEnabled(int on) { g.proxyEnabled = on ? 1 : 0; Log("proxy for new swap chains: %s", on ? "on" : "off"); }
__declspec(dllexport) void RfgSetEnabled(int on)
{
    int prev = g.fgEnabled.exchange(on ? 1 : 0);
    if (prev != (on ? 1 : 0)) Log("frame generation %s", on ? "on" : "off");
}
__declspec(dllexport) void RfgSetOptions(uint32_t opts)
{
    uint32_t prev = g.opts.exchange(opts);
    if (prev != opts) Log("options 0x%x (Anti-Lag 2 %s, async %s, HUD mode %u, present callback %s)", opts, (opts & RFG_OPT_ANTILAG2) ? "on" : "off",
                          (opts & RFG_OPT_ASYNC) ? "on" : "off", (opts & RFG_OPT_HUD_MASK) >> 8, (opts & RFG_OPT_PRESENT_CALLBACK) ? "on" : "off");
}
__declspec(dllexport) uint32_t RfgGetOptions(void) { return g.opts.load(); }
__declspec(dllexport) int RfgSubmitFrame(const RfgFrameParams* p) { return ProxySubmitFrame(p); }
static void RenderEvent(int ev) { ProxyRenderEvent(ev); }
__declspec(dllexport) RfgRenderEventFn RfgGetRenderEventFunc(void) { return &RenderEvent; }
// D3D11 Anti-Lag 2 is process-wide (no device, no proxy needed); the DX12 one lives on the proxy's device.
static al2x::Context s_al2x{};
static std::atomic<int> s_al2xState{-1};
static int s_al2xTries = 0;
__declspec(dllexport) void RfgAntiLagUpdate(void)
{
    const bool want = (g.opts.load() & RFG_OPT_ANTILAG2_DX11) != 0;
    if (want && s_al2xState.load() < 1 && s_al2xTries < 600 && (s_al2xTries++ % 60) == 0) {   // the D3D11 driver may load later: retry up to 10 times, once every 60 frames
        HRESULT hr = al2x::Initialize(&s_al2x);
        s_al2xState = hr == S_OK ? 1 : 0;
        Log("Anti-Lag 2 (D3D11 driver path): %s (0x%08lx)", hr == S_OK ? "available" : "not available", (unsigned long)hr);
    }
    if (s_al2xState.load() >= 1) {
        if (want || s_al2x.m_enabled) al2x::Update(&s_al2x, want, 0);
        s_al2xState = want ? 2 : 1;
    }
    ProxyAntiLagUpdate();
}
__declspec(dllexport) int RfgAntiLag2Dx11State(void) { return s_al2xState.load(); }
__declspec(dllexport) void RfgRequestReset(void) { g.resetReq = 1; }
__declspec(dllexport) int RfgGetStats(RfgStats* out)
{
    if (!out || out->size < sizeof(RfgStats)) return 0;
    std::lock_guard<std::mutex> lk(g.statsMx);
    *out = g.stats; out->size = sizeof(RfgStats);
    return 1;
}
__declspec(dllexport) int RfgNextLogLine(char* dst, int dstSize) { return NextLogLine(dst, dstSize); }
__declspec(dllexport) int RfgGetSharedInputs(uint32_t rw, uint32_t rh, void** depth, void** motion, void** hudless, void** ui)
{ return ProxySharedInputs(rw, rh, depth, motion, hudless, ui); }
__declspec(dllexport) int RfgTestRequestCapture(uint64_t presentIndex) { return ProxyRequestCapture(presentIndex); }
__declspec(dllexport) int RfgTestReadCapture(void* gen, void* real, uint32_t w, uint32_t h, uint32_t timeoutMs)
{ return ProxyReadCapture(gen, real, w, h, timeoutMs); }
__declspec(dllexport) int RfgTestPopPresentStamps(RfgPresentStamp* out, int cap) { return ProxyPopStamps(out, cap); }

} // extern "C"
