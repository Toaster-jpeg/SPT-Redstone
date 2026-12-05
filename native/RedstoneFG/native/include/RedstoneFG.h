// RedstoneFG.h - C ABI of RedstoneFG.dll: AMD FSR Frame Generation (ML FG 4.0.2 + FG swap chain 4.0) for a D3D11 Unity game.
//
// How it works: RfgInstall() (called before the game creates its swap chain: by the BepInEx preloader patcher in the game,
// or by the test host) patches the DXGI factory vtable (CreateSwapChain / CreateSwapChainForHwnd). When the game then creates its D3D11 swap
// chain, RedstoneFG creates its own D3D12 device on the same adapter (LUID), an AMD FG swap chain for the game's window, and
// hands the game a proxy IDXGISwapChain4 whose back buffer is a D3D11/D3D12 shared texture. Every Present: D3D11 signals a
// shared fence, our D3D12 queue copies the back buffer into the AMD swap chain, configures and prepares FG (depth, motion
// vectors, camera), and presents through AMD's swap chain, which paces real and generated frames. Any failure while creating
// the proxy falls back to the game's own D3D11 swap chain, so frame generation simply never starts.
//
// Licence: GPL-3.0 (part of SPT-Redstone). AMD FidelityFX SDK headers: MIT (third_party/fsr-sdk-2.4.0-fg).
#pragma once
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define RFG_ABI_VERSION 2   // 2 (1.3): RfgFrameParams in AMD's FrameGenerationPrepareV2 order and names (128 bytes);
                            // log lines are read with RfgNextLogLine

// ---- RfgInstall flags ----
#define RFG_INSTALL_PROXY          0x0001u  // take over swap chains created after this (otherwise the hooks pass everything through)
#define RFG_INSTALL_DEBUG_CHECKING 0x0002u  // FFX_FRAMEGENERATION_ENABLE_DEBUG_CHECKING + ffx debug messages into the log
#define RFG_INSTALL_TYPELESS_BB    0x0004u  // shared back buffer created TYPELESS (allows an sRGB RTV; a NULL-desc RTV then fails)
#define RFG_INSTALL_NO_AGILITY     0x0008u  // OS D3D12 runtime only (skip the Agility SDK device factory)
#define RFG_INSTALL_HINT_DEPTH_INFINITE 0x0010u  // the game's depth uses an infinite far plane (FG context pre-created to match)
#define RFG_INSTALL_DRED           0x0020u  // DRED breadcrumbs + page faults on our device factory (reported in the log on device removal)
#define RFG_INSTALL_D3D12_DEBUG    0x0040u  // D3D12 debug layer on our device factory (needs D3D12SDKLayers.dll 1.616 next to D3D12Core.dll);
                                            // every message goes to the log (development only)
#define RFG_INSTALL_ALLOW_OTHER_GPU 0x0080u  // test override: skip the card family check (SPT-Redstone "Allow non-AMD graphics cards")
#define RFG_INSTALL_ALLOW_LOW_VRAM  0x0100u  // skip the 16 GB check; since SPT-Redstone 1.5.3 the preloader always passes it (every RDNA 4 card)

// ---- options (RfgSetOptions, any time) ----
#define RFG_OPT_ANTILAG2           0x0001u  // AMD Anti-Lag 2 (DX12, on our device) on
#define RFG_OPT_ASYNC              0x0002u  // allowAsyncWorkloads
#define RFG_OPT_DEBUG_TEAR_LINES   0x0004u  // FFX debug tear lines on generated frames
#define RFG_OPT_DEBUG_RESET        0x0008u  // FFX reset indicators
#define RFG_OPT_DEBUG_PACING       0x0010u  // FFX pacing lines
#define RFG_OPT_PRESENT_CALLBACK   0x0020u  // our own present callback (plain copy + timing; not with HUD mode UITEX)
#define RFG_OPT_ANTILAG2_DX11      0x0040u  // AMD Anti-Lag 2 for D3D11 (driver amdxx64.dll, the game's own D3D11 pipeline): works with or
                                            // without RfgInstall/proxy; call RfgAntiLagUpdate() once per frame before input is read
