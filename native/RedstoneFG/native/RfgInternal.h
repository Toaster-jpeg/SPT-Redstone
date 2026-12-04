// RfgInternal.h - RedstoneFG internals shared by Hooks.cpp, Proxy.cpp, Exports.cpp and Log.cpp.
#pragma once
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef _WINDOWS
#define _WINDOWS
#endif
#include <windows.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <dxgi1_6.h>
#include <wrl/client.h>
#include <atomic>
#include <mutex>
#include <string>

#include "rt_d3d12_extra.h"          // ID3D12SDKConfiguration1 / ID3D12DeviceFactory (MinGW lacks them)
#include "ffx_api.h"
#include "ffx_api_loader.h"
#include "dx12/ffx_api_dx12.h"
#include "ffx_framegeneration.h"
#include "dx12/ffx_api_framegeneration_dx12.h"

#include "include/RedstoneFG.h"

using Microsoft::WRL::ComPtr;

#define RFG_VERSION "1.0.0"         // release version (logged by RfgInstall; build/build.sh puts it into BUILDINFO.txt)

namespace rfg {

// ---- Log.cpp ----
void Log(const char* fmt, ...) __attribute__((format(printf, 1, 2)));
void Fail(const char* fmt, ...) __attribute__((format(printf, 1, 2)));   // Log + lastError + status FAILED
void LogInit(const std::wstring& dir);
int  NextLogLine(char* dst, int dstSize);   // -1 = queue empty, else bytes written
std::string U8(const wchar_t* w);
double ClockMs();
int64_t Qpc();
double QpcToMs(int64_t ticks);

// ---- Log.cpp: run fn(ctx) under an SEH guard; false = it crashed (exception caught) ----
typedef void (*GuardedFn)(void*);
bool Guarded(GuardedFn fn, void* ctx);
void InstallExceptionLogger();          // vectored handler: remembers the last exception per thread
std::string LastExceptionText();        // "code 0x.. at module+0x.." of this thread's last exception

// ---- AMD Anti-Lag 2 (DX12): AMD's ffx_antilag2_dx12.h (MIT, AntiLag2-SDK v2.0.0a) reimplemented for MinGW (no
// __uuidof/MIDL_INTERFACE uuid binding). The Context layout must stay AMD's: FFX's swap chain casts our pointer to it. ----
namespace al2 {
struct IAmdExtAntiLagApi : public IUnknown { virtual HRESULT STDMETHODCALLTYPE UpdateAntiLagState(VOID* pData) = 0; };
struct Context { IAmdExtAntiLagApi* m_pAntiLagAPI = nullptr; bool m_enabled = false; unsigned int m_maxFPS = 0; };
HRESULT Initialize(Context* c, ID3D12Device* dev);
ULONG   DeInitialize(Context* c);
HRESULT Update(Context* c, bool enabled, unsigned int maxFPS);
HRESULT MarkEndOfFrameRendering(Context* c);
}
// AMD Anti-Lag 2 for D3D11 (AntiLag2-SDK v2.0.0a ffx_antilag2_dx11.h, MIT), reimplemented for MinGW: the driver interface is an MSVC
// class with a virtual destructor (one vtable slot in MSVC, two in GCC), so its vtable is declared by hand with one placeholder slot.
namespace al2x {
struct APIData_v1 { unsigned int uiSize, uiVersion, eMode; const char* sControlStr; unsigned int uiControlStrLength, maxFPS; };
struct IApi { virtual unsigned int AddRef() = 0; virtual unsigned int Release() = 0; virtual void MsvcDtorSlot() = 0;
              virtual HRESULT UpdateAntiLagStateDx11(APIData_v1* p) = 0; };
struct Context { IApi* m_pAntiLagAPI = nullptr; bool m_enabled = false; unsigned int m_maxFPS = 0; };
HRESULT Initialize(Context* c);
ULONG DeInitialize(Context* c);
HRESULT Update(Context* c, bool enabled, unsigned int maxFPS);
}

// ---- global state ----
struct Global {
    std::wstring ffxDir, agilityDir;
    uint32_t installFlags = 0;
    std::atomic<int> installed{0};
    std::atomic<int> proxyEnabled{0};
    std::atomic<int> fgEnabled{1};
    std::atomic<uint32_t> opts{0};
    std::atomic<int> resetReq{0};
    int hookedBeforeD3D11 = -1;
    ffxFunctions ffx{};
    HMODULE ffxLoader = nullptr;
    std::mutex statsMx;
    RfgStats stats{};
};
extern Global g;

void SetStatus(int32_t s);

// ---- Hooks.cpp ----
bool InstallHooks();
// Supported-card check (same rule as SPT-Redstone's src/Host/Gpu.cs). false = refused: one log line, lastError set,
// status FAILED. AnyAdapterSupported: at install, over all DXGI adapters. DeviceAdapterSupported: the adapter of the game's
// D3D11 device at swap-chain creation.
bool AnyAdapterSupported();
bool DeviceAdapterSupported(ID3D11Device* d11);
// the real (unhooked) factory methods
HRESULT CallOrigCreateSwapChain(IDXGIFactory* f, IUnknown* dev, DXGI_SWAP_CHAIN_DESC* d, IDXGISwapChain** out);
HRESULT CallOrigCreateSwapChainForHwnd(IDXGIFactory2* f, IUnknown* dev, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1* d,
                                       const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* out, IDXGISwapChain1** sc);
extern thread_local int t_inside;   // >0 while we create swap chains ourselves: the hooks pass through

// ---- Proxy.cpp ----
// Try to create a proxy for a D3D11 device; returns S_OK + *out on success, or a failure HRESULT (the caller then creates
// the game's swap chain the normal way).
HRESULT CreateProxy(IDXGIFactory2* factory, ID3D11Device* dev11, HWND hwnd, const DXGI_SWAP_CHAIN_DESC1& desc,
                    const DXGI_SWAP_CHAIN_FULLSCREEN_DESC* fs, IDXGIOutput* restrictOut, IDXGISwapChain1** out);
// exports into the active proxy (all no-ops without one)
int  ProxySubmitFrame(const RfgFrameParams* p);
void ProxyRenderEvent(int eventId);
void ProxyAntiLagUpdate();
int  ProxySharedInputs(uint32_t rw, uint32_t rh, void** depth, void** motion, void** hudless, void** ui);
int  ProxyRequestCapture(uint64_t presentIndex);
int  ProxyReadCapture(void* gen, void* real, uint32_t w, uint32_t h, uint32_t timeoutMs);
int  ProxyPopStamps(RfgPresentStamp* out, int cap);

// ---- helpers ----
inline const char* FfxCode(ffxReturnCode_t r)
{
    switch (r) {
    case 0: return "OK"; case 1: return "ERROR"; case 2: return "ERROR_UNKNOWN_DESCTYPE"; case 3: return "ERROR_RUNTIME_ERROR";
    case 4: return "NO_PROVIDER"; case 5: return "ERROR_MEMORY"; case 6: return "ERROR_PARAMETER"; case 7: return "PROVIDER_NO_SUPPORT_NEW_DESCTYPE";
    default: return "?";
    }
}
inline D3D12_RESOURCE_STATES FfxToD3D12State(uint32_t s)
{
    D3D12_RESOURCE_STATES r = D3D12_RESOURCE_STATE_COMMON;
    if (s & FFX_API_RESOURCE_STATE_UNORDERED_ACCESS) r |= D3D12_RESOURCE_STATE_UNORDERED_ACCESS;
    if (s & FFX_API_RESOURCE_STATE_COMPUTE_READ) r |= D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
    if (s & FFX_API_RESOURCE_STATE_PIXEL_READ) r |= D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE;
    if (s & FFX_API_RESOURCE_STATE_COPY_SRC) r |= D3D12_RESOURCE_STATE_COPY_SOURCE;
    if (s & FFX_API_RESOURCE_STATE_COPY_DEST) r |= D3D12_RESOURCE_STATE_COPY_DEST;
    if (s & FFX_API_RESOURCE_STATE_INDIRECT_ARGUMENT) r |= D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT;
    if (s & FFX_API_RESOURCE_STATE_RENDER_TARGET) r |= D3D12_RESOURCE_STATE_RENDER_TARGET;
    return r;   // PRESENT == COMMON (0)
}

} // namespace rfg