#define RFG_OPT_HUD_MASK           0x0300u
#define RFG_OPT_HUD_NONE           0x0000u  // nothing: the HUD is in the back buffer (FG 4 ML sees it)
#define RFG_OPT_HUD_HUDLESS        0x0100u  // HUDLessColor: the scene without HUD, written by the game into the shared HUD-less texture
#define RFG_OPT_HUD_UITEX          0x0200u  // UI texture (premultiplied alpha) composed by AMD's swap chain on every frame

// ---- per-frame flags (RfgFrameParams.flags) ----
#define RFG_F_RESET                0x0001u  // camera cut: reset FG history
#define RFG_F_DEPTH_INVERTED       0x0002u  // reversed Z (context-creation flag: a change recreates the FG context)
#define RFG_F_DEPTH_INFINITE       0x0004u
#define RFG_F_NO_FG                0x0008u  // present this frame without generation (menus, optics, ...)
#define RFG_F_HUDLESS_VALID        0x0010u  // the shared HUD-less texture holds this frame's scene
#define RFG_F_UI_VALID             0x0020u  // the shared UI texture holds this frame's UI

typedef struct RfgFrameParams {  // names and order = AMD's ffxDispatchDescFrameGenerationPrepareV2 (ffx_framegeneration.h), as plain fields
    uint32_t size;               //   0 sizeof(RfgFrameParams) = 128
    uint32_t flags;              //   4 RFG_F_*
    uint32_t renderWidth, renderHeight;          //   8, 12 depth / motion size
    float    jitterOffsetX, jitterOffsetY;       //  16, 20 pixels
    float    motionVectorScaleX, motionVectorScaleY;  // 24, 28 pixelSpaceMV = mv * scale, MV pointing current -> previous (FFX convention)
    float    frameTimeDelta;     //  32 milliseconds
    float    cameraNear, cameraFar, cameraFovAngleVertical;  // 36..44 (radians)
    float    viewSpaceToMetersFactor;            //  48
    uint32_t reserved0;          //  52 0 (explicit: no hidden padding before the pointers)
    void*    depth;              //  56 ID3D11Texture2D* R32_FLOAT (or NULL: the caller wrote the shared depth itself)
    void*    motionVectors;      //  64 ID3D11Texture2D* R16G16_FLOAT (or NULL: the caller wrote the shared motion itself)
    float    cameraPosition[3], cameraUp[3], cameraRight[3], cameraForward[3];   // 72..116
    int64_t  inputQpc;           // 120 QueryPerformanceCounter at input sampling (0 = now), for latency statistics
} RfgFrameParams;
#ifdef __cplusplus
static_assert(sizeof(RfgFrameParams) == 128 && offsetof(RfgFrameParams, depth) == 56 && offsetof(RfgFrameParams, cameraPosition) == 72 &&
              offsetof(RfgFrameParams, inputQpc) == 120, "RfgFrameParams layout (AMD FrameGenerationPrepareV2 order)");
#endif

typedef struct RfgStats {
    uint32_t size;               // sizeof(RfgStats)
    int32_t  status;             // RFG_STATUS_*
    uint32_t proxies;            // proxy swap chains created
    uint32_t passthrough;        // swap chains created while the proxy was off (or after a failure)
    uint64_t presents;           // proxy Present calls (real frames)
    uint64_t fgFrames;           // frames dispatched with generation on
    uint64_t generated;          // FG dispatches seen in the frame generation callback (= generated frames)
    uint64_t cbReal, cbGenerated;// present-callback calls (only with RFG_OPT_PRESENT_CALLBACK)
    uint64_t resets;             // FG resets sent
    uint64_t resizes;
    uint32_t displayWidth, displayHeight, renderWidth, renderHeight;
    int32_t  antiLag2;           // 1 = available on our device, 0 = no, -1 = not tried
    int32_t  hookedBeforeD3D11;  // 1 = d3d11.dll was not loaded yet when RfgInstall ran (proves the hook was early enough), 0 = it was
    int32_t  agility;            // 1 = our D3D12 device came from the Agility 616 factory, 0 = OS runtime
    uint32_t fgVersion;          // FFX_FRAMEGENERATION_VERSION we built against
    double   lastLatencyMs;      // input -> present callback of the real frame (present callback only)
    double   avgCopyMs;          // CPU time inside the proxy Present (our part, excluding AMD's Present)
    double   readyLatencyMs;     // last real frame: input -> the GPU finished rendering it (our queue's timestamp after the copy, QPC-calibrated)
    double   readySumMs;         // running sum / count of readyLatencyMs (averages over any window: delta sum / delta count)
    uint64_t readyCount;
    char     lastError[256];
} RfgStats;

#define RFG_STATUS_NOT_INSTALLED  0
#define RFG_STATUS_INSTALLED      1   // hooks in, no proxy yet
#define RFG_STATUS_ACTIVE         2   // a proxy swap chain exists
#define RFG_STATUS_FG_RUNNING     3   // and the last frame was generated
#define RFG_STATUS_FAILED        -1   // see lastError; the game runs on its own swap chain

typedef void (*RfgRenderEventFn)(int eventId);
#define RFG_EVENT_HUDLESS_CAPTURE 64    // copy the current back buffer into the shared HUD-less texture (call before the UI draws)
// events 0..7: frame params slot (RfgSubmitFrame return value)

__declspec(dllexport) int      RfgGetAbiVersion(void);
__declspec(dllexport) int      RfgInstall(const wchar_t* ffxDir, const wchar_t* agilityDir, uint32_t installFlags);
__declspec(dllexport) void     RfgSetProxyEnabled(int on);       // for swap chains created from now on
__declspec(dllexport) void     RfgSetEnabled(int on);            // generation on/off (the proxy stays)
__declspec(dllexport) void     RfgSetOptions(uint32_t opts);
__declspec(dllexport) uint32_t RfgGetOptions(void);
__declspec(dllexport) int      RfgSubmitFrame(const RfgFrameParams* p);   // -> slot 0..7 (event id), -1 = error
__declspec(dllexport) RfgRenderEventFn RfgGetRenderEventFunc(void);
__declspec(dllexport) void     RfgAntiLagUpdate(void);           // just before input is sampled (main thread); also works without RfgInstall
// State of the D3D11 Anti-Lag 2 path: -1 not tried yet, 0 not available (no AMD D3D11 driver / too old), 1 available and off, 2 active
__declspec(dllexport) int      RfgAntiLag2Dx11State(void);
__declspec(dllexport) void     RfgRequestReset(void);
__declspec(dllexport) int      RfgGetStats(RfgStats* out);
// Oldest queued log line as UTF-8 with a terminating zero: returns its length in bytes (cut to dstSize - 1), -1 = none queued.
__declspec(dllexport) int      RfgNextLogLine(char* dst, int dstSize);
// Shared input textures as D3D11 objects (ID3D11Texture2D*, owned by RedstoneFG, valid until the next resize / size change).
// Creates them at renderWidth x renderHeight (depth, motion) and display size (hudless, ui) if needed. Returns 0 if no proxy.
__declspec(dllexport) int      RfgGetSharedInputs(uint32_t renderWidth, uint32_t renderHeight, void** depth, void** motion, void** hudless, void** ui);
// Test support: copy the generated frame (and the real frame FG received) of frame number `presentIndex` (1-based count of
// proxy Presents) into readback memory; RfgTestReadCapture waits up to timeoutMs and copies RGBA8 rows (w*4 bytes each).
__declspec(dllexport) int      RfgTestRequestCapture(uint64_t presentIndex);
__declspec(dllexport) int      RfgTestReadCapture(void* generatedRgba, void* realRgba, uint32_t w, uint32_t h, uint32_t timeoutMs);
// Test support: present-callback timestamps (QPC) ring: up to cap entries, each {qpc, frameID, isGenerated}. Returns count.
typedef struct RfgPresentStamp { int64_t qpc; uint64_t frameId; int32_t generated; int32_t latencyUs; } RfgPresentStamp;   // latencyUs: real frames, input -> this callback
__declspec(dllexport) int      RfgTestPopPresentStamps(RfgPresentStamp* out, int cap);

#ifdef __cplusplus
}
#endif
